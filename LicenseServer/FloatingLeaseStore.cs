using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using SKM.V3;

namespace LicenseServer
{
    public sealed class FloatingLeaseStore
    {
        private readonly string connectionString;

        public FloatingLeaseStore(string databasePath)
        {
            var settings = new SqliteConnectionStringBuilder { DataSource = databasePath };
            using (var connection = new SqliteConnection(settings.ToString()))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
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
                        PRIMARY KEY (product_id, license_key, machine_code)
                    );
                    CREATE INDEX IF NOT EXISTS ix_floating_leases_license_expiry
                        ON floating_leases (product_id, license_key, expires_at);
                    DELETE FROM floating_leases WHERE expires_at <= $now;";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                command.ExecuteNonQuery();
            }

            settings.Mode = SqliteOpenMode.ReadWrite;
            connectionString = settings.ToString();
        }

        // Sign inside the transaction so a signing failure cannot reserve a seat.
        // The caller receives the response only after the grant is durable.
        internal string TryGrant(int productId, string licenseKey, string machineCode, string friendlyName,
            string remoteEndpoint, int durationSeconds, int seatLimit, Func<ActivationData, string> sign, bool shareNamedSeats = false)
        {
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                // Take SQLite's writer lock before reading capacity, even across server processes.
                using (var transaction = connection.BeginTransaction(deferred: false))
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var activatedAt = now;
                    var expiresAt = now + durationSeconds;
                    command.Parameters.AddWithValue("$product", productId);
                    command.Parameters.AddWithValue("$key", licenseKey);
                    command.Parameters.AddWithValue("$machine", machineCode);
                    command.Parameters.AddWithValue("$now", now);
                    command.CommandText = @"
                        SELECT activated_at, expires_at FROM floating_leases
                        WHERE product_id = $product AND license_key = $key
                          AND machine_code = $machine AND expires_at > $now;";
                    bool renewing;
                    using (var reader = command.ExecuteReader())
                    {
                        renewing = reader.Read();
                        if (renewing)
                        {
                            activatedAt = reader.GetInt64(0);
                            // An earlier signed response can still be valid until its original expiry.
                            expiresAt = Math.Max(expiresAt, reader.GetInt64(1));
                        }
                    }

                    if (!renewing)
                    {
                        command.CommandText = @"
                            DELETE FROM floating_leases
                            WHERE product_id = $product AND license_key = $key AND expires_at <= $now;";
                        command.ExecuteNonQuery();
                        command.CommandText = shareNamedSeats ? NodeLockedAssignments.OccupiedSeats : @"
                            SELECT COUNT(*) FROM floating_leases WHERE product_id = $product AND license_key = $key;";
                        if ((long)command.ExecuteScalar() >= seatLimit)
                        {
                            return null;
                        }
                    }

                    command.CommandText = @"
                        INSERT INTO floating_leases
                            (product_id, license_key, machine_code, activated_at, last_renewed_at, expires_at, friendly_name, remote_endpoint)
                        VALUES ($product, $key, $machine, $activated, $now, $expires, $name, $endpoint)
                        ON CONFLICT (product_id, license_key, machine_code) DO UPDATE SET
                            last_renewed_at = excluded.last_renewed_at, expires_at = excluded.expires_at,
                            friendly_name = excluded.friendly_name, remote_endpoint = excluded.remote_endpoint;";
                    command.Parameters.AddWithValue("$activated", activatedAt);
                    command.Parameters.AddWithValue("$expires", expiresAt);
                    command.Parameters.AddWithValue("$name", (object)friendlyName ?? DBNull.Value);
                    command.Parameters.AddWithValue("$endpoint", (object)remoteEndpoint ?? DBNull.Value);
                    command.ExecuteNonQuery();

                    var response = sign(Activation(machineCode, friendlyName, remoteEndpoint, activatedAt, expiresAt));
                    transaction.Commit();
                    return response;
                }
            }
        }

        internal List<ActivationData> GetActive(int productId, string licenseKey)
        {
            using (var connection = new SqliteConnection(connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
                    SELECT machine_code, friendly_name, remote_endpoint, activated_at, expires_at
                    FROM floating_leases WHERE product_id = $product AND license_key = $key AND expires_at > $now;";
                command.Parameters.AddWithValue("$product", productId);
                command.Parameters.AddWithValue("$key", licenseKey);
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                var machines = new List<ActivationData>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        machines.Add(Activation(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4)));
                    }
                }
                return machines;
            }
        }

        internal bool Release(int productId, string licenseKey, string machineCode)
        {
            using (var connection = new SqliteConnection(connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
                    DELETE FROM floating_leases
                    WHERE product_id = $product AND license_key = $key AND machine_code = $machine;";
                command.Parameters.AddWithValue("$product", productId);
                command.Parameters.AddWithValue("$key", (object)licenseKey ?? DBNull.Value);
                command.Parameters.AddWithValue("$machine", (object)machineCode ?? DBNull.Value);
                return command.ExecuteNonQuery() != 0;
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

        private static ActivationData Activation(string machineCode, string friendlyName, string endpoint, long activatedAt, long expiresAt)
        {
            return new ActivationData
            {
                Mid = machineCode,
                FriendlyName = friendlyName,
                IP = endpoint,
                Time = DateTimeOffset.FromUnixTimeSeconds(activatedAt).UtcDateTime,
                FloatingExpires = DateTimeOffset.FromUnixTimeSeconds(expiresAt).UtcDateTime
            };
        }
    }
}
