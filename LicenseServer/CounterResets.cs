using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SKM.V3;

namespace LicenseServer
{
    internal sealed class CounterResetRule
    {
        public string Name { get; set; }
        public int Freq { get; set; }
        public int Default { get; set; }
    }

    internal static class CounterResets
    {
        internal const string PolicyName = "cryptolens_dobjreset";

        internal static List<CounterResetRule> ReadRules(IEnumerable<DataObject> objects)
        {
            var policies = objects?.Where(o => o?.Name == PolicyName).ToList();
            if (policies == null || policies.Count == 0) return new List<CounterResetRule>();
            if (policies.Count != 1) throw new InvalidDataException("The license contains multiple counter reset policies.");

            JArray entries;
            try { entries = JArray.Parse(policies[0].StringValue ?? ""); }
            catch (JsonException) { throw new InvalidDataException("The signed counter reset policy must be a JSON array."); }

            var rules = new List<CounterResetRule>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (!(entry is JObject obj) || obj.GetValue("Name", StringComparison.OrdinalIgnoreCase)?.Type != JTokenType.String ||
                    !TryReadInteger(obj, "Freq", out var frequency) || !TryReadInteger(obj, "Default", out var quota))
                    throw new InvalidDataException("Each counter reset rule requires a name and integer values for Freq and Default.");

                var name = (string)obj.GetValue("Name", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(name) || name == PolicyName || !names.Add(name) || frequency < 1 || frequency > 366)
                    throw new InvalidDataException("Counter reset rules require unique counter names and frequencies from 1 to 366 days.");

                rules.Add(new CounterResetRule { Name = name, Freq = frequency, Default = quota });
            }
            return rules;
        }

        private static bool TryReadInteger(JObject obj, string property, out int value)
        {
            var token = obj.GetValue(property, StringComparison.OrdinalIgnoreCase);
            value = 0;
            return token?.Type == JTokenType.Integer &&
                int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        internal static void CreateSchema(SqliteCommand command)
        {
            command.CommandText = @"CREATE TABLE IF NOT EXISTS counter_reset_revisions (
                product_id INTEGER NOT NULL, license_key TEXT NOT NULL, signed_at INTEGER NOT NULL,
                PRIMARY KEY(product_id,license_key));
                CREATE TABLE IF NOT EXISTS counter_reset_rules (
                product_id INTEGER NOT NULL, license_key TEXT NOT NULL, name TEXT NOT NULL,
                frequency INTEGER NOT NULL, quota INTEGER NOT NULL, next_reset INTEGER NOT NULL, last_reset INTEGER,
                PRIMARY KEY(product_id,license_key,name))";
            command.ExecuteNonQuery();
        }

        private static SqliteCommand Command(SqliteTransaction transaction, LAKeyGeneral license)
        {
            var command = transaction.Connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$product", license.ProductId);
            command.Parameters.AddWithValue("$key", license.Key);
            return command;
        }

        // Match the hosted UTC day-of-year schedule, including its January boundary.
        private static long NextReset(long after, int frequency)
        {
            var day = DateTimeOffset.FromUnixTimeSeconds(after).UtcDateTime.Date;
            do { day = day.AddDays(1); } while (day.DayOfYear % frequency != 0);
            return new DateTimeOffset(day).ToUnixTimeSeconds();
        }

