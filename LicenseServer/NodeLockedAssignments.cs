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
        private readonly ActivityLog activity;
        private readonly Dictionary<LAKeyGeneral, LAResult> files = new Dictionary<LAKeyGeneral, LAResult>();
        internal IEnumerable<LAResult> OnlineLicenses => files.Values.Where(file => file.OnlinePublisherPayload != null);
        internal int CooldownDays => policy.ReassignmentCooldownDays ?? 0;

        internal NodeLockedAssignments(string databasePath, LicenseServerConfiguration policy,
            IEnumerable<LAResult> imported, IDictionary<string, string> errors, ActivityLog activity = null)
        {
            this.policy = policy;
            this.activity = activity ?? new ActivityLog(databasePath);
            if (activity == null) this.activity.Initialize();
            bool mlDsaPolicy = policy.MlDsaOnlyOnline || !string.IsNullOrWhiteSpace(policy.MlDsaPublisherKey);
            if ((!mlDsaPolicy && (string.IsNullOrWhiteSpace(policy.RSAPublicKey) || string.IsNullOrWhiteSpace(policy.ServerKey)))
                || policy.CacheLength <= 0 || policy.ReassignmentCooldownDays < 0)
                throw new InvalidOperationException("Local assignments require a signed configuration with signing keys and a positive cache length.");

            connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString();
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS node_license_files (
                        product_id INTEGER NOT NULL, license_key TEXT NOT NULL, publisher TEXT NOT NULL,
                        signed_at INTEGER NOT NULL, online_claims_hash TEXT, PRIMARY KEY(product_id, license_key));
                    CREATE TABLE IF NOT EXISTS node_assignments (
                        product_id INTEGER NOT NULL, license_key TEXT NOT NULL, machine_code TEXT NOT NULL,
                        assigned_at INTEGER NOT NULL, friendly_name TEXT, reusable_at INTEGER, last_active_at INTEGER,
                        PRIMARY KEY(product_id, license_key, machine_code));";
                command.ExecuteNonQuery();

                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('node_assignments') WHERE name='last_active_at'";
                if ((long)command.ExecuteScalar() == 0)
                {
                    command.CommandText = "ALTER TABLE node_assignments ADD COLUMN last_active_at INTEGER";
                    command.ExecuteNonQuery();
                }
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('node_license_files') WHERE name='online_claims_hash'";
                if ((long)command.ExecuteScalar() == 0)
                {
                    command.CommandText = "ALTER TABLE node_license_files ADD COLUMN online_claims_hash TEXT";
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }

            // Only verified file sources can authorize locally signed assignments.
            foreach (var group in imported.Where(x => x.ActivationFileName != null)
                .GroupBy(x => new LAKeyGeneral { ProductId = x.LicenseKey.ProductId, Key = x.LicenseKey.Key }))
            {
                var entry = group.OrderByDescending(x => x.SignDate).First();
                using (var connection = Open())
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    var error = RegisterFile(connection, transaction, group.Key, entry);
                    if (error != null)
                        errors[entry.ActivationFileName] = error;
                    else
                    {
                        transaction.Commit();
                        SetFile(group.Key, entry);
                    }
                }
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

        internal string RegisterFile(SqliteConnection connection, SqliteTransaction transaction, LAKeyGeneral key, LAResult entry)
        {
            if (policy.MlDsaOnlyOnline && entry.OnlinePublisherPayload == null)
                return "A verified online ML-DSA license is required.";
            if (!string.IsNullOrEmpty(policy.MlDsaPublisherKey) && entry.OfflinePublisherPayload == null)
                return "An ML-DSA publisher entitlement is required.";

            if (!entry.HasSignedAssignmentFields || entry.LicenseKey.MaxNoOfMachines < 0)
                return "Local assignments require a signed machine limit and device list in the license file.";
            var age = DateTime.UtcNow - entry.SignDate;
            var futureSkew = entry.OnlinePublisherPayload != null ? OnlinePublisherTrust.AllowedFutureSignatureSkew : TimeSpan.Zero;
            if (age < -futureSkew || age.TotalDays >= policy.CacheLength)
                return "The license file needs a current publisher signature.";

            using (var command = Command(connection, transaction, key))
            {
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(entry.SignDate));
                // The signed configuration can retain the legacy publisher identifier to migrate existing assignments.
                var publisherId = string.IsNullOrWhiteSpace(policy.RSAPublicKey)
                    ? "ML-DSA:" + policy.MlDsaPublisherId : policy.RSAPublicKey;
                command.Parameters.AddWithValue("$publisher", publisherId);
                command.CommandText = "SELECT COUNT(*) FROM node_license_files WHERE product_id=$product AND license_key=$key";
                var firstImport = (long)command.ExecuteScalar() == 0;
                command.Parameters.AddWithValue("$hash", (object)entry.OnlineClaimsHash ?? DBNull.Value);
                // Keep the newest signed state. Conflicting online claims at the same timestamp
                // cannot be ordered, so neither version is usable until a newer snapshot arrives.
                command.CommandText = @"INSERT INTO node_license_files(product_id,license_key,publisher,signed_at,online_claims_hash)
                    VALUES ($product,$key,$publisher,$signed,$hash)
                    ON CONFLICT(product_id,license_key) DO UPDATE SET
                        signed_at = excluded.signed_at,
                        online_claims_hash = CASE
                            WHEN signed_at = excluded.signed_at AND online_claims_hash IS NOT NULL
                                AND online_claims_hash <> excluded.online_claims_hash THEN ''
                            ELSE excluded.online_claims_hash END
                    WHERE publisher = excluded.publisher AND
                        (signed_at < excluded.signed_at OR (signed_at = excluded.signed_at AND
                            (online_claims_hash IS NULL OR excluded.online_claims_hash IS NOT NULL)));";
                if (command.ExecuteNonQuery() == 0 &&
                    (entry.OnlineClaimsHash == null || !MatchesRegisteredSnapshot(connection, transaction, key, entry)))
                    return "A newer license file or a different publisher is registered for these assignments.";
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
                        if (command.ExecuteNonQuery() != 0)
                            ActivityLog.Write(transaction, new ActivityEvent("AssignSeat", key, ValidId(device.Mid) ? device.Mid : null)
                                { Source = "signedFile" }, KeyLogStates.Success);
                    }
                }
                return null;
            }
        }

        private const string MissingIdPrefix = "unidentified-import:";
        internal static bool IsFloating(string id) => id?.StartsWith("floating:", StringComparison.OrdinalIgnoreCase) == true
            || id?.StartsWith("floating-overdraft:", StringComparison.OrdinalIgnoreCase) == true;
        internal static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 2048
            && !id.Any(char.IsControl) && !IsFloating(id) && !id.StartsWith(MissingIdPrefix, StringComparison.OrdinalIgnoreCase);

        internal bool TryGetFile(LAKeyGeneral key, out LAResult entry) => files.TryGetValue(key, out entry);

        internal void SetFile(LAKeyGeneral key, LAResult entry)
        {
            if (entry == null) files.Remove(key);
            else files[key] = entry;
        }

        internal string SetOnlinePublisherLicense(LAKeyGeneral key, LAResult entry)
        {
            if (entry?.OnlinePublisherPayload == null)
            {
                if (TryGetFile(key, out var current) && current.OnlinePublisherPayload != null) SetFile(key, null);
                return null;
            }

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                var error = RegisterFile(connection, transaction, key, entry);
                if (error != null) return error;
                transaction.Commit();
                SetFile(key, entry);
                return null;
            }
        }

        internal string SignedResponse(LAKeyGeneral key, bool getKey, string machineCode, FloatingLeaseStore floating,
            ActivityEvent entry = null, Func<string, string> mlDsaSigner = null)
        {
            entry = entry ?? new ActivityEvent(getKey ? "GetKey" : "Activate", key, machineCode);
            entry.LocalNodes = true;
            entry.LocalFloating = floating != null;
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: getKey))
            {
                var error = CheckLicense(connection, transaction, key, out var file, checkNamedCapacity: true, activation: getKey ? null : entry);
                entry.File = file;
                if (error != null) return Reject(error);
                if (!getKey && !ValidId(machineCode)) return Reject("A named-user or device ID is required.");

                var seats = ReadAssignments(connection, transaction, key, getKey ? null : machineCode);
                var machines = seats.Select(seat => seat.Device).Where(device => ValidId(device.Mid))
                    .Select(device => new ActivationDataPIV3 { Mid = device.Mid, FriendlyName = device.FriendlyName,
                        Time = Helpers.ToUnixTimestamp(device.Time.Value) }).ToList();
                if (!getKey && machines.Count == 0) return Reject("This named-user or device ID has no local assignment.");
                if (getKey && floating != null)
                {
                    var leases = floating.GetActive(key.ProductId, key.Key, transaction);
                    if (file.LicenseKey.MaxNoOfMachines > 0 && leases.Count(d => !(d is FloatingDevice f && f.IsOverdraft)) > file.LicenseKey.MaxNoOfMachines)
                        return Reject("Active regular floating leases exceed the signed limit. Release leases or wait for them to expire.");
                    machines.AddRange(leases.Select(Helpers.FloatingResponseDevice));
                }

                var response = Helpers.SignLocalResponse(file, machines, policy.ServerKey,
                    preservePublisherFields: true, mlDsaSigner: mlDsaSigner);
                if (!getKey)
                {
                    using (var command = Command(connection, transaction, key))
                    {
                        command.CommandText = @"UPDATE node_assignments SET last_active_at=$now
                            WHERE product_id=$product AND license_key=$key AND machine_code=$id AND reusable_at IS NULL";
                        entry.Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        command.Parameters.AddWithValue("$now", entry.Time);
                        command.Parameters.AddWithValue("$id", machineCode);
                        command.ExecuteNonQuery();
                    }
                    entry.SuccessState = KeyLogStates.ExistingMachine;
                    ActivityLog.Commit(transaction, entry);
                }
                else { transaction.Commit(); activity.TryRecord(entry, KeyLogStates.Success); }
                return response;

                string Reject(string message)
                {
                    if (getKey) { transaction.Commit(); activity.TryRecord(entry, KeyLogStates.Denied); }
                    else ActivityLog.Commit(transaction, entry, KeyLogStates.Denied);
                    return Helpers.ErrorResponse(message);
                }
            }
        }

        internal string CheckLicense(LAKeyGeneral key, out LAResult entry, ActivityEvent activation = null)
        {
            using (var connection = Open())
                return CheckLicense(connection, null, key, out entry, checkNamedCapacity: false, activation: activation);
        }

        internal string CheckLicense(SqliteConnection connection, SqliteTransaction transaction, LAKeyGeneral key,
            out LAResult entry, bool checkNamedCapacity, ActivityEvent activation = null)
        {
            if (!files.TryGetValue(key, out entry)) return "A verified activation file is required for this license.";
            if (policy.MlDsaOnlyOnline && entry.OnlinePublisherPayload == null)
                return "A verified online ML-DSA license is required.";
            if (!string.IsNullOrEmpty(policy.MlDsaPublisherKey) && entry.OfflinePublisherPayload == null)
                return "An ML-DSA publisher entitlement is required.";
            var now = DateTime.UtcNow;
            if (policy.ValidUntil.UtcDateTime <= now) return "The signed server configuration has expired.";
            if (entry.LicenseKey.Block)
            {
                if (activation != null) activation.DeniedState = KeyLogStates.BlockedKey;
                return "The license is blocked.";
            }
            if (entry.LicenseKey.Expires <= now) return "The license has expired.";
            var futureSkew = entry.OnlinePublisherPayload != null ? OnlinePublisherTrust.AllowedFutureSignatureSkew : TimeSpan.Zero;
            if ((now - entry.SignDate).TotalDays >= policy.CacheLength || entry.SignDate - now > futureSkew)
                return "The license file needs a current publisher signature.";
            using (var command = Command(connection, transaction, key))
            {
                if (!MatchesRegisteredSnapshot(connection, transaction, key, entry))
                    return "The activation file has been updated. Restart with the current file.";
                if (checkNamedCapacity && entry.LicenseKey.MaxNoOfMachines > 0)
                {
                    command.CommandText = @"SELECT COUNT(*) FROM node_assignments
                        WHERE product_id=$product AND license_key=$key AND reusable_at IS NULL";
                    if ((long)command.ExecuteScalar() > entry.LicenseKey.MaxNoOfMachines)
                    {
                        if (activation != null) activation.DeniedState = KeyLogStates.NodeLimitReached;
                        return "Current node-locked assignments exceed the signed seat limit. Release assignments before issuing new responses.";
                    }
                }
            }
            return null;
        }

        private bool MatchesRegisteredSnapshot(SqliteConnection connection, SqliteTransaction transaction, LAKeyGeneral key, LAResult entry)
        {
            using (var command = Command(connection, transaction, key))
            {
                var publisherId = string.IsNullOrWhiteSpace(policy.RSAPublicKey)
                    ? "ML-DSA:" + policy.MlDsaPublisherId : policy.RSAPublicKey;
                command.Parameters.AddWithValue("$publisher", publisherId);
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(entry.SignDate));
                command.Parameters.AddWithValue("$hash", (object)entry.OnlineClaimsHash ?? DBNull.Value);
                command.CommandText = @"SELECT 1 FROM node_license_files
                    WHERE product_id=$product AND license_key=$key AND publisher=$publisher AND (
                        ($hash IS NULL AND online_claims_hash IS NULL AND signed_at=$signed) OR
                        (online_claims_hash=$hash AND signed_at>=$signed));";
                return command.ExecuteScalar() != null;
            }
        }

        internal List<LocalSeat> Active(LAKeyGeneral key)
        {
            using (var connection = Open())
                return ReadAssignments(connection, null, key, null);
        }

        internal List<LocalSeat> ReservedSeats(LAKeyGeneral key)
        {
            using (var connection = Open())
                return ReadAssignments(connection, null, key, null, includeCooldown: true);
        }

        internal IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> LocallyActivatedSeats()
        {
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"SELECT machine_code, assigned_at, friendly_name, last_active_at, reusable_at, product_id, license_key
                    FROM node_assignments WHERE reusable_at IS NULL AND last_active_at IS NOT NULL
                    ORDER BY last_active_at DESC, product_id, license_key, machine_code";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var key = new LAKeyGeneral { ProductId = reader.GetInt32(5), Key = reader.GetString(6) };
                        // Removing a license preserves its assignments for a later reimport.
                        if (files.ContainsKey(key))
                            yield return new KeyValuePair<LAKeyGeneral, LocalSeat>(key, ReadSeat(reader));
                    }
                }
            }
        }

        private static List<LocalSeat> ReadAssignments(SqliteConnection connection, SqliteTransaction transaction,
            LAKeyGeneral key, string id, bool includeCooldown = false)
        {
            using (var command = Command(connection, transaction, key))
            {
                command.CommandText = @"SELECT machine_code, assigned_at, friendly_name, last_active_at, reusable_at
                    FROM node_assignments WHERE product_id=$product AND license_key=$key";
                if (includeCooldown)
                {
                    command.CommandText += " AND (reusable_at IS NULL OR reusable_at > $now)";
                    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                }
                else
                {
                    command.CommandText += " AND reusable_at IS NULL";
                }
                if (id != null)
                {
                    command.CommandText += " AND machine_code=$id";
                    command.Parameters.AddWithValue("$id", id);
                }
                command.CommandText += " ORDER BY reusable_at, machine_code";
                var result = new List<LocalSeat>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                        result.Add(ReadSeat(reader));
                }
                return result;
            }
        }

        private static LocalSeat ReadSeat(SqliteDataReader reader)
        {
            var device = new ActivationData
            {
                Mid = reader.GetString(0),
                Time = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)).UtcDateTime,
                FriendlyName = reader.IsDBNull(2) ? null : reader.GetString(2)
            };
            DateTime? lastActive = reader.IsDBNull(3) ? (DateTime?)null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)).UtcDateTime;
            long? reusableAt = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
            return new LocalSeat(device, lastActive, reusableAt);
        }

        internal string Change(LAKeyGeneral key, string id, bool release, string friendlyName = null)
        {
            var entry = new ActivityEvent(release ? "RemoveAssignment" : "AssignSeat", key, ValidId(id) ? id : null);
            var error = Change(key, id, release, friendlyName, entry);
            if (!entry.Recorded) activity.TryRecord(entry, error == null ? KeyLogStates.Success : KeyLogStates.Denied);
            return error;
        }

        private string Change(LAKeyGeneral key, string id, bool release, string friendlyName, ActivityEvent entry)
        {
            var error = CheckLicense(key, out var file);
            if (error != null) return error;
            if (!ValidId(id) && !(release && id?.StartsWith(MissingIdPrefix, StringComparison.Ordinal) == true))
                return "Enter a valid named-user or device ID.";
            friendlyName = string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim();
            if (!release && friendlyName != null && (friendlyName.Length > 256 || friendlyName.Any(char.IsControl)))
                return "Enter a friendly name of up to 256 characters on one line.";

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = Command(connection, transaction, key))
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$now", now);
                if (!MatchesRegisteredSnapshot(connection, transaction, key, file))
                    return "The activation file has been updated. Restart with the current file.";

                if (release)
                {
                    command.Parameters.AddWithValue("$reuse", now + (long)CooldownDays * 86400);
                    command.CommandText = @"UPDATE node_assignments SET reusable_at=$reuse WHERE product_id=$product
                        AND license_key=$key AND machine_code=$id AND reusable_at IS NULL";
                    if (command.ExecuteNonQuery() == 0) return "This ID has no active assignment.";
                }
                else
                {
                    command.Parameters.AddWithValue("$name", (object)friendlyName ?? DBNull.Value);
                    command.CommandText = @"SELECT reusable_at FROM node_assignments WHERE product_id=$product
                        AND license_key=$key AND machine_code=$id";
                    var reuse = command.ExecuteScalar();
                    if (reuse == DBNull.Value)
                    {
                        if (friendlyName == null) return null;
                        command.CommandText = @"UPDATE node_assignments SET friendly_name=$name
                            WHERE product_id=$product AND license_key=$key AND machine_code=$id";
                        command.ExecuteNonQuery();
                        ActivityLog.Commit(transaction, entry);
                        return null;
                    }
                    if (reuse != null && (long)reuse > now) return "This assignment is in its cooldown period.";

                    command.CommandText = @"SELECT COUNT(*) FROM node_assignments
                        WHERE product_id=$product AND license_key=$key AND (reusable_at IS NULL OR reusable_at > $now)";
                    if (file.LicenseKey.MaxNoOfMachines > 0 && (long)command.ExecuteScalar() >= file.LicenseKey.MaxNoOfMachines)
                        return "All node-locked seats are assigned or in their cooldown period.";

                    command.CommandText = @"INSERT INTO node_assignments(product_id,license_key,machine_code,assigned_at,friendly_name)
                        VALUES($product,$key,$id,$now,$name) ON CONFLICT(product_id,license_key,machine_code)
                        DO UPDATE SET assigned_at=excluded.assigned_at, reusable_at=NULL, last_active_at=NULL, friendly_name=excluded.friendly_name";
                    command.ExecuteNonQuery();
                }
                ActivityLog.Commit(transaction, entry);
                return null;
            }
        }
    }
}
