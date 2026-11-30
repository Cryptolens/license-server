using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;

namespace LicenseServer
{
    internal static class UsageCounters
    {
        internal static void CreateSchema(SqliteCommand command)
        {
            command.CommandText = @"CREATE TABLE IF NOT EXISTS usage_counters (
                product_id INTEGER NOT NULL, license_key TEXT NOT NULL, machine_code TEXT NOT NULL,
                object_id INTEGER NOT NULL, name TEXT, string_value TEXT, int_value INTEGER NOT NULL,
                publisher_object INTEGER NOT NULL, PRIMARY KEY(product_id,license_key,machine_code,object_id));
                CREATE INDEX IF NOT EXISTS ix_usage_counters_id ON usage_counters(object_id)";
            command.ExecuteNonQuery();
            CounterResets.CreateSchema(command);
        }

        internal static void Seed(SqliteTransaction transaction, LAKeyGeneral license, LAResult file)
        {
            if (file?.PublisherVerified != true || file.LicenseKey.DataObjects == null) return;

            using (var command = ScopedCommand(transaction, license, ""))
            {
                if (file.ActivationFileName != null)
                {
                    if (!CounterResets.Import(transaction, license, file, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return;
                }
                else
                {
                    // Once a file supplies the counters, a cached activation cannot replace their definitions.
                    command.CommandText = "SELECT EXISTS(SELECT 1 FROM counter_reset_revisions WHERE product_id=$product AND license_key=$key)";
                    if ((long)command.ExecuteScalar() != 0) return;
                }

                command.CommandText = @"INSERT INTO usage_counters(product_id,license_key,machine_code,object_id,name,string_value,int_value,publisher_object)
                    VALUES($product,$key,$machine,$id,$name,$text,$value,1)
                    ON CONFLICT(product_id,license_key,machine_code,object_id) DO UPDATE
                    SET name=excluded.name, string_value=excluded.string_value WHERE publisher_object=1";
                var id = command.Parameters.Add("$id", SqliteType.Integer);
                var name = command.Parameters.Add("$name", SqliteType.Text);
                var text = command.Parameters.Add("$text", SqliteType.Text);
                var value = command.Parameters.Add("$value", SqliteType.Integer);
                foreach (var obj in file.LicenseKey.DataObjects)
                {
                    if (obj.Name == CounterResets.PolicyName) continue;
                    id.Value = obj.Id;
                    name.Value = (object)obj.Name ?? DBNull.Value;
                    text.Value = (object)obj.StringValue ?? DBNull.Value;
                    value.Value = obj.IntValue;
                    if (command.ExecuteNonQuery() == 0)
                        throw new InvalidDataException("A signed data object ID conflicts with a local counter.");
                }
            }
        }

        private static SqliteCommand ScopedCommand(SqliteTransaction transaction, LAKeyGeneral key, string machine)
        {
            var command = transaction.Connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$product", key.ProductId);
            command.Parameters.AddWithValue("$key", (object)key.Key ?? DBNull.Value);
            command.Parameters.AddWithValue("$machine", machine);
            return command;
        }

        internal static string Execute(ActivityLog log, ActivityEvent entry, NameValueCollection form, LAResult file,
            NodeLockedAssignments named, LocalLicenseFiles files, int cacheDays, DateTimeOffset? configurationExpiry)
        {
            bool machineScope = entry.Operation.EndsWith("ToMachineCode", StringComparison.Ordinal);
            bool listing = entry.Operation.StartsWith("List", StringComparison.Ordinal);
            bool adding = entry.Operation.StartsWith("Add", StringComparison.Ordinal);
            string machine = machineScope ? entry.Device : "";

            var now = DateTime.UtcNow;
            if (file?.PublisherVerified != true || file.LicenseKey.Block || file.LicenseKey.Expires <= now ||
                configurationExpiry <= now || file.SignDate > now || cacheDays <= 0 || (now - file.SignDate).TotalDays >= cacheDays ||
                (files?.IsUploaded(entry.License) == true && !files.CanUseUpload(file)))
                return Deny("A current, verified license is required.");
            if (machineScope && !NodeLockedAssignments.ValidId(machine))
                return Deny("An assigned machine code is required.");

            using (var connection = log.Open())
            using (var transaction = connection.BeginTransaction(deferred: listing && machineScope))
            using (var command = ScopedCommand(transaction, entry.License, machine))
            {
                entry.Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var error = CheckOwner(command, entry.License, machine, file, named, files);
                if (error == null && !machineScope) CounterResets.ApplyDue(transaction, entry.License, entry.Time);
                if (listing)
                {
                    var response = error == null ? List(command, form["Contains"]) : Helpers.ErrorResponse(error);
                    transaction.Commit();
                    log.TryRecord(entry, error == null ? KeyLogStates.Success : KeyLogStates.Denied);
                    return response;
                }

                if (error == null)
                {
                    if (!int.TryParse(form["IntValue"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                        error = "IntValue must be a 32-bit integer.";
                    else
                        error = adding ? Add(command, entry, form, value) : Adjust(command, entry, form, value);
                }

                ActivityLog.Commit(transaction, entry, error == null ? KeyLogStates.Success : KeyLogStates.Denied);
                if (error != null) return Helpers.ErrorResponse(error);
                if (adding) return JsonConvert.SerializeObject(new { Result = 0, Id = entry.CounterId.Value });
                return JsonConvert.SerializeObject(new { Result = 0 });
            }

            string Deny(string message)
            {
                log.TryRecord(entry, KeyLogStates.Denied);
                return Helpers.ErrorResponse(message);
            }
        }

        private static string CheckOwner(SqliteCommand command, LAKeyGeneral key, string machine, LAResult file,
            NodeLockedAssignments named, LocalLicenseFiles files)
        {
            if (files != null && !files.IsCurrent(command.Transaction, key, file))
                return "The license is no longer current on this server.";
            if (named != null)
            {
                var error = named.CheckLicense(command.Connection, command.Transaction, key, out var current, false);
                if (error != null) return error;
                if (current.SignDate != file.SignDate) return "The loaded license has changed.";
            }
            if (machine.Length == 0) return null;

            bool assigned;
            if (named != null)
            {
                command.CommandText = @"SELECT COUNT(*) FROM node_assignments WHERE product_id=$product
                    AND license_key=$key AND machine_code=$machine AND reusable_at IS NULL";
                assigned = (long)command.ExecuteScalar() != 0;
            }
            else
            {
                assigned = file.HasSignedDeviceList && file.LicenseKey.ActivatedMachines.Any(d => d?.Mid == machine);
            }
            return assigned ? null : "The machine is not assigned to this license.";
        }

        private static string List(SqliteCommand command, string filter)
        {
            command.CommandText = @"SELECT object_id,name,string_value,int_value FROM usage_counters
                WHERE product_id=$product AND license_key=$key AND machine_code=$machine
                AND name IS NOT $policy AND ($filter='' OR instr(name,$filter)>0) ORDER BY object_id";
            command.Parameters.AddWithValue("$policy", CounterResets.PolicyName);
            command.Parameters.AddWithValue("$filter", filter ?? "");
            var objects = new List<object>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    objects.Add(new
                    {
                        Id = reader.GetInt64(0),
                        Name = reader.IsDBNull(1) ? null : reader.GetString(1),
                        StringValue = reader.IsDBNull(2) ? null : reader.GetString(2),
                        IntValue = reader.GetInt32(3)
                    });
                }
            }
            return JsonConvert.SerializeObject(new { Result = 0, DataObjects = objects });
        }

        private static string Add(SqliteCommand command, ActivityEvent entry, NameValueCollection form, int openingValue)
        {
            entry.Amount = openingValue;
            string name = form["Name"];
            string text = form["StringValue"];
            if (name == CounterResets.PolicyName) return "The counter reset policy is reserved for the publisher.";
            if (name?.Length > 100 || text?.Length > 10000)
            {
                entry.DeniedState = KeyLogStates.CounterAddDenied;
                return "The data object name or string value is too long.";
            }
            if (!bool.TryParse(form["CheckForDuplicates"] ?? "false", out var checkDuplicates))
                return "CheckForDuplicates must be true or false.";

            command.Parameters.AddWithValue("$name", (object)name ?? DBNull.Value);
            if (checkDuplicates)
            {
                command.CommandText = @"SELECT COUNT(*) FROM usage_counters
                    WHERE product_id=$product AND license_key=$key AND machine_code=$machine AND name IS $name";
                if ((long)command.ExecuteScalar() != 0)
                {
                    entry.DeniedState = KeyLogStates.CounterAddDenied;
                    return "A data object with this name already exists.";
                }
            }

            // This range keeps local IDs distinct from ordinary publisher IDs and exact in JavaScript clients.
            command.CommandText = "SELECT COALESCE(MAX(object_id),4503599627370495) FROM usage_counters WHERE publisher_object=0";
            long id = (long)command.ExecuteScalar();
            var idParameter = command.Parameters.Add("$id", SqliteType.Integer);
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM usage_counters WHERE object_id=$id)";
            do
            {
                if (id >= 9007199254740991L) return "No local data object IDs are available.";
                idParameter.Value = ++id;
            } while ((long)command.ExecuteScalar() != 0);
            command.Parameters.AddWithValue("$text", (object)text ?? DBNull.Value);
            command.Parameters.AddWithValue("$value", openingValue);
            command.CommandText = @"INSERT INTO usage_counters(product_id,license_key,machine_code,object_id,name,string_value,int_value,publisher_object)
                VALUES($product,$key,$machine,$id,$name,$text,$value,0)";
            command.ExecuteNonQuery();

            entry.CounterId = id;
            entry.After = openingValue;
            return null;
        }

        private static string Adjust(SqliteCommand command, ActivityEvent entry, NameValueCollection form, int value)
        {
            var name = form["Name"];
            bool byName = !string.IsNullOrEmpty(name);
            long objectId = 0;
            if (!byName && (!long.TryParse(form["Id"], out objectId) || objectId <= 0))
                return "Specify a data object ID or name.";
            if (!bool.TryParse(form["EnableBound"] ?? "false", out var bounded) ||
                !int.TryParse(form["Bound"] ?? "0", out var bound) || value == int.MinValue)
                return "Invalid counter adjustment or bound.";

            bool increment = entry.Operation.StartsWith("Increment", StringComparison.Ordinal);
            entry.Amount = increment ? Math.Abs(value) : -Math.Abs(value);
            command.Parameters.AddWithValue("$id", objectId);
            command.Parameters.AddWithValue("$name", (object)name ?? DBNull.Value);
            command.Parameters.AddWithValue("$policy", CounterResets.PolicyName);
            command.CommandText = byName
                ? @"SELECT object_id,int_value FROM usage_counters WHERE product_id=$product AND license_key=$key
                    AND machine_code=$machine AND name IS NOT $policy AND name=$name ORDER BY object_id LIMIT 1"
                : @"SELECT object_id,int_value FROM usage_counters WHERE product_id=$product AND license_key=$key
                    AND machine_code=$machine AND name IS NOT $policy AND object_id=$id";
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) return "The data object was not found.";
                entry.CounterId = reader.GetInt64(0);
                entry.Before = reader.GetInt32(1);
            }

            long next = (long)entry.Before.Value + entry.Amount.Value;
            if (next > int.MaxValue || next < int.MinValue || (bounded && (increment ? next > bound : next < bound)))
            {
                entry.After = entry.Before;
                entry.DeniedState = increment ? KeyLogStates.CounterIncreaseDenied : KeyLogStates.CounterDecreaseDenied;
                return "The requested change would exceed the counter bound.";
            }

            command.Parameters["$id"].Value = entry.CounterId.Value;
            command.Parameters.AddWithValue("$value", next);
            command.CommandText = @"UPDATE usage_counters SET int_value=$value
                WHERE product_id=$product AND license_key=$key AND machine_code=$machine AND object_id=$id";
            command.ExecuteNonQuery();
            entry.After = (int)next;
            return null;
        }
    }
}
