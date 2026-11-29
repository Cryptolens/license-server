using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed class ActivityEvent
    {
        internal readonly string Operation;
        internal readonly LAKeyGeneral License;
        internal readonly string Device;
        internal string Source = "local";
        internal string Action;
        internal short? SuccessState, DeniedState;
        internal long Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        internal long? LeaseExpiry;
        internal int? MaxOverdraft;
        internal int? ForwardedMachineLimit;
        internal bool? IsOverdraft;
        internal long? CounterId;
        internal string Scope;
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
                    IsOverdraft = overdraft;
                    SuccessState = overdraft ? KeyLogStates.FloatingOverdraft : KeyLogStates.Floating;
                    return;
                }
            }

            if (MaxOverdraft == 0) SuccessState = KeyLogStates.Floating;
        }

        internal static ActivityEvent Request(APIMethod method, NameValueCollection form)
        {
            int.TryParse(form["ProductId"], out var product);
            var key = new LAKeyGeneral { ProductId = product, Key = form["Key"] };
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
            if (entry.Operation.EndsWith("ToMachineCode", StringComparison.Ordinal)) entry.Scope = "machine";
            else if (entry.Operation.EndsWith("ToKey", StringComparison.Ordinal)) entry.Scope = "license";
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
        private volatile string warning;
        internal string Warning => warning;

        internal ActivityLog(string path)
        {
            connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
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
                    command.CommandText = @"CREATE TABLE IF NOT EXISTS activity_events (
                        sequence INTEGER PRIMARY KEY, event_id TEXT NOT NULL UNIQUE, occurred_at INTEGER NOT NULL,
                        operation TEXT NOT NULL, source TEXT NOT NULL, outcome TEXT NOT NULL, action TEXT,
                        product_id INTEGER, license_key TEXT, device TEXT, machine_limit INTEGER,
                        node_assigned INTEGER, node_cooldown INTEGER, floating_active INTEGER,
                        max_overdraft INTEGER, is_overdraft INTEGER, lease_expiry INTEGER,
                        counter_scope TEXT, counter_id INTEGER, amount INTEGER, value_before INTEGER, value_after INTEGER,
                        state INTEGER);";
                    command.ExecuteNonQuery();
                    UsageCounters.CreateSchema(command);
                    transaction.Commit();
                }
            }
        }

        internal void ReportFailure()
        {
            if (Warning != null) return;
            warning = "Some activity could not be recorded. Check the server data directory and available disk space.";
            Console.Error.WriteLine(warning);
        }

        // Read-only checks and responses supplied by the hosted service can still be returned if logging fails.
        internal void TryRecord(ActivityEvent entry, string outcome)
        {
            if (entry == null || entry.Recorded || entry.AuditAttempted) return;
            entry.AuditAttempted = true;
            try
            {
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    entry.Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Commit(transaction, entry, outcome);
                }
            }
            catch (SqliteException) { ReportFailure(); }
        }

        internal static void Commit(SqliteTransaction transaction, ActivityEvent entry, string outcome = "success")
        {
            Write(transaction, entry, outcome);
            transaction.Commit();
            entry.Recorded = true;
        }

        internal static void Write(SqliteTransaction transaction, ActivityEvent entry, string outcome)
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
                Bind("$operation", entry.Operation);
                Bind("$source", entry.Source);
                Bind("$outcome", outcome);
                short? state = null;
                if (outcome == "success") state = entry.SuccessState;
                else if (outcome == "denied") state = entry.DeniedState;
                Bind("$state", state);
                Bind("$action", entry.Action);
                Bind("$device", entry.Device);
                Bind("$limit", limit);
                Bind("$assigned", assigned);
                Bind("$cooldown", cooldown);
                Bind("$floating", floating);
                Bind("$maxOverdraft", entry.MaxOverdraft);
                Bind("$overdraft", entry.IsOverdraft);
                Bind("$expires", entry.LeaseExpiry);
                Bind("$scope", entry.Scope);
                Bind("$counter", entry.CounterId);
                Bind("$amount", entry.Amount);
                Bind("$before", entry.Before);
                Bind("$after", entry.After);
                command.CommandText = @"INSERT INTO activity_events (event_id,occurred_at,operation,source,outcome,action,
                    product_id,license_key,device,machine_limit,node_assigned,node_cooldown,floating_active,
                    max_overdraft,is_overdraft,lease_expiry,counter_scope,counter_id,amount,value_before,value_after,state)
                    VALUES ($id,$time,$operation,$source,$outcome,$action,$product,$key,$device,$limit,$assigned,$cooldown,$floating,
                    $maxOverdraft,$overdraft,$expires,$scope,$counter,$amount,$before,$after,$state)";
                command.ExecuteNonQuery();
            }
        }

        internal static string ResponseOutcome(string response)
        {
            try
            {
                var value = JObject.Parse(response).GetValue("Result", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (value == "0" || string.Equals(value, "Success", StringComparison.OrdinalIgnoreCase)) return "success";
                if (value == "1" || string.Equals(value, "Error", StringComparison.OrdinalIgnoreCase)) return "denied";
            }
            catch (JsonException) { }
            return "unknown";
        }

        internal void Export(TextWriter output)
        {
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: true))
            using (var command = connection.CreateCommand())
            using (var json = new JsonTextWriter(output)
                { Formatting = Formatting.Indented, CloseOutput = false, AutoCompleteOnClose = false })
            {
                command.Transaction = transaction;
                // Use only values recorded with the event. A license or its seat counts can change later.
                command.CommandText = @"SELECT event_id AS Id, occurred_at AS Time,
                    CASE WHEN operation = 'Activate' AND action = 'renew' THEN 'Renew' ELSE operation END AS Event,
                    outcome AS Outcome, state AS State, product_id AS Product, license_key AS LicenseKey,
                    device AS MachineCode, lease_expiry AS FloatingExpires,
                    machine_limit AS MaxNoOfMachines, node_assigned AS NodeMachines, floating_active AS FloatingMachines,
                    counter_id AS DOId, CASE
                        WHEN operation IN ('AddDataObjectToKey', 'AddDataObjectToMachineCode') THEN coalesce(amount, value_after)
                        ELSE abs(amount) END AS DOIntValue
                    FROM activity_events ORDER BY sequence";

                json.WriteStartObject();
                json.WritePropertyName("schemaVersion");
                json.WriteValue(2);
                json.WritePropertyName("events");
                json.WriteStartArray();

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        json.WriteStartObject();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            if (reader.IsDBNull(i)) continue;

                            var field = reader.GetName(i);
                            json.WritePropertyName(field);
                            if (field == "Time" || field == "FloatingExpires")
                                json.WriteValue(DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(i)).UtcDateTime);
                            else
                                json.WriteValue(reader.GetValue(i));
                        }
                        json.WriteEndObject();
                    }
                }

                json.WriteEndArray();
                json.WriteEndObject();
                json.Flush();
                transaction.Commit();
            }
        }
    }
}
