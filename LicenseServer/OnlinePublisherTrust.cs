#pragma warning disable SYSLIB5006
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
#if NET5_0_OR_GREATER
using System.Net.Http;
using System.Net.Sockets;
#endif
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed partial class OnlinePublisherTrust
    {
        // The hosted API and the local License Server use independent clocks.
        internal static readonly TimeSpan AllowedFutureSignatureSkew = TimeSpan.FromSeconds(5);

        private readonly string publisherPem;
        private readonly string rsaPublicKey;
        private readonly string publisherKeyId;
        private readonly int cacheDays;
        private readonly DateTimeOffset configurationExpiry;
        private string cacheConnectionString;
        private bool cacheProxyResponses;
        private string pairedProxyPublisherId;
        private DateTimeOffset nextCacheCleanup;
        // Online refresh entries are separate from manually imported files and the legacy RSA disk cache.
        private readonly Dictionary<(LAKeyGeneral License, string Token), LAResult> refreshed =
            new Dictionary<(LAKeyGeneral, string), LAResult>();

        internal OnlinePublisherTrust(string publisherPem, int cacheDays, DateTimeOffset configurationExpiry)
            : this(publisherPem, cacheDays, configurationExpiry, OfflinePackage.PublicKeyId(publisherPem))
        {
        }

        private OnlinePublisherTrust(string publisherPem, int cacheDays, DateTimeOffset configurationExpiry, string keyId,
            string rsaPublicKey = null)
        {
            this.publisherPem = publisherPem;
            this.rsaPublicKey = rsaPublicKey;
            this.cacheDays = cacheDays;
            this.configurationExpiry = configurationExpiry;
            publisherKeyId = keyId;
        }

        internal static OnlinePublisherTrust ForRsaProxy(string publicKey, int days, DateTimeOffset expiry)
        {
            // Share the snapshot store, but isolate each publisher and response format.
            using (var hash = SHA256.Create())
            {
                var id = "rsa:" + Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(publicKey)));
                return new OnlinePublisherTrust(null, days, expiry, id, publicKey);
            }
        }

        internal JObject ReadVerifiedClaims(string response, LAKeyGeneral expected, DateTimeOffset now,
            Action<LAKey, LAResult> observeRsa = null)
        {
            if (configurationExpiry <= now || string.IsNullOrEmpty(response) || response.Length > LocalLicenseFiles.MaxFileBytes)
                throw new InvalidDataException("The signing configuration expired or the hosted response is too large.");

            if (rsaPublicKey != null)
                return ReadRsaClaims(response, expected, observeRsa);

            var signed = OfflinePackage.ReadSignedLicense(OfflinePackage.Parse(response), publisherPem);
            var claims = (JObject)signed["license"];
            if (claims["ProductId"]?.Type != JTokenType.Integer ||
                (int)claims["ProductId"] != expected.ProductId || claims["Key"]?.Type != JTokenType.String ||
                !string.Equals((string)claims["Key"], expected.Key, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The hosted license does not match the requested product and key.");
            }

            return claims;
        }

        internal string Refresh(HttpWebRequest request, NameValueCollection form, LAKeyGeneral expected, out LAResult entry,
            bool recordUnusableLicense = false)
        {
            var token = form["token"] ?? HttpUtility.ParseQueryString(request.RequestUri.Query)["token"];
            if (string.IsNullOrWhiteSpace(token))
            {
                entry = null;
                return "A hosted access token with GetKey permission is required.";
            }

            using (var sha256 = SHA256.Create())
            {
                var fingerprint = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(token)));
                return Refresh(expected, fingerprint, () => DownloadGetKey(request, token, expected), DateTimeOffset.UtcNow, out entry, recordUnusableLicense);
            }
        }

        internal string Refresh(LAKeyGeneral expected, string accessTokenFingerprint, Func<string> fetch,
            DateTimeOffset now, out LAResult entry, bool recordUnusableLicense = false)
        {
            var cacheKey = (expected, accessTokenFingerprint);
            try
            {
                if (configurationExpiry <= now) throw new InvalidDataException("The signing configuration expired.");
                var response = fetch();
                var current = VerifySnapshot(response, expected, now, recordUnusableLicense);
                if (current.LicenseKey.Block || current.LicenseKey.Expires <= now.UtcDateTime)
                {
                    refreshed.Remove(cacheKey);
                    if (cacheConnectionString != null)
                        DeleteSnapshot(expected, accessTokenFingerprint);

                    // Let the assignment store record the verified denial for the whole license.
                    // This snapshot is never a successful per-token fallback.
                    entry = current;
                    return null;
                }

                if (cacheConnectionString == null)
                {
                    if (refreshed.TryGetValue(cacheKey, out var previous) && current.SignDate < previous.SignDate)
                        throw new InvalidDataException("The hosted license was superseded.");
                    refreshed[cacheKey] = current;
                }
                else
                {
                    SaveSnapshot(expected, accessTokenFingerprint, response, current.SignDate, current.LicenseKey.Expires);
                }

                entry = current;
                return null;
            }
            catch (WebException ex) when (IsTransportUnavailable(ex))
            {
                ex.Response?.Dispose();
                if (cacheConnectionString != null)
                {
                    entry = ReadSnapshot(expected, accessTokenFingerprint, now);
                    return entry == null ? "The hosted ML-DSA license could not be refreshed and verified." : null;
                }
                if (configurationExpiry > now && refreshed.TryGetValue(cacheKey, out var cached) &&
                    cached.LicenseKey.Expires > now.UtcDateTime &&
                    (now.UtcDateTime - cached.SignDate).TotalDays < cacheDays)
                {
                    entry = cached;
                    return null;
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                (ex as WebException)?.Response?.Dispose();
                // A rejection or invalid signature supersedes a cached success.
            }

            refreshed.Remove(cacheKey);
            if (cacheConnectionString != null)
                DeleteSnapshot(expected, accessTokenFingerprint);

            entry = null;
            return "The hosted ML-DSA license could not be refreshed and verified.";
        }

        private LAResult VerifySnapshot(string response, LAKeyGeneral expected, DateTimeOffset now,
            bool recordUnusableLicense = false)
        {
            var claims = ReadVerifiedClaims(response, expected, now).ToString(Formatting.None);
            var license = Helpers.ReadOfflineLicenseClaims(claims, cacheDays, AllowedFutureSignatureSkew, now);
            if (!license.HasSignedDeviceList ||
                (!recordUnusableLicense && (license.LicenseKey.Block || license.LicenseKey.Expires <= now.UtcDateTime)))
                throw new InvalidDataException("The hosted license is blocked, expired or missing its device list.");

            var authorization = OfflinePackage.Parse(claims);
            authorization.Remove("SignDate");
            var canonical = SortObjectProperties(authorization).ToString(Formatting.None);
            using (var sha256 = SHA256.Create())
                license.OnlineClaimsHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(canonical)));

            license.OnlinePublisherPayload = claims;
            license.OfflinePublisherPayload = null;
            return license;
        }

        private static JToken SortObjectProperties(JToken token)
        {
            if (token is JObject obj)
                return new JObject(obj.Properties().OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => new JProperty(property.Name, SortObjectProperties(property.Value))));
            if (token is JArray array)
                return new JArray(array.Select(SortObjectProperties));

            return token;
        }

        internal void EnablePersistence(string databasePath, bool cacheProxyResponses = false,
            OnlinePublisherTrust pairedProxy = null)
        {
            this.cacheProxyResponses = cacheProxyResponses && cacheDays > 0;
            pairedProxyPublisherId = this.cacheProxyResponses ? pairedProxy?.publisherKeyId : null;
            cacheConnectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
            using (var connection = OpenCache())
            using (var transaction = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"CREATE TABLE IF NOT EXISTS online_mldsa_licenses_by_token (
                    publisher_key_id TEXT NOT NULL, product_id INTEGER NOT NULL, license_key TEXT NOT NULL,
                    token_id TEXT NOT NULL, envelope TEXT NOT NULL, token_binding BLOB NOT NULL,
                    signed_at INTEGER NOT NULL, expires_at INTEGER NOT NULL,
                    PRIMARY KEY(publisher_key_id,product_id,license_key,token_id));";
                command.ExecuteNonQuery();

                command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='online_mldsa_licenses';";
                if (command.ExecuteScalar() != null)
                {
                    // Older snapshots can still be matched by their existing token binding.
                    command.CommandText = @"INSERT OR IGNORE INTO online_mldsa_licenses_by_token
                        (publisher_key_id,product_id,license_key,token_id,envelope,token_binding,signed_at,expires_at)
                        SELECT publisher_key_id,product_id,license_key,'',envelope,token_binding,signed_at,expires_at
                        FROM online_mldsa_licenses;
                        DROP TABLE online_mldsa_licenses;";
                    command.ExecuteNonQuery();
                }

                if (cacheProxyResponses && cacheDays == 0)
                {
                    // A later restart with caching enabled must not restore pre-disable responses.
                    command.CommandText = @"DELETE FROM online_mldsa_licenses_by_token
                        WHERE publisher_key_id=$publisher AND token_id GLOB 'proxy:*';";
                    command.Parameters.AddWithValue("$publisher", publisherKeyId);
                    command.ExecuteNonQuery();
                }

                PruneExpiredSnapshots(connection, transaction, DateTimeOffset.UtcNow);
                transaction.Commit();
            }
        }

        private void PruneExpiredSnapshots(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now)
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM online_mldsa_licenses_by_token WHERE expires_at <= $now;";
                command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
                command.ExecuteNonQuery();
            }

            nextCacheCleanup = now.AddHours(1);
        }

        private SqliteConnection OpenCache()
        {
            var connection = new SqliteConnection(cacheConnectionString);
            connection.Open();
            return connection;
        }

        private static string TokenCacheId(string fingerprint) =>
            Convert.ToBase64String(BindSnapshot(fingerprint, "devolens:online-mldsa:cache-token"));

        private SqliteCommand CacheCommand(SqliteConnection connection, LAKeyGeneral key, string id)
        {
            var command = connection.CreateCommand();
            command.Parameters.AddWithValue("$publisher", publisherKeyId);
            command.Parameters.AddWithValue("$product", key.ProductId);
            command.Parameters.AddWithValue("$key", key.Key);
            command.Parameters.AddWithValue("$token", id);
            return command;
        }

        private void SaveSnapshot(LAKeyGeneral key, string fingerprint, string envelope, DateTime signedAt, DateTime expires,
            string proxyId = null)
        {
            using (var connection = OpenCache())
            using (var command = CacheCommand(connection, key, proxyId ?? TokenCacheId(fingerprint)))
            {
                var now = DateTimeOffset.UtcNow;
                if (now >= nextCacheCleanup)
                    PruneExpiredSnapshots(connection, null, now);

                command.CommandText = @"INSERT INTO online_mldsa_licenses_by_token
                    (publisher_key_id,product_id,license_key,token_id,envelope,token_binding,signed_at,expires_at)
                    VALUES ($publisher,$product,$key,$token,$envelope,$binding,$signed,$expires)
                    ON CONFLICT(publisher_key_id,product_id,license_key,token_id) DO UPDATE SET
                    envelope=excluded.envelope, token_binding=excluded.token_binding,
                    signed_at=excluded.signed_at, expires_at=excluded.expires_at
                    WHERE online_mldsa_licenses_by_token.signed_at <= excluded.signed_at;";
                command.Parameters.AddWithValue("$envelope", envelope);
                command.Parameters.AddWithValue("$binding", BindSnapshot(fingerprint, envelope));
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(signedAt));
                if ((expires - signedAt).TotalDays > cacheDays)
                    expires = signedAt.AddDays(cacheDays);
                command.Parameters.AddWithValue("$expires", Helpers.ToUnixTimestamp(expires));
                if (command.ExecuteNonQuery() != 1)
                    throw new InvalidDataException("The hosted license was superseded.");
            }
        }

        private void DeleteSnapshot(LAKeyGeneral key, string fingerprint)
        {
            using (var connection = OpenCache())
            using (var transaction = connection.BeginTransaction())
            using (var command = CacheCommand(connection, key, TokenCacheId(fingerprint)))
            {
                command.Transaction = transaction;
                command.CommandText = @"SELECT envelope FROM online_mldsa_licenses_by_token
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND token_id='' AND typeof(envelope)='text' AND length(envelope)<=$limit;";
                command.Parameters.AddWithValue("$limit", LocalLicenseFiles.MaxFileBytes);
                var legacyEnvelope = command.ExecuteScalar() as string;
                command.Parameters.AddWithValue("$legacy", legacyEnvelope == null
                    ? (object)DBNull.Value : BindSnapshot(fingerprint, legacyEnvelope));
                command.CommandText = @"DELETE FROM online_mldsa_licenses_by_token
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND (token_id=$token OR (token_id='' AND token_binding=$legacy));";
                command.ExecuteNonQuery();
                transaction.Commit();
            }
        }

        private LAResult ReadSnapshot(LAKeyGeneral key, string fingerprint, DateTimeOffset now)
        {
            var envelope = ReadBoundEnvelope(key, fingerprint, now);
            if (envelope == null) return null;

            try { return VerifySnapshot(envelope, key, now); }
            catch (Exception ex) when (IsReadFailure(ex)) { return null; }
        }

        private string ReadBoundEnvelope(LAKeyGeneral key, string fingerprint, DateTimeOffset now, string proxyId = null)
        {
            using (var connection = OpenCache())
            using (var command = CacheCommand(connection, key, proxyId ?? TokenCacheId(fingerprint)))
            {
                command.CommandText = @"SELECT envelope,token_binding FROM online_mldsa_licenses_by_token
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND (token_id=$token OR ($legacy AND token_id='')) AND expires_at > $now
                    AND typeof(envelope) = 'text' AND length(envelope) <= $limit
                    AND typeof(token_binding) = 'blob' AND length(token_binding) = 32 ORDER BY token_id DESC;";
                command.Parameters.AddWithValue("$limit", LocalLicenseFiles.MaxFileBytes);
                command.Parameters.AddWithValue("$legacy", proxyId == null);
                command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
                using (var reader = command.ExecuteReader())
                {
                    if (!reader.Read()) return null;

                    var envelope = reader.GetString(0);
                    var stored = (byte[])reader.GetValue(1);
                    var expected = BindSnapshot(fingerprint, envelope);
#if NETFRAMEWORK
                    // Both values are 32 bytes. .NET Framework lacks CryptographicOperations.
                    int difference = 0;
                    for (int i = 0; i < expected.Length; i++)
                        difference |= stored[i] ^ expected[i];
                    if (difference != 0) return null;
#else
                    if (!CryptographicOperations.FixedTimeEquals(stored, expected))
                        return null;
#endif

                    return envelope;
                }
            }
        }

        private static byte[] BindSnapshot(string fingerprint, string envelope)
        {
            // Persist neither the access token nor its reusable fingerprint. Bind the exact signed envelope to the token.
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(fingerprint)))
                return hmac.ComputeHash(Encoding.UTF8.GetBytes(envelope));
        }


        private static string DownloadGetKey(HttpWebRequest original, string token, LAKeyGeneral license)
        {
            var target = new UriBuilder(original.RequestUri) { Path = "/api/key/GetKey", Query = "" }.Uri;
            var request = Helpers.CreateUpstreamRequest(original.RequestUri, target);
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            var body = HttpUtility.ParseQueryString(string.Empty);
            body["token"] = token;
            body["ProductId"] = license.ProductId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            body["Key"] = license.Key;
            body["LicenseFormat"] = LocalSigningPolicy.Format;
            return Download(request, Encoding.UTF8.GetBytes(body.ToString()));
        }

        private static string Download(HttpWebRequest request, byte[] body)
        {
            // Follow only the expected HTTPS request; do not resend credentials to a redirect target.
            request.AllowAutoRedirect = false;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 10000;
            request.ContentLength = body.Length;
            using (var outbound = request.GetRequestStream()) outbound.Write(body, 0, body.Length);
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Unexpected hosted status.");
                using (var stream = response.GetResponseStream())
                using (var buffer = new MemoryStream())
                {
                    var chunk = new byte[8192];
                    int count;
                    while ((count = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + count > LocalLicenseFiles.MaxFileBytes)
                            throw new InvalidDataException("Hosted response exceeds the maximum license file size.");
                        buffer.Write(chunk, 0, count);
                    }
                    return new UTF8Encoding(false, true).GetString(buffer.ToArray());
                }
            }
        }

        private static bool IsTransportUnavailable(WebException error)
        {
            if (error.Response is HttpWebResponse response)
            {
                return response.StatusCode == HttpStatusCode.BadGateway ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    response.StatusCode == HttpStatusCode.GatewayTimeout;
            }

            if (error.Response != null)
                return false;

#if NET5_0_OR_GREATER
            // HttpWebRequest wraps some connection failures in UnknownError. On .NET 5
            // and 6 only the underlying socket tells us why the connection failed.
            if (error.Status == WebExceptionStatus.UnknownError && error.InnerException is HttpRequestException requestError)
            {
#if NET10_0_OR_GREATER
                if (requestError.HttpRequestError != HttpRequestError.Unknown)
                    return requestError.HttpRequestError == HttpRequestError.ConnectionError ||
                        requestError.HttpRequestError == HttpRequestError.NameResolutionError;
#endif
                if (requestError.InnerException is SocketException socket)
                {
                    return socket.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset or
                        SocketError.ConnectionAborted or SocketError.TimedOut or SocketError.NetworkDown or
                        SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.HostUnreachable or
                        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData;
                }
            }
#endif
            return error.Status == WebExceptionStatus.Timeout || error.Status == WebExceptionStatus.ConnectFailure ||
                error.Status == WebExceptionStatus.NameResolutionFailure || error.Status == WebExceptionStatus.ConnectionClosed ||
                error.Status == WebExceptionStatus.ReceiveFailure;
        }

        private static bool IsReadFailure(Exception error) => error is IOException || error is InvalidDataException || error is WebException ||
            error is JsonException || error is CryptographicException || error is FormatException ||
            error is ArgumentException || error is InvalidOperationException || error is OverflowException;
    }
}
