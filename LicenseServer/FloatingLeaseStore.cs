using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using SKM.V3;

namespace LicenseServer
{
    public sealed class FloatingLeaseStore
    {
        private readonly string connectionString;

        public FloatingLeaseStore(string databasePath)
            : this(databasePath, null) { }

        internal FloatingLeaseStore(string databasePath, ActivityLog activity)
        {
            if (activity == null) new ActivityLog(databasePath).Initialize();
            var settings = new SqliteConnectionStringBuilder { DataSource = databasePath };
            using (var connection = new SqliteConnection(settings.ToString()))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    command.Transaction = transaction;
                    command.CommandText = @"
                        CREATE TABLE IF NOT EXISTS floating_leases (
                            product_id      INTEGER NOT NULL,
                            license_key     TEXT NOT NULL,
                            machine_code    TEXT NOT NULL,
                            activated_at    INTEGER NOT NULL,
                            last_renewed_at INTEGER NOT NULL,
                            expires_at      INTEGER NOT NULL,
                            friendly_name   TEXT,
                            remote_endpoint TEXT,
                            is_overdraft INTEGER NOT NULL DEFAULT 0,
                            lease_id TEXT,
                            PRIMARY KEY (product_id, license_key, machine_code)
                        );
                        CREATE INDEX IF NOT EXISTS ix_floating_leases_license_expiry
                            ON floating_leases (product_id, license_key, expires_at);
                        DELETE FROM floating_leases WHERE expires_at <= $now;";
                    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    command.ExecuteNonQuery();
                    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('floating_leases') WHERE name='is_overdraft'";
                    if ((long)command.ExecuteScalar() == 0)
                    {
                        command.CommandText = "ALTER TABLE floating_leases ADD COLUMN is_overdraft INTEGER NOT NULL DEFAULT 0";
                        command.ExecuteNonQuery();
                    }

                    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('floating_leases') WHERE name='lease_id'";
                    if ((long)command.ExecuteScalar() == 0)
                    {
                        command.CommandText = "ALTER TABLE floating_leases ADD COLUMN lease_id TEXT";
                        command.ExecuteNonQuery();
                    }

                    command.CommandText = "UPDATE floating_leases SET lease_id=lower(hex(randomblob(16))) WHERE lease_id IS NULL";
                    command.ExecuteNonQuery();
                    transaction.Commit();
                }
            }

