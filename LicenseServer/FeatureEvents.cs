using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal static class FeatureEvents
    {
        private sealed class Event
        {
            public string FeatureName, EventName, Metadata, Currency, ClientId;
            public int Value;
            public long Time;
        }

        internal static void CreateSchema(SqliteCommand command)
        {
            command.CommandText = @"CREATE TABLE IF NOT EXISTS feature_events (
                id INTEGER PRIMARY KEY, occurred_at INTEGER NOT NULL, received_at INTEGER NOT NULL,
                product_id INTEGER, license_key TEXT, machine_code TEXT, feature_name TEXT NOT NULL,
                event_name TEXT NOT NULL, value INTEGER NOT NULL, currency TEXT NOT NULL,
                metadata TEXT NOT NULL, client_event_id TEXT UNIQUE)";
            command.ExecuteNonQuery();

            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('feature_events') WHERE name = 'event_uuid'";
            if ((long)command.ExecuteScalar() == 0)
            {
                command.CommandText = @"ALTER TABLE feature_events ADD event_uuid TEXT;
                    UPDATE feature_events SET event_uuid = lower(hex(randomblob(16)));
                    CREATE UNIQUE INDEX ux_feature_events_uuid ON feature_events(event_uuid);
                    CREATE TRIGGER assign_feature_event_uuid AFTER INSERT ON feature_events
                    WHEN NEW.event_uuid IS NULL
                    BEGIN
                        UPDATE feature_events SET event_uuid = lower(hex(randomblob(16))) WHERE id = NEW.id;
                    END;";
                command.ExecuteNonQuery();
            }
        }

        private static JToken ReadJson(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 })
            {
                var token = JToken.ReadFrom(reader);
                if (reader.Read()) throw new JsonReaderException("Unexpected content after the event.");
                return token;
            }
        }

        internal static NameValueCollection ReadFields(byte[] body, string contentType)
        {
            var text = Encoding.UTF8.GetString(body);
            var mediaType = contentType?.Split(';')[0].Trim();
            if (string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return HttpUtility.ParseQueryString(text);
            if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return null;

            try
            {
                var obj = ReadJson(text) as JObject;
                if (obj == null) return null;
                var fields = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
                foreach (var name in new[] { "ProductId", "Key", "MachineCode", "FeatureName", "EventName", "Value",
                                             "Currency", "Metadata", "ClientEventId", "Events" })
                {
                    var token = obj.GetValue(name, StringComparison.OrdinalIgnoreCase);
                    if (token == null || token.Type == JTokenType.Null) continue;
                    if (name == "Events" && token is JArray) fields[name] = token.ToString(Formatting.None);
                    else fields[name] = Scalar(token);
                }
                return fields;
            }
            catch (JsonException) { return null; }
        }

        private static string Scalar(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.String) return (string)token;
            if (token.Type == JTokenType.Integer) return token.ToString(Formatting.None);
            throw new JsonReaderException("Invalid event field.");
        }

        private static Event ParseEvent(Func<string, string> field, bool batch)
        {
            var item = new Event { FeatureName = field("FeatureName") ?? "", EventName = field("EventName") ?? "",
                Metadata = field("Metadata") ?? "", Currency = field("Currency") ?? "" };
            if (item.FeatureName.Length > 100 || item.EventName.Length > 100)
                throw new FormatException("FeatureName and EventName must not exceed 100 characters.");
            if (!int.TryParse(field("Value") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out item.Value))
                throw new FormatException("Value must be a 32-bit integer.");

            var id = field("ClientEventId");
            if (id != null)
            {
                if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
                    throw new FormatException("ClientEventId must be a non-empty GUID.");
                item.ClientId = guid.ToString("D");
            }
            if (batch && (!long.TryParse(field("Time") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out item.Time)
                || item.Time < -62135596800L || item.Time > 253402300799L))
                throw new FormatException("Time must be a valid Unix timestamp in seconds.");
            return item;
        }

        internal static string Register(ActivityLog log, ActivityEvent entry, NameValueCollection fields, bool batch,
            DateTimeOffset? allowedUntil)
        {
            if (!allowedUntil.HasValue || allowedUntil <= DateTimeOffset.UtcNow)
                return Helpers.ErrorResponse("Offline feature events require a current signed configuration with Allow Offline Feature Events enabled.");
            if (fields == null) return Helpers.ErrorResponse("The event request is malformed.");
            if (!int.TryParse(fields["ProductId"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int product) || product < 0)
                return Helpers.ErrorResponse("ProductId must be a positive integer when identifying a product.");
            var key = fields["Key"];
            if (!string.IsNullOrEmpty(key) && (string.IsNullOrWhiteSpace(key) || product == 0))
                return Helpers.ErrorResponse("Supply a product ID and a nonblank license key when identifying a license.");

            var items = new List<Event>();
            try
            {
                if (batch)
                {
                    var array = ReadJson(fields["Events"] ?? "") as JArray;
                    if (array == null) throw new JsonReaderException("Expected a list of events.");
                    foreach (var token in array)
                    {
                        if (!(token is JObject obj)) throw new JsonReaderException("Expected an event object.");
                        items.Add(ParseEvent(name => Scalar(obj.GetValue(name, StringComparison.OrdinalIgnoreCase)), true));
                    }
                }
                else items.Add(ParseEvent(name => fields[name], false));
            }
            catch (JsonException) { return Helpers.ErrorResponse("Events must contain valid event objects."); }
            catch (FormatException ex) { return Helpers.ErrorResponse(ex.Message); }

            using (var connection = log.Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                var now = DateTimeOffset.UtcNow;
                if (allowedUntil <= now) return Helpers.ErrorResponse("The signed configuration has expired.");
                entry.Time = now.ToUnixTimeSeconds();
                foreach (var item in items)
                {
                    if (!Append(transaction, entry, item))
                        return Helpers.ErrorResponse("ClientEventId has already been used with different event details.");
                }
                ActivityLog.Commit(transaction, entry);
            }
            return "{\"Result\":0,\"Message\":\"\"}";
        }

        private static bool Append(SqliteTransaction transaction, ActivityEvent entry, Event item)
        {
            using (var command = transaction.Connection.CreateCommand())
            {
                command.Transaction = transaction;
                void Bind(string name, object value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                Bind("$product", entry.License.ProductId > 0 ? (int?)entry.License.ProductId : null);
                Bind("$key", string.IsNullOrEmpty(entry.License.Key) ? null : entry.License.Key);
                Bind("$machine", string.IsNullOrEmpty(entry.Device) ? null : entry.Device);
                Bind("$feature", item.FeatureName);
                Bind("$event", item.EventName);
                Bind("$value", item.Value);
                Bind("$currency", item.Currency);
                Bind("$metadata", item.Metadata);
                Bind("$id", item.ClientId);
                Bind("$received", entry.Time);
                Bind("$time", item.Time == 0 ? entry.Time : item.Time);
                command.CommandText = @"INSERT INTO feature_events
                    (product_id,license_key,machine_code,feature_name,event_name,value,currency,metadata,client_event_id,received_at,occurred_at)
                    VALUES($product,$key,$machine,$feature,$event,$value,$currency,$metadata,$id,$received,$time)
                    ON CONFLICT(client_event_id) DO NOTHING";
                if (command.ExecuteNonQuery() == 1) return true;

                // Omitted occurrence times are assigned on first receipt and do not participate in retry comparisons.
                Bind("$explicitTime", item.Time != 0);
                command.CommandText = @"SELECT EXISTS(SELECT 1 FROM feature_events WHERE client_event_id=$id
                    AND product_id IS $product AND license_key IS $key AND machine_code IS $machine
                    AND feature_name=$feature AND event_name=$event AND value=$value AND currency=$currency
                    AND metadata=$metadata AND (NOT $explicitTime OR occurred_at=$time))";
                return (long)command.ExecuteScalar() != 0;
            }
        }
    }
}
