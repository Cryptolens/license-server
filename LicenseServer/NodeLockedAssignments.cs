using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using SKM.V3;

namespace LicenseServer
{
    internal sealed class NodeLockedAssignments
    {
        private readonly string connectionString;
        private readonly LicenseServerConfiguration policy;
        private readonly Dictionary<LAKeyGeneral, LAResult> files = new Dictionary<LAKeyGeneral, LAResult>();
        internal int? CooldownDays => policy.ReassignmentCooldownDays;

        internal NodeLockedAssignments(string databasePath, LicenseServerConfiguration policy,
            IEnumerable<LAResult> imported, IDictionary<string, string> errors)
        {
            this.policy = policy;
            if (string.IsNullOrWhiteSpace(policy.RSAPublicKey) || string.IsNullOrWhiteSpace(policy.ServerKey)
                || policy.CacheLength <= 0 || policy.ReassignmentCooldownDays < 0)
                throw new InvalidOperationException("Local assignments require a signed configuration with signing keys and a positive cache length.");

            connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString();
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS node_license_files (
                        product_id INTEGER NOT NULL, license_key TEXT NOT NULL, publisher TEXT NOT NULL,
                        signed_at INTEGER NOT NULL, PRIMARY KEY(product_id, license_key));
                    CREATE TABLE IF NOT EXISTS node_assignments (
                        product_id INTEGER NOT NULL, license_key TEXT NOT NULL, machine_code TEXT NOT NULL,
                        assigned_at INTEGER NOT NULL, friendly_name TEXT, reusable_at INTEGER,
                        PRIMARY KEY(product_id, license_key, machine_code));";
                command.ExecuteNonQuery();
            }

            // Only the startup file importer verifies publisher signatures. Never take an entitlement from the response cache.
            foreach (var group in imported.Where(x => x.ActivationFileName != null)
                .GroupBy(x => new LAKeyGeneral { ProductId = x.LicenseKey.ProductId, Key = x.LicenseKey.Key }))
            {
                var entry = group.OrderByDescending(x => x.SignDate).First();
                if (!entry.HasSignedAssignmentFields || entry.LicenseKey.MaxNoOfMachines < 0)
                {
                    errors[entry.ActivationFileName] = "Local assignments require a signed machine limit and device list in the license file.";
                    continue;
                }

                var age = DateTime.UtcNow - entry.SignDate;
                if (age.TotalDays < 0 || age.TotalDays >= policy.CacheLength)
                    errors[entry.ActivationFileName] = "The license file needs a current publisher signature.";
                else if (RegisterFile(group.Key, entry))
                    files.Add(group.Key, entry);
                else
                    errors[entry.ActivationFileName] = "A newer license file or a different publisher is registered for these assignments.";
            }
        }

        private SqliteConnection Open()
        {
            var connection = new SqliteConnection(connectionString);
            connection.Open();
            return connection;
        }