            settings.Mode = SqliteOpenMode.ReadWrite;
            connectionString = settings.ToString();
        }

        // Sign inside the transaction so a signing failure cannot reserve a seat.
        // The caller receives the response only after the grant is durable.
        internal string TryGrant(int productId, string licenseKey, string machineCode, string friendlyName,
            string remoteEndpoint, int durationSeconds, int seatLimit, Func<ActivationData, string> sign,
            int maxOverdraft = 0, ActivityEvent activity = null, Func<SqliteConnection, SqliteTransaction, string> validate = null)
        {
            activity = activity ?? new ActivityEvent("Activate", new LAKeyGeneral { ProductId = productId, Key = licenseKey }, machineCode);
            activity.MaxOverdraft = Math.Max(0, maxOverdraft);
            activity.LocalFloating = true;
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                // Take SQLite's writer lock before reading capacity, even across server processes.
                using (var transaction = connection.BeginTransaction(deferred: false))
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    activity.Time = now;
                    var error = validate?.Invoke(connection, transaction);
                    if (error != null)
                    {
                        activity.LicenseValidationFailed = true;
                        ActivityLog.Commit(transaction, activity, KeyLogStates.Denied);
                        return Helpers.ErrorResponse(error);
                    }
                    bool isOverdraft = false;
                    var activatedAt = now;
                    var expiresAt = now + durationSeconds;
                    command.Parameters.AddWithValue("$product", productId);
                    command.Parameters.AddWithValue("$key", licenseKey);
                    command.Parameters.AddWithValue("$machine", machineCode);
                    command.Parameters.AddWithValue("$now", now);
                    command.CommandText = @"
                        SELECT activated_at, expires_at, friendly_name, is_overdraft FROM floating_leases
                        WHERE product_id = $product AND license_key = $key
                          AND machine_code = $machine AND expires_at > $now;";
                    bool renewing;
                    using (var reader = command.ExecuteReader())
                    {
                        renewing = reader.Read();
                        if (renewing)
                        {
                            activatedAt = reader.GetInt64(0);
                            isOverdraft = reader.GetBoolean(3);
                            // An earlier signed response can still be valid until its original expiry.
                            expiresAt = Math.Max(expiresAt, reader.GetInt64(1));
                            if (string.IsNullOrWhiteSpace(friendlyName) && !reader.IsDBNull(2))
                                friendlyName = reader.GetString(2);
                        }
                    }

                    if (!renewing)
                    {
                        command.CommandText = @"
                            DELETE FROM floating_leases
                            WHERE product_id = $product AND license_key = $key AND expires_at <= $now;";
                        command.ExecuteNonQuery();
                    }

                    if (seatLimit > 0)
                    {
                        // Exclude this device so it can renew at capacity. A lower license limit applies to renewals too.
                        command.CommandText = @"
                            SELECT COUNT(*) FROM floating_leases
                            WHERE product_id = $product AND license_key = $key
                              AND expires_at > $now AND machine_code <> $machine;";
                        var otherDevices = (long)command.ExecuteScalar();
                        if (otherDevices >= (long)seatLimit + activity.MaxOverdraft.Value)
                        {
                            activity.DeniedState = KeyLogStates.FloatingLimitReached;
                            ActivityLog.Commit(transaction, activity, KeyLogStates.Denied);
                            return null;
                        }
                        // A regular lease keeps its classification when renewing into the overdraft range.
                        isOverdraft = otherDevices >= seatLimit && (!renewing || isOverdraft);
                    }
                    else isOverdraft = false;

                    // Keep the ID on renewal. A later grant to the same device must have a different release button target.
                    command.CommandText = @"
                        INSERT INTO floating_leases
                            (product_id, license_key, machine_code, activated_at, last_renewed_at, expires_at, friendly_name, remote_endpoint, is_overdraft, lease_id)
                        VALUES ($product, $key, $machine, $activated, $now, $expires, $name, $endpoint, $overdraft, lower(hex(randomblob(16))))
                        ON CONFLICT (product_id, license_key, machine_code) DO UPDATE SET
                            last_renewed_at = excluded.last_renewed_at, expires_at = excluded.expires_at,
                            friendly_name = excluded.friendly_name, remote_endpoint = excluded.remote_endpoint,
                            is_overdraft = excluded.is_overdraft;";
                    command.Parameters.AddWithValue("$overdraft", isOverdraft);
                    command.Parameters.AddWithValue("$activated", activatedAt);
                    command.Parameters.AddWithValue("$expires", expiresAt);
                    command.Parameters.AddWithValue("$name", (object)friendlyName ?? DBNull.Value);
                    command.Parameters.AddWithValue("$endpoint", (object)remoteEndpoint ?? DBNull.Value);
                    command.ExecuteNonQuery();

                    var response = sign(Activation(machineCode, friendlyName, remoteEndpoint, activatedAt, expiresAt, isOverdraft));
                    if (renewing) activity.EventName = "Renew";
                    activity.SuccessState = isOverdraft ? KeyLogStates.FloatingOverdraft : KeyLogStates.Floating;
                    activity.LeaseExpiry = expiresAt;
                    ActivityLog.Commit(transaction, activity);
                    return response;
                }
            }
        }

        internal List<ActivationData> GetActive(int productId, string licenseKey, SqliteTransaction transaction = null)
        {
            var key = new LAKeyGeneral { ProductId = productId, Key = licenseKey };
            var seats = transaction == null ? ReadActive(key) : ReadActive(transaction.Connection, transaction, key, false);
            return seats.Select(pair => pair.Value.Device).ToList();
        }

        internal ILookup<LAKeyGeneral, LocalSeat> GetActiveByLicense() =>
            ReadActive(null).ToLookup(pair => pair.Key, pair => pair.Value);

        internal IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> ActiveByExpiry(IEnumerable<LAKey> loadedLicenses)
        {
            if (loadedLicenses == null)
                return ReadActive(null, byExpiry: true);

            var loaded = new HashSet<LAKeyGeneral>(loadedLicenses.Select(LocalLicenseFiles.Identity));
            return ReadActive(null, byExpiry: true).Where(pair => loaded.Contains(pair.Key));
        }

        private IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> ReadActive(LAKeyGeneral? license, bool byExpiry = false)
        {
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                foreach (var seat in ReadActive(connection, null, license, byExpiry)) yield return seat;
            }
        }

        private static IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> ReadActive(SqliteConnection connection,
            SqliteTransaction transaction, LAKeyGeneral? license, bool byExpiry)
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"
                    SELECT machine_code, friendly_name, remote_endpoint, activated_at, expires_at, product_id, license_key, last_renewed_at, is_overdraft, lease_id
                    FROM floating_leases WHERE expires_at > $now";
                if (license.HasValue)
                {
                    command.CommandText += " AND product_id = $product AND license_key = $key";
                    command.Parameters.AddWithValue("$product", license.Value.ProductId);
                    command.Parameters.AddWithValue("$key", license.Value.Key);
                }
                command.CommandText += byExpiry ? " ORDER BY expires_at, product_id, license_key, machine_code"
                    : " ORDER BY product_id, license_key, machine_code";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var key = new LAKeyGeneral { ProductId = reader.GetInt32(5), Key = reader.GetString(6) };
                        var device = Activation(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(8));
                        var lastActive = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(7)).UtcDateTime;
                        yield return new KeyValuePair<LAKeyGeneral, LocalSeat>(key, new LocalSeat(device, lastActive, floatingLeaseId: reader.GetString(9)));
                    }
                }
            }
        }

        internal bool Release(int productId, string licenseKey, string machineCode, ActivityEvent activity = null)
        {
            var key = new LAKeyGeneral { ProductId = productId, Key = licenseKey };
            return Release(key, machineCode, null, activity);
        }

        internal bool ReleaseFromDashboard(LAKeyGeneral key, Guid leaseId)
        {
            return Release(key, null, leaseId, null);
        }

        private bool Release(LAKeyGeneral key, string machineCode, Guid? leaseId, ActivityEvent activity)
        {
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction(deferred: false))
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    command.Parameters.AddWithValue("$product", key.ProductId);
                    command.Parameters.AddWithValue("$key", (object)key.Key ?? DBNull.Value);
                    command.CommandText = "DELETE FROM floating_leases WHERE product_id=$product AND license_key=$key";
                    if (leaseId.HasValue)
                    {
                        command.CommandText += " AND lease_id=$lease AND expires_at>$now";
                        command.Parameters.AddWithValue("$lease", leaseId.Value.ToString("N"));
                        command.Parameters.AddWithValue("$now", now);
                    }
                    else
                    {
                        command.CommandText += " AND machine_code=$machine";
                        command.Parameters.AddWithValue("$machine", (object)machineCode ?? DBNull.Value);
                    }

                    command.CommandText += " RETURNING machine_code, expires_at, is_overdraft";
                    bool removed;
                    using (var reader = command.ExecuteReader())
                    {
                        removed = reader.Read();
                        activity = activity ?? new ActivityEvent(nameof(APIMethod.Deactivate), key, removed ? reader.GetString(0) : machineCode);
                        if (removed)
                        {
                            activity.LeaseExpiry = reader.GetInt64(1);
                            activity.ReleasedOverdraft = reader.GetBoolean(2);
                        }
                    }

                    if (leaseId.HasValue)
                    {
                        activity.File = Program.FindLoadedLicense(key);
                        activity.LocalNodes = Program.NamedAssignments != null;
                        activity.EventName = "ReleaseFloatingSeat";
                    }

                    activity.LocalFloating = true;
                    activity.Time = now;
                    if (!(activity.LeaseExpiry > now)) activity.EventName = "AlreadyReleased";
                    activity.SuccessState = KeyLogStates.FloatingReleased;
                    ActivityLog.Commit(transaction, activity);
                    return removed;
                }
            }
        }

        internal void GetActiveCounts(out long licenses, out long machines)
        {
            using (var connection = new SqliteConnection(connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
                    SELECT COUNT(*), COALESCE(SUM(seats), 0) FROM (
                        SELECT COUNT(*) AS seats FROM floating_leases
                        WHERE expires_at > $now GROUP BY product_id, license_key
                    );";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                using (var reader = command.ExecuteReader())
                {
                    reader.Read();
                    licenses = reader.GetInt64(0);
                    machines = reader.GetInt64(1);
                }
            }
        }

        private static ActivationData Activation(string machineCode, string friendlyName, string endpoint, long activatedAt, long expiresAt, bool isOverdraft)
        {
            return new FloatingDevice
            {
                IsOverdraft = isOverdraft,
                Mid = machineCode,
                FriendlyName = friendlyName,
                IP = endpoint,
                Time = DateTimeOffset.FromUnixTimeSeconds(activatedAt).UtcDateTime,
                FloatingExpires = DateTimeOffset.FromUnixTimeSeconds(expiresAt).UtcDateTime
            };
        }
    }
}
