using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Bson;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed class ActivityEvent
    {
        internal readonly string Operation;
        internal readonly LAKeyGeneral License;
        internal readonly string Device;
        internal string Source = "local";
        internal string EventName;
        internal bool LicenseValidationFailed;
        internal short? SuccessState, DeniedState;
        internal long Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        internal long? LeaseExpiry;
        internal int? MaxOverdraft;
        internal int? ForwardedMachineLimit;
        internal bool? ReleasedOverdraft;
        internal long? CounterId;
        internal bool IsCounterRequest => Operation.EndsWith("ToKey", StringComparison.Ordinal)
            || Operation.EndsWith("ToMachineCode", StringComparison.Ordinal);
        internal int? Amount, Before, After;
        internal LAResult File;
        internal bool LocalNodes, LocalFloating, Recorded;
        internal bool AuditAttempted;

        internal ActivityEvent(string operation, LAKeyGeneral license, string device = null)
        {
            Operation = operation;
            License = license;
            Device = device;

            switch (operation)
            {
                case nameof(APIMethod.AddDataObjectToKey):
                case nameof(APIMethod.AddDataObjectToMachineCode):
                    SuccessState = KeyLogStates.CounterAdded;
                    break;
                case nameof(APIMethod.ListDataObjectsToKey):
                case nameof(APIMethod.ListDataObjectsToMachineCode):
                    SuccessState = KeyLogStates.CountersListed;
                    break;
                case nameof(APIMethod.IncrementIntValueToKey):
                case nameof(APIMethod.IncrementIntValueToMachineCode):
                    SuccessState = KeyLogStates.CounterIncreased;
                    break;
                case nameof(APIMethod.DecrementIntValueToKey):
                case nameof(APIMethod.DecrementIntValueToMachineCode):
                    SuccessState = KeyLogStates.CounterDecreased;
                    break;
            }
        }

        internal void ObserveForwardedActivation(LAResult verified)
        {
            ForwardedMachineLimit = verified.SignedMachineLimit;
            if (!MaxOverdraft.HasValue || !(ForwardedMachineLimit > 0)) return;

            if (verified.HasSignedDeviceList && !string.IsNullOrWhiteSpace(Device))
            {
                var machines = verified.LicenseKey.ActivatedMachines;
                bool regular = machines.Any(m => m?.Mid == "floating:" + Device);
                bool overdraft = machines.Any(m => m?.Mid == "floating-overdraft:" + Device);
                if (regular != overdraft)
                {
                    SuccessState = overdraft ? KeyLogStates.FloatingOverdraft : KeyLogStates.Floating;
                    return;
                }
            }

            if (MaxOverdraft == 0) SuccessState = KeyLogStates.Floating;
        }

        internal static ActivityEvent ProxyDeactivation(byte[] body)
        {
            // Devolens accepts JSON as well as form data. Forward the original request
            // and use its fields only to identify the device after a successful release.
            var form = new NameValueCollection();
            try
            {
                var fields = OfflinePackage.Parse(System.Text.Encoding.UTF8.GetString(body));
                foreach (var name in new[] { "ProductId", "Key", "MachineCode", "Floating" })
                    form[name] = fields.GetValue(name, StringComparison.OrdinalIgnoreCase)?.ToString();
            }
            catch (JsonException) { }

            return Request(APIMethod.Deactivate, form);
        }

        internal static ActivityEvent Request(APIMethod method, NameValueCollection form)
        {
            int.TryParse(form["ProductId"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var product);
            var key = new LAKeyGeneral { ProductId = product, Key = form["Key"] };
            if (method == APIMethod.RegisterEvent || method == APIMethod.RegisterEvents)
                return new ActivityEvent(method.ToString(), key, form["MachineCode"]);
            var entry = new ActivityEvent(method.ToString(), key, form["MachineCode"])
            {
                File = Program.FindLoadedLicense(key),
                LocalNodes = Program.NamedAssignments != null,
                LocalFloating = Program.localFloatingServer
            };
            if (method == APIMethod.Activate && int.TryParse(form["FloatingTimeInterval"], out var interval) && interval > 0)
            {
                int.TryParse(form["MaxOverdraft"], out var allowance);
                entry.MaxOverdraft = Math.Max(0, allowance);
            }
            if (method == APIMethod.Deactivate && bool.TryParse(form["Floating"] ?? "false", out var floating))
                entry.SuccessState = floating ? KeyLogStates.FloatingReleased : KeyLogStates.Deactivated;
            bool increment = method == APIMethod.IncrementIntValueToKey || method == APIMethod.IncrementIntValueToMachineCode;
            bool decrement = method == APIMethod.DecrementIntValueToKey || method == APIMethod.DecrementIntValueToMachineCode;
            if (increment || decrement)
            {
                if (int.TryParse(form["IntValue"], out var amount) && amount != int.MinValue)
                    entry.Amount = increment ? Math.Abs(amount) : -Math.Abs(amount);
                if (string.IsNullOrEmpty(form["Name"]) && long.TryParse(form["Id"], out var id) && id > 0)
                    entry.CounterId = id;
            }
            else if ((method == APIMethod.AddDataObjectToKey || method == APIMethod.AddDataObjectToMachineCode)
                && int.TryParse(form["IntValue"] ?? "0", out var openingValue))
            {
                entry.Amount = openingValue;
            }
            return entry;
        }
    }

    internal sealed class ActivityLog
    {
        private readonly string connectionString;
        private readonly int? retentionDays;
        private volatile string warning;
        internal string Warning => warning;

        internal ActivityLog(string path, int? retentionDays = null)
        {
            connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
            this.retentionDays = retentionDays;
        }

        internal SqliteConnection Open()
        {
            var connection = new SqliteConnection(connectionString);
            connection.Open();
            return connection;
        }

        internal void Initialize()
        {
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL";
                command.ExecuteScalar();
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    command.Transaction = transaction;
                    command.CommandText = @"CREATE TABLE IF NOT EXISTS key_logs (
                        sequence INTEGER PRIMARY KEY, event_id TEXT NOT NULL UNIQUE, occurred_at INTEGER NOT NULL,
                        state INTEGER NOT NULL, event TEXT, source TEXT NOT NULL,
                        product_id INTEGER, license_key TEXT, device TEXT, machine_limit INTEGER,
                        node_assigned INTEGER, node_cooldown INTEGER, floating_active INTEGER,
                        max_overdraft INTEGER, released_overdraft INTEGER, lease_expiry INTEGER,
                        counter_id INTEGER, amount INTEGER, value_before INTEGER, value_after INTEGER);";
                    command.ExecuteNonQuery();
                    UsageCounters.CreateSchema(command);
                    FeatureEvents.CreateSchema(command);
                    if (retentionDays > 0)
                    {
                        command.CommandText = @"CREATE INDEX IF NOT EXISTS ix_key_logs_occurred_at ON key_logs(occurred_at);
                            CREATE INDEX IF NOT EXISTS ix_feature_events_occurred_at ON feature_events(occurred_at);";
                        command.ExecuteNonQuery();
                    }

                    transaction.Commit();
                }
            }
        }

        internal void PruneExpired(DateTimeOffset now)
        {
            if (!(retentionDays > 0)) return;

            // Both CSVs report occurrence time. A late submission still has its original age.
            var cutoff = now.ToUnixTimeSeconds() - retentionDays.Value * 86400L;
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction(deferred: false))
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = @"DELETE FROM key_logs WHERE occurred_at < $cutoff;
                        DELETE FROM feature_events WHERE occurred_at < $cutoff;";
                    command.Parameters.AddWithValue("$cutoff", cutoff);
                    command.ExecuteNonQuery();
                    transaction.Commit();
                }
            }
            catch (SqliteException)
            {
                Console.Error.WriteLine("Could not remove expired license activity and feature events. Cleanup will retry.");
            }
        }

        internal void ReportFailure()
        {
            if (Warning != null) return;
            warning = "Some activity could not be recorded. Check the server data directory and available disk space.";
            Console.Error.WriteLine(warning);
        }

        // Read-only checks and responses supplied by the hosted service can still be returned if logging fails.
        internal void TryRecord(ActivityEvent entry, short state)
        {
            if (entry == null || entry.Recorded || entry.AuditAttempted) return;
            entry.AuditAttempted = true;
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    entry.Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Commit(transaction, entry, state);
                }
            }
            catch (SqliteException) { ReportFailure(); }
        }

        internal static void Commit(SqliteTransaction transaction, ActivityEvent entry, short state = KeyLogStates.Success)
        {
            Write(transaction, entry, state);
            transaction.Commit();
            entry.Recorded = true;
        }

        internal static void Write(SqliteTransaction transaction, ActivityEvent entry, short state)
        {
            using (var command = transaction.Connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$product", (object)(entry.License.ProductId > 0 ? (int?)entry.License.ProductId : null) ?? DBNull.Value);
                command.Parameters.AddWithValue("$key", (object)entry.License.Key ?? DBNull.Value);
                command.Parameters.AddWithValue("$time", entry.Time);

                int? limit = entry.ForwardedMachineLimit, assigned = null, cooldown = null, floating = null;
                bool seatRequest = entry.Operation == nameof(APIMethod.Activate) || entry.Operation == nameof(APIMethod.Deactivate);
                if (seatRequest && entry.Source == "local" && entry.File != null)
                {
                    limit = entry.File.SignedMachineLimit;
                    if (entry.LocalNodes && entry.File.HasSignedAssignmentFields)
                    {
                        // A registered license with no assignments still has two known zero counts.
                        command.CommandText = @"SELECT
                            (SELECT COUNT(*) FROM node_assignments WHERE product_id=$product AND license_key=$key AND reusable_at IS NULL),
                            (SELECT COUNT(*) FROM node_assignments WHERE product_id=$product AND license_key=$key AND reusable_at > $time)
                            FROM node_license_files WHERE product_id=$product AND license_key=$key";
                        using (var reader = command.ExecuteReader())
                        {
                            if (reader.Read())
                            {
                                assigned = reader.GetInt32(0);
                                cooldown = reader.GetInt32(1);
                            }
                        }
                    }
                    else if (!entry.LocalNodes && entry.File.HasSignedDeviceList && entry.File.ActivationFileName != null)
                    {
                        var devices = entry.File.LicenseKey.ActivatedMachines.Where(d => d != null && !NodeLockedAssignments.IsFloating(d.Mid)).ToList();
                        assigned = devices.Count(d => string.IsNullOrWhiteSpace(d.Mid)) +
                            devices.Where(d => !string.IsNullOrWhiteSpace(d.Mid)).Select(d => d.Mid).Distinct().Count();
                        cooldown = 0;
                    }
                    if (entry.LocalFloating)
                    {
                        command.CommandText = "SELECT COUNT(*) FROM floating_leases WHERE product_id=$product AND license_key=$key AND expires_at > $time";
                        floating = Convert.ToInt32(command.ExecuteScalar());
                    }
                }

                void Bind(string name, object value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                Bind("$id", Guid.NewGuid().ToString("N"));
                if (state == KeyLogStates.Success) state = entry.SuccessState ?? state;
                else if (state == KeyLogStates.Denied) state = entry.DeniedState ?? state;
                Bind("$state", state);

                // A renewal and a first grant share a hosted state. Store a name only when it adds information.
                var eventName = entry.EventName ?? entry.Operation;
                Bind("$event", eventName == KeyLogStates.DefaultEventName(state, entry.Device) ? null : eventName);
                Bind("$source", entry.Source);
                Bind("$device", entry.Device);
                Bind("$limit", limit);
                Bind("$assigned", assigned);
                Bind("$cooldown", cooldown);
                Bind("$floating", floating);
                Bind("$maxOverdraft", entry.MaxOverdraft);
                Bind("$releasedOverdraft", entry.ReleasedOverdraft);
                Bind("$expires", entry.LeaseExpiry);
                Bind("$counter", entry.CounterId);
                Bind("$amount", entry.Amount);
                Bind("$before", entry.Before);
                Bind("$after", entry.After);
                command.CommandText = @"INSERT INTO key_logs (event_id,occurred_at,state,event,source,
                    product_id,license_key,device,machine_limit,node_assigned,node_cooldown,floating_active,
                    max_overdraft,released_overdraft,lease_expiry,counter_id,amount,value_before,value_after)
                    VALUES ($id,$time,$state,$event,$source,$product,$key,$device,$limit,$assigned,$cooldown,$floating,
                    $maxOverdraft,$releasedOverdraft,$expires,$counter,$amount,$before,$after)";
                command.ExecuteNonQuery();
            }
        }

        internal static short ResponseState(string response)
        {
            try
            {
                var value = JObject.Parse(response).GetValue("Result", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (value == "0" || string.Equals(value, "Success", StringComparison.OrdinalIgnoreCase)) return KeyLogStates.Success;
                if (value == "1" || string.Equals(value, "Error", StringComparison.OrdinalIgnoreCase)) return KeyLogStates.Denied;
            }
            catch (JsonException) { }
            return KeyLogStates.Unknown;
        }

        internal void ExportCsv(TextWriter output, bool featureEvents = false)
        {
            ExportRows(featureEvents,
                columns => output.Write(string.Join(",", columns) + "\r\n"),
                (columns, values) =>
                {
                    for (int i = 0; i < columns.Length; i++)
                    {
                        if (i > 0) output.Write(',');
                        WriteCsvField(output, values[i]);
                    }

                    output.Write("\r\n");
                });
        }

        internal void ExportBson(Stream output, bool featureEvents = false)
        {
            WriteBsonHeader(output, featureEvents);
            long count = 0;
            ExportRows(featureEvents, _ => { }, (columns, values) =>
            {
                WriteBsonRow(output, columns, values);
                count++;
            });
            WriteBsonFooter(output, count);
        }

        // Match Devolens's per-file upload limit. Each entry is independently importable.
        internal bool ExportBsonArchive(Func<Stream> startDownload, bool featureEvents = false,
            int maximumPartBytes = 20 * 1024 * 1024)
        {
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: true))
            using (var row = new MemoryStream())
            using (var header = new MemoryStream())
            using (var footer = new MemoryStream())
            {
                WriteBsonHeader(header, featureEvents);
                WriteBsonFooter(footer, 0); // The count uses a fixed-width BSON int64.
                var framingBytes = header.Length + footer.Length;

                // Validate before sending attachment headers, then stream the same SQLite snapshot.
                var hasRows = false;
                ReadExportRows(transaction, featureEvents, null, (columns, values) =>
                {
                    hasRows = true;
                    row.SetLength(0);
                    WriteBsonRow(row, columns, values);
                    var requiredBytes = framingBytes + row.Length;
                    if (requiredBytes > maximumPartBytes)
                    {
                        var id = values[Array.IndexOf(columns, featureEvents ? "EventId" : "Id")];
                        throw new OversizedBsonRecordException(id, row.Length, requiredBytes, maximumPartBytes);
                    }
                });

                if (!hasRows)
                    return false;

                using (var archive = new ZipArchive(startDownload(), ZipArchiveMode.Create, leaveOpen: true))
                {
                    var kind = featureEvents ? "feature-events" : "license-activity";
                    var partNumber = 0;
                    long bytes = 0, count = 0;
                    Stream part = null;

                    void FinishPart()
                    {
                        WriteBsonFooter(part, count);
                        part.Dispose();
                        part = null;
                    }

                    try
                    {
                        ReadExportRows(transaction, featureEvents, null, (columns, values) =>
                        {
                            row.SetLength(0);
                            WriteBsonRow(row, columns, values);
                            if (part != null && bytes + row.Length > maximumPartBytes)
                                FinishPart();

                            if (part == null)
                            {
                                var number = (++partNumber).ToString("D4", CultureInfo.InvariantCulture);
                                part = archive.CreateEntry(kind + "-" + number + ".bson").Open();
                                header.WriteTo(part);
                                count = 0;
                                bytes = framingBytes;
                            }

                            row.WriteTo(part);
                            count++;
                            bytes += row.Length;
                        });

                        if (part != null)
                            FinishPart();
                    }
                    finally
                    {
                        part?.Dispose();
                    }
                }

                transaction.Commit();
                return true;
            }
        }

        internal sealed class OversizedBsonRecordException : IOException
        {
            internal OversizedBsonRecordException(object eventId, long recordBytes, long requiredBytes, int maximumPartBytes)
                : base(string.Format(CultureInfo.InvariantCulture,
                    "Event {0} is {1:N0} bytes in BSON. It needs {2:N0} bytes with the export header and record count. " +
                    "A ZIP part can contain up to {3:N0} bytes. To inspect the record locally, download the report as CSV or BSON.",
                    eventId, recordBytes, requiredBytes, maximumPartBytes))
            {
            }
        }

        private static void WriteBsonHeader(Stream output, bool featureEvents) =>
            WriteBsonDocument(output, new JObject
            {
                ["format"] = featureEvents ? "feature-events" : "license-activity",
                ["version"] = 2
            });

        private static void WriteBsonFooter(Stream output, long count) =>
            WriteBsonDocument(output, new JObject { ["recordCount"] = count });

        private static void WriteBsonRow(Stream output, string[] columns, object[] values)
        {
            var record = new JObject();
            for (int i = 0; i < columns.Length; i++)
                record.Add(columns[i], BsonValue(columns[i], values[i]));

            WriteBsonDocument(output, record);
        }

        private static JToken BsonValue(string column, object value)
        {
            if (value == null || value == DBNull.Value)
                return JValue.CreateNull();

            switch (column)
            {
                case "Time":
                case "ReceivedUtc":
                case "FloatingExpires":
                    return new JValue(DateTime.ParseExact((string)value, "yyyy-MM-dd'T'HH:mm:ss'Z'",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
                default:
                    return new JValue(value);
            }
        }

        private static void WriteBsonDocument(Stream output, JObject document)
        {
            using (var writer = new BsonDataWriter(output) { CloseOutput = false })
                document.WriteTo(writer);
        }

        private void ExportRows(bool featureEvents, Action<string[]> writeHeader, Action<string[], object[]> writeRow)
        {
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: true))
            {
                ReadExportRows(transaction, featureEvents, writeHeader, writeRow);
                transaction.Commit();
            }
        }

        private static void ReadExportRows(SqliteTransaction transaction, bool featureEvents,
            Action<string[]> writeHeader, Action<string[], object[]> writeRow)
        {
            using (var command = transaction.Connection.CreateCommand())
            {
                command.Transaction = transaction;
                // Use only values recorded with the event. A license or its seat counts can change later.
                command.CommandText = featureEvents
                    ? @"SELECT id AS Id, strftime('%Y-%m-%dT%H:%M:%SZ', occurred_at, 'unixepoch') AS Time,
                        strftime('%Y-%m-%dT%H:%M:%SZ', received_at, 'unixepoch') AS ReceivedUtc,
                        product_id AS ProductId, license_key AS LicenseKey, machine_code AS MachineCode,
                        feature_name AS FeatureName, event_name AS EventName, value AS Value, currency AS Currency,
                        metadata AS Metadata, client_event_id AS ClientEventId, event_uuid AS EventId
                        FROM feature_events ORDER BY id"
                    : @"SELECT event_id AS Id, strftime('%Y-%m-%dT%H:%M:%SZ', occurred_at, 'unixepoch') AS Time,
                    event AS Event, state AS State, product_id AS Product, license_key AS LicenseKey, device AS MachineCode,
                    strftime('%Y-%m-%dT%H:%M:%SZ', lease_expiry, 'unixepoch') AS FloatingExpires,
                    machine_limit AS MaxNoOfMachines, node_assigned AS NodeMachines, floating_active AS FloatingMachines,
                    counter_id AS DOId, coalesce(amount, value_after) AS DOIntValue, node_cooldown AS NodeCooldown
                    FROM key_logs ORDER BY sequence";

                using (var reader = command.ExecuteReader())
                {
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                    writeHeader?.Invoke(columns);
                    var values = new object[columns.Length];
                    while (reader.Read())
                    {
                        reader.GetValues(values);
                        if (!featureEvents)
                        {
                            var eventIndex = reader.GetOrdinal("Event");
                            var eventName = values[eventIndex] as string ?? KeyLogStates.DefaultEventName(
                                reader.GetInt16(reader.GetOrdinal("State")), reader["MachineCode"] as string);
                            values[eventIndex] = eventName;

                            var amountIndex = reader.GetOrdinal("DOIntValue");
                            if (values[amountIndex] is long amount &&
                                (eventName == nameof(APIMethod.DecrementIntValueToKey) || eventName == nameof(APIMethod.DecrementIntValueToMachineCode)))
                                values[amountIndex] = Math.Abs(amount);
                        }

                        writeRow(columns, values);
                    }
                }
            }
        }

        private static void WriteCsvField(TextWriter output, object value)
        {
            if (!(value is string text))
            {
                output.Write(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            // Keep user-supplied identifiers literal when the CSV is opened in a spreadsheet.
            string start = text.TrimStart();
            output.Write('"');
            if ((start.Length > 0 && "=+-@'".IndexOf(start[0]) >= 0) ||
                (text.Length > 0 && (text[0] == '\t' || text[0] == '\r' || text[0] == '\n')))
                output.Write('\'');
            output.Write(text.Replace("\"", "\"\""));
            output.Write('"');
        }
    }
}
