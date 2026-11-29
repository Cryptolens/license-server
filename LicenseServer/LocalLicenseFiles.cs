using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LicenseServer
{
    internal sealed class LocalLicenseFiles
    {
        internal const int MaxFileBytes = 8 * 1024 * 1024;
        private readonly string connectionString;
        private readonly Dictionary<LAKey, LAResult> cache;
        private readonly Dictionary<LAKeyGeneral, string> folders;
        private readonly HashSet<LAKeyGeneral> managed = new HashSet<LAKeyGeneral>();
        private readonly Dictionary<LAKeyGeneral, string> stored = new Dictionary<LAKeyGeneral, string>();
        private readonly Dictionary<LAKeyGeneral, string> unavailable = new Dictionary<LAKeyGeneral, string>();
        private readonly NodeLockedAssignments named;
        private readonly string publisherKey;
        private readonly int cacheDays;
        private readonly DateTimeOffset? configurationExpiry;

        internal bool CanImport => !string.IsNullOrWhiteSpace(publisherKey) && cacheDays > 0 && configurationExpiry > DateTimeOffset.UtcNow;
        internal IReadOnlyDictionary<LAKeyGeneral, string> Unavailable => unavailable;
        internal bool Manages(LAKeyGeneral key) => managed.Contains(key);
        internal bool IsUploaded(LAKeyGeneral key) => stored.ContainsKey(key) && !folders.ContainsKey(key);
        internal bool CanUseUpload(LAResult file) => CanImport && (DateTime.UtcNow - file.SignDate).TotalDays < cacheDays;
        internal string StoredName(LAKeyGeneral key) => stored[key];
        internal static LAKeyGeneral Identity(LAKey key) => new LAKeyGeneral { ProductId = key.ProductId, Key = key.Key };

        internal LocalLicenseFiles(string databasePath, Dictionary<LAKey, LAResult> cache, NodeLockedAssignments named,
            string publisherKey, int cacheDays, DateTimeOffset? configurationExpiry)
        {
            this.cache = cache;
            this.named = named;
            this.publisherKey = publisherKey;
            this.cacheDays = cacheDays;
            this.configurationExpiry = configurationExpiry;
            connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
            folders = cache.Where(pair => pair.Value.ActivationFileName != null).GroupBy(pair => Identity(pair.Key))
                .ToDictionary(group => group.Key, group => group.First().Value.ActivationFileName);

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                // A key-only row prevents an old response cache from resurrecting a removed file.
                command.CommandText = @"CREATE TABLE IF NOT EXISTS local_license_files (
                    product_id INTEGER NOT NULL, license_key TEXT NOT NULL, filename TEXT, content BLOB, signed_at INTEGER,
                    PRIMARY KEY(product_id,license_key))";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT OR IGNORE INTO local_license_files(product_id,license_key) VALUES($product,$key)";
                foreach (var key in folders.Keys)
                {
                    BindKey(command, key);
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT product_id,license_key,filename,content FROM local_license_files";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var key = new LAKeyGeneral { ProductId = reader.GetInt32(0), Key = reader.GetString(1) };
                        managed.Add(key);
                        if (reader.IsDBNull(3)) continue;
                        var filename = reader.GetString(2);
                        stored.Add(key, filename);
                        if (folders.TryGetValue(key, out var folder))
                        {
                            unavailable[key] = $"The folder file {folder} is in use. You can remove the stored upload separately.";
                            continue;
                        }

                        var error = Read((byte[])reader[3], filename, out var format, out var entry);
                        if (error == null && !Identity(format).Equals(key)) error = "The signed license does not match its stored identity.";
                        if (error == null && named != null)
                        {
                            // Named assignments were committed with the upload. Revalidate the policy on each startup.
                            error = named.RegisterFile(connection, transaction, key, entry);
                        }
                        if (error != null) unavailable[key] = error;
                        else SetActive(format, entry);
                    }
                }
                transaction.Commit();
            }
        }

        private SqliteConnection Open()
        {
            var connection = new SqliteConnection(connectionString);
            connection.Open();
            return connection;
        }

        private static void BindKey(SqliteCommand command, LAKeyGeneral key)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$product", key.ProductId);
            command.Parameters.AddWithValue("$key", key.Key);
        }

        private string Read(byte[] bytes, string filename, out LAKey format, out LAResult entry)
        {
            format = default(LAKey);
            entry = null;
            if (!CanImport) return "A current signed configuration with a publisher public key and positive cache length is required.";
            if (bytes.Length == 0 || bytes.Length > MaxFileBytes) return "Choose a nonempty .skm file of up to 8 MiB.";
            string contents;
            using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true))
                contents = reader.ReadToEnd();
            if (!Helpers.TryReadLicenseFile(contents, filename, publisherKey, cacheDays, out format, out entry, out var error))
                return error;
            if (entry.SignDate > DateTime.UtcNow || (format.SignMethod == 0 && entry.LicenseKey.RawResponse != null))
                return "The license does not have a usable publisher signature.";
            return null;
        }

        internal string Import(string filename, byte[] bytes)
        {
            if (string.IsNullOrWhiteSpace(filename) || filename.Length > 255 || filename.Any(char.IsControl)
                || filename.IndexOfAny(new[] { '/', '\\' }) >= 0 || !filename.EndsWith(".skm", StringComparison.OrdinalIgnoreCase))
                return "Choose a signed .skm license file.";
            try { System.Xml.XmlConvert.VerifyXmlChars(filename); }
            catch (System.Xml.XmlException) { return "The filename contains an unsupported character."; }

            var error = Read(bytes, filename, out var format, out var entry);
            if (error != null) return error;
            var key = Identity(format);
            if (folders.TryGetValue(key, out var folder)) return $"This license is managed by the folder file {folder}. Replace it there.";

            using (var connection = Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                BindKey(command, key);
                command.Parameters.AddWithValue("$name", filename);
                command.Parameters.AddWithValue("$content", bytes);
                command.Parameters.AddWithValue("$signed", entry.SignDate.Ticks);
                command.CommandText = @"INSERT INTO local_license_files(product_id,license_key,filename,content,signed_at)
                    VALUES($product,$key,$name,$content,$signed) ON CONFLICT(product_id,license_key)
                    DO UPDATE SET filename=excluded.filename,content=excluded.content,signed_at=excluded.signed_at
                    WHERE signed_at IS NULL OR signed_at < excluded.signed_at OR content = excluded.content";
                if (command.ExecuteNonQuery() == 0) return "Replace this license with a more recently signed file.";
                if (named != null)
                {
                    error = named.RegisterFile(connection, transaction, key, entry);
                    if (error != null) return error;
                }
                transaction.Commit();
            }

            managed.Add(key);
            stored[key] = filename;
            unavailable.Remove(key);
            SetActive(format, entry);
            return null;
        }

        private void SetActive(LAKey format, LAResult entry)
        {
            var key = Identity(format);
            ClearFormats(key);
            cache[format] = entry;
            named?.SetFile(key, entry);
        }

        private void ClearFormats(LAKeyGeneral key)
        {
            cache.Remove(new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 0 });
            cache.Remove(new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 });
        }

        internal string Remove(LAKeyGeneral key)
        {
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                BindKey(command, key);
                command.CommandText = @"UPDATE local_license_files SET filename=NULL,content=NULL,signed_at=NULL
                    WHERE product_id=$product AND license_key=$key AND content IS NOT NULL";
                if (command.ExecuteNonQuery() == 0) return "Only a license imported through this page can be removed here.";
            }

            unavailable.Remove(key);
            stored.Remove(key);
            if (!folders.ContainsKey(key))
            {
                ClearFormats(key);
                named?.SetFile(key, null);
            }
            return null;
        }
    }
}