        internal static bool Import(SqliteTransaction transaction, LAKeyGeneral license, LAResult file, long now)
        {
            using (var command = Command(transaction, license))
            {
                command.CommandText = @"INSERT INTO counter_reset_revisions(product_id,license_key,signed_at)
                    VALUES($product,$key,$signed) ON CONFLICT(product_id,license_key) DO UPDATE SET signed_at=excluded.signed_at
                    WHERE signed_at < excluded.signed_at";
                command.Parameters.AddWithValue("$signed", file.SignDate.Ticks);
                if (command.ExecuteNonQuery() == 0) return false;

                ApplyDue(transaction, license, now);
                var previous = new Dictionary<string, int>(StringComparer.Ordinal);
                command.CommandText = "SELECT name,quota FROM counter_reset_rules WHERE product_id=$product AND license_key=$key";
                using (var reader = command.ExecuteReader())
                    while (reader.Read()) previous.Add(reader.GetString(0), reader.GetInt32(1));

                var name = command.Parameters.Add("$name", SqliteType.Text);
                var frequency = command.Parameters.Add("$freq", SqliteType.Integer);
                var quota = command.Parameters.Add("$quota", SqliteType.Integer);
                var next = command.Parameters.Add("$next", SqliteType.Integer);
                foreach (var rule in file.ResetRules)
                {
                    if (previous.TryGetValue(rule.Name, out var oldQuota) && oldQuota != rule.Default)
                        ChangeBalances(transaction, license, rule.Name, (long)rule.Default - oldQuota, false, now);
                    previous.Remove(rule.Name);

                    // Keep the current period's end when a replacement changes the frequency.
                    command.CommandText = @"INSERT INTO counter_reset_rules(product_id,license_key,name,frequency,quota,next_reset)
                        VALUES($product,$key,$name,$freq,$quota,$next) ON CONFLICT(product_id,license_key,name)
                        DO UPDATE SET frequency=excluded.frequency, quota=excluded.quota";
                    name.Value = rule.Name;
                    frequency.Value = rule.Freq;
                    quota.Value = rule.Default;
                    next.Value = NextReset(Helpers.ToUnixTimestamp(file.SignDate), rule.Freq);
                    command.ExecuteNonQuery();
                }

                foreach (string removed in previous.Keys)
                {
                    command.CommandText = "DELETE FROM counter_reset_rules WHERE product_id=$product AND license_key=$key AND name=$name";
                    name.Value = removed;
                    command.ExecuteNonQuery();
                }
                return true;
            }
        }

        internal static void ApplyDue(SqliteTransaction transaction, LAKeyGeneral license, long now)
        {
            using (var command = Command(transaction, license))
            {
                command.Parameters.AddWithValue("$now", now);
                command.CommandText = @"SELECT name,frequency,quota FROM counter_reset_rules
                    WHERE product_id=$product AND license_key=$key AND next_reset <= $now ORDER BY name";
                var due = new List<CounterResetRule>();
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                        due.Add(new CounterResetRule { Name = reader.GetString(0), Freq = reader.GetInt32(1), Default = reader.GetInt32(2) });

                var next = command.Parameters.Add("$next", SqliteType.Integer);
                var name = command.Parameters.Add("$name", SqliteType.Text);
                foreach (var rule in due)
                {
                    ChangeBalances(transaction, license, rule.Name, rule.Default, true, now);
                    command.CommandText = @"UPDATE counter_reset_rules SET last_reset=$now,next_reset=$next
                        WHERE product_id=$product AND license_key=$key AND name=$name";
                    next.Value = NextReset(now, rule.Freq);
                    name.Value = rule.Name;
                    command.ExecuteNonQuery();
                }
            }
        }

        private static void ChangeBalances(SqliteTransaction transaction, LAKeyGeneral license, string name, long value, bool reset, long now)
        {
            using (var command = Command(transaction, license))
            {
                command.Parameters.AddWithValue("$name", name);
                command.CommandText = @"SELECT object_id,int_value FROM usage_counters
                    WHERE product_id=$product AND license_key=$key AND machine_code='' AND name=$name ORDER BY object_id";
                var changes = new List<ActivityEvent>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        int before = reader.GetInt32(1);
                        long after = reset ? value : before + value;
                        if (after < int.MinValue || after > int.MaxValue)
                            throw new InvalidDataException("The new quota would put a counter outside its integer range.");

                        changes.Add(new ActivityEvent(reset ? "CounterReset" : "CounterQuotaChanged", license)
                            { CounterId = reader.GetInt64(0), Before = before, After = (int)after, Time = now });
                    }
                }

                command.CommandText = @"UPDATE usage_counters SET int_value=CASE WHEN $reset THEN $value ELSE int_value+$value END
                    WHERE product_id=$product AND license_key=$key AND machine_code='' AND name=$name";
                command.Parameters.AddWithValue("$reset", reset);
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
                foreach (var change in changes) ActivityLog.Write(transaction, change, KeyLogStates.Success);
            }
        }
    }
}