        private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, LAKeyGeneral key)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$product", key.ProductId);
            command.Parameters.AddWithValue("$key", key.Key);
            return command;
        }

        private bool RegisterFile(LAKeyGeneral key, LAResult entry)
        {
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = Command(connection, transaction, key))
            {
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(entry.SignDate));
                command.Parameters.AddWithValue("$publisher", policy.RSAPublicKey);
                command.CommandText = "SELECT COUNT(*) FROM node_license_files WHERE product_id=$product AND license_key=$key";
                var firstImport = (long)command.ExecuteScalar() == 0;
                command.CommandText = @"INSERT INTO node_license_files(product_id,license_key,publisher,signed_at)
                    VALUES ($product,$key,$publisher,$signed)
                    ON CONFLICT(product_id,license_key) DO UPDATE SET signed_at = excluded.signed_at
                    WHERE publisher = excluded.publisher AND signed_at <= excluded.signed_at;";
                if (command.ExecuteNonQuery() == 0) return false;
                if (firstImport)
                {
                    int unidentified = 0;
                    foreach (var device in entry.LicenseKey.ActivatedMachines ?? Enumerable.Empty<ActivationData>())
                    {
                        if (device == null || IsFloating(device.Mid)) continue;
                        // Reserve unidentified seats as well. These references can be released but cannot authenticate.
                        var id = ValidId(device.Mid) ? device.Mid : MissingIdPrefix + (++unidentified);
                        command.Parameters.Clear();
                        command.Parameters.AddWithValue("$product", key.ProductId);
                        command.Parameters.AddWithValue("$key", key.Key);
                        command.Parameters.AddWithValue("$id", id);
                        command.Parameters.AddWithValue("$assigned", Helpers.ToUnixTimestamp(device.Time ?? entry.SignDate));
                        command.Parameters.AddWithValue("$name", (object)device.FriendlyName ?? DBNull.Value);
                        command.CommandText = @"INSERT OR IGNORE INTO node_assignments(product_id,license_key,machine_code,assigned_at,friendly_name)
                            VALUES($product,$key,$id,$assigned,$name)";
                        command.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
                return true;
            }
        }

        private const string MissingIdPrefix = "unidentified-import:";
        private static bool IsFloating(string id) => id?.StartsWith("floating:", StringComparison.OrdinalIgnoreCase) == true
            || id?.StartsWith("floating-overdraft:", StringComparison.OrdinalIgnoreCase) == true;
        internal static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 2048
            && !id.Any(char.IsControl) && !IsFloating(id) && !id.StartsWith(MissingIdPrefix, StringComparison.OrdinalIgnoreCase);

        internal bool TryGetFile(LAKeyGeneral key, out LAResult entry) => files.TryGetValue(key, out entry);

        internal string SignedResponse(LAKeyGeneral key, bool getKey, string machineCode, FloatingLeaseStore floating)
        {
            var error = CheckLicense(key, out var file, checkCapacity: true);
            if (error != null) return Helpers.ErrorResponse(error);
            if (!getKey && !ValidId(machineCode)) return Helpers.ErrorResponse("A named-user or device ID is required.");

            var machines = Active(key, getKey ? null : machineCode).Where(device => ValidId(device.Mid))
                .Select(device => new ActivationDataPIV3 { Mid = device.Mid, FriendlyName = device.FriendlyName,
                    Time = Helpers.ToUnixTimestamp(device.Time.Value) }).ToList();
            if (!getKey && machines.Count == 0) return Helpers.ErrorResponse("This named-user or device ID has no local assignment.");
            if (getKey && floating != null)
                machines.AddRange(floating.GetActive(key.ProductId, key.Key).Select(Helpers.FloatingResponseDevice));

            return Helpers.SignLocalResponse(file, machines, policy.ServerKey, preservePublisherFields: true);
        }

        internal string CheckLicense(LAKeyGeneral key, out LAResult entry, bool checkCapacity = false)
        {
            if (!files.TryGetValue(key, out entry)) return "A verified activation file is required for this license.";
            var now = DateTime.UtcNow;
            if (policy.ValidUntil.UtcDateTime <= now) return "The signed server configuration has expired.";
            if (entry.LicenseKey.Block) return "The license is blocked.";
            if (entry.LicenseKey.Expires <= now) return "The license has expired.";
            if ((now - entry.SignDate).TotalDays >= policy.CacheLength || entry.SignDate > now)
                return "The license file needs a current publisher signature.";
            using (var connection = Open())
            using (var command = Command(connection, null, key))
            {
                command.CommandText = "SELECT signed_at FROM node_license_files WHERE product_id=$product AND license_key=$key";
                if (Convert.ToInt64(command.ExecuteScalar()) != Helpers.ToUnixTimestamp(entry.SignDate))
                    return "The activation file has been updated. Restart with the current file.";
                if (checkCapacity && entry.LicenseKey.MaxNoOfMachines > 0)
                {
                    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    command.CommandText = @"SELECT
                        (SELECT COUNT(*) FROM floating_leases WHERE product_id=$product AND license_key=$key AND expires_at > $now)
                        + (SELECT COUNT(*) FROM node_assignments WHERE product_id=$product AND license_key=$key AND reusable_at IS NULL)";
                    if ((long)command.ExecuteScalar() > entry.LicenseKey.MaxNoOfMachines)
                        return "Current assignments exceed the signed seat limit. Release seats before issuing new responses.";
                }
            }
            return null;
        }

        internal List<ActivationData> Active(LAKeyGeneral key, string id = null)
        {
            using (var connection = Open())
            using (var command = Command(connection, null, key))
            {
                command.CommandText = @"SELECT machine_code, assigned_at, friendly_name FROM node_assignments
                    WHERE product_id=$product AND license_key=$key AND reusable_at IS NULL";
                if (id != null)
                {
                    command.CommandText += " AND machine_code=$id";
                    command.Parameters.AddWithValue("$id", id);
                }
                command.CommandText += " ORDER BY machine_code";
                var result = new List<ActivationData>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                        result.Add(new ActivationData { Mid = reader.GetString(0),
                            Time = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)).UtcDateTime,
                            FriendlyName = reader.IsDBNull(2) ? null : reader.GetString(2) });
                }
                return result;
            }
        }

        // Both grant paths run this count under SQLite's writer lock.
        internal const string OccupiedSeats = @"SELECT
            (SELECT COUNT(*) FROM floating_leases WHERE product_id=$product AND license_key=$key AND expires_at > $now)
            + (SELECT COUNT(*) FROM node_assignments WHERE product_id=$product AND license_key=$key
                AND (reusable_at IS NULL OR reusable_at > $now))";

        internal string Change(LAKeyGeneral key, string id, bool release)
        {
            var error = CheckLicense(key, out var file);
            if (error != null) return error;
            if (!ValidId(id) && !(release && id?.StartsWith(MissingIdPrefix, StringComparison.Ordinal) == true))
                return "Enter a valid named-user or device ID.";
            if (release && !CooldownDays.HasValue) return "The publisher has disabled reassignment.";

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = Command(connection, transaction, key))
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$now", now);
                command.CommandText = "SELECT signed_at FROM node_license_files WHERE product_id=$product AND license_key=$key";
                if (Convert.ToInt64(command.ExecuteScalar()) != Helpers.ToUnixTimestamp(file.SignDate))
                    return "The activation file has been updated. Restart with the current file.";

                if (release)
                {
                    command.Parameters.AddWithValue("$reuse", now + (long)CooldownDays.Value * 86400);
                    command.CommandText = @"UPDATE node_assignments SET reusable_at=$reuse WHERE product_id=$product
                        AND license_key=$key AND machine_code=$id AND reusable_at IS NULL";
                    if (command.ExecuteNonQuery() == 0) return "This ID has no active assignment.";
                }
                else
                {
                    command.CommandText = @"SELECT reusable_at FROM node_assignments WHERE product_id=$product
                        AND license_key=$key AND machine_code=$id";
                    var reuse = command.ExecuteScalar();
                    if (reuse == DBNull.Value) return null; // An existing assignment consumes one seat.
                    if (reuse != null && (long)reuse > now) return "This assignment is in its cooldown period.";

                    command.CommandText = OccupiedSeats;
                    if (file.LicenseKey.MaxNoOfMachines > 0 && (long)command.ExecuteScalar() >= file.LicenseKey.MaxNoOfMachines)
                        return "All seats are assigned, floating, or in their cooldown period.";

                    command.CommandText = @"INSERT INTO node_assignments(product_id,license_key,machine_code,assigned_at)
                        VALUES($product,$key,$id,$now) ON CONFLICT(product_id,license_key,machine_code)
                        DO UPDATE SET assigned_at=excluded.assigned_at, reusable_at=NULL, friendly_name=NULL";
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
                return null;
            }
        }
    }
}
