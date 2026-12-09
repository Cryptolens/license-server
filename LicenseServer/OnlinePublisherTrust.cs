#pragma warning disable SYSLIB5006
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Net;
#if NET10_0_OR_GREATER
using System.Net.Http;
#endif
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed class OnlinePublisherTrust
    {
        // The hosted API and the local License Server use independent clocks.
        internal static readonly TimeSpan AllowedFutureSignatureSkew = TimeSpan.FromSeconds(5);

        private readonly string publisherPem;
        private readonly string publisherKeyId;
        private readonly int cacheDays;
        private readonly DateTimeOffset configurationExpiry;
        private string cacheConnectionString;
        // Online refresh entries are separate from manually imported files and the legacy RSA disk cache.
        private readonly Dictionary<LAKeyGeneral, (string AccessTokenFingerprint, LAResult License)> refreshed =
            new Dictionary<LAKeyGeneral, (string, LAResult)>();

        internal OnlinePublisherTrust(string publisherPem, int cacheDays, DateTimeOffset configurationExpiry)
        {
            this.publisherPem = publisherPem;
            this.cacheDays = cacheDays;
            this.configurationExpiry = configurationExpiry;
#if NET10_0_OR_GREATER
            using (var publisher = OfflinePackage.ImportPublicKey(publisherPem))
                publisherKeyId = Convert.ToHexString(SHA256.HashData(publisher.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
#else
            throw new InvalidOperationException("Online ML-DSA refresh requires the .NET 10 License Server build.");
#endif
        }

        internal string ReadVerifiedClaims(string response, LAKeyGeneral expected, DateTimeOffset now)
        {
            if (configurationExpiry <= now || string.IsNullOrEmpty(response) || response.Length > LocalLicenseFiles.MaxFileBytes)
                throw new InvalidDataException("The signing configuration expired or the hosted response is too large.");

            var envelope = OfflinePackage.Parse(response);
            if (envelope["result"]?.Type != JTokenType.Integer || (int)envelope["result"] != 0)
                throw new InvalidDataException("The hosted server rejected the license request.");

            var payload = Convert.FromBase64String((string)envelope["signedPayload"] ?? "");
            var signature = Convert.FromBase64String((string)envelope["signature"] ?? "");
#if NET10_0_OR_GREATER
            using (var publisher = OfflinePackage.ImportPublicKey(publisherPem))
            {
                if (!publisher.VerifyData(payload, signature))
                    throw new InvalidDataException("The hosted license signature could not be verified.");
            }
#else
            throw new InvalidOperationException("Online ML-DSA refresh requires the .NET 10 License Server build.");
#endif
            var signed = OfflinePackage.Parse(new UTF8Encoding(false, true).GetString(payload));
            var claims = signed["license"] as JObject;
            if ((string)signed["format"] != LocalSigningPolicy.Format || (string)signed["algorithm"] != "ML-DSA-44" ||
                (string)signed["keyId"] != publisherKeyId || claims?["ProductId"]?.Type != JTokenType.Integer ||
                (int)claims["ProductId"] != expected.ProductId || claims["Key"]?.Type != JTokenType.String ||
                !string.Equals((string)claims["Key"], expected.Key, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The hosted license does not match the requested product and key.");
            }

            return claims.ToString(Formatting.None);
        }

        internal string Relay(HttpWebRequest request, byte[] body, LAKeyGeneral expected)
        {
            try
            {
                var response = Download(request, body);
                ReadVerifiedClaims(response, expected, DateTimeOffset.UtcNow);
                return response;
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                (ex as WebException)?.Response?.Dispose();
                return Helpers.ErrorResponse("The hosted ML-DSA license could not be retrieved or verified.");
            }
        }

        internal string Refresh(HttpWebRequest request, NameValueCollection form, LAKeyGeneral expected, out LAResult entry)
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
                return Refresh(expected, fingerprint, () => DownloadGetKey(request, token, expected), DateTimeOffset.UtcNow, out entry);
            }
        }

        internal string Refresh(LAKeyGeneral expected, string accessTokenFingerprint, Func<string> fetch,
            DateTimeOffset now, out LAResult entry)
        {
            try
            {
                if (configurationExpiry <= now) throw new InvalidDataException("The signing configuration expired.");
                var response = fetch();
                var current = VerifySnapshot(response, expected, now);
                if (cacheConnectionString == null)
                {
                    if (refreshed.TryGetValue(expected, out var previous) && current.SignDate < previous.License.SignDate)
                        throw new InvalidDataException("The hosted license was superseded.");
                    refreshed[expected] = (accessTokenFingerprint, current);
                }
                else
                {
                    SaveSnapshot(expected, accessTokenFingerprint, response, current);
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
                if (configurationExpiry > now && refreshed.TryGetValue(expected, out var cached) &&
                    cached.AccessTokenFingerprint == accessTokenFingerprint && cached.License.LicenseKey.Expires > now.UtcDateTime &&
                    (now.UtcDateTime - cached.License.SignDate).TotalDays < cacheDays)
                {
                    entry = cached.License;
                    return null;
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                (ex as WebException)?.Response?.Dispose();
                // A rejection or invalid signature supersedes a cached success.
            }

            refreshed.Remove(expected);
            if (cacheConnectionString != null)
            {
                using (var connection = OpenCache())
                using (var command = CacheCommand(connection, expected))
                {
                    command.CommandText = @"DELETE FROM online_mldsa_licenses
                        WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key";
                    command.ExecuteNonQuery();
                }
            }

            entry = null;
            return "The hosted ML-DSA license could not be refreshed and verified.";
        }

        private LAResult VerifySnapshot(string response, LAKeyGeneral expected, DateTimeOffset now)
        {
            var claims = ReadVerifiedClaims(response, expected, now);
            var license = Helpers.ReadOfflineLicenseClaims(claims, cacheDays, AllowedFutureSignatureSkew, now);
            if (!license.HasSignedDeviceList || license.LicenseKey.Block || license.LicenseKey.Expires <= now.UtcDateTime)
                throw new InvalidDataException("The hosted license is blocked, expired or missing its device list.");

            license.OnlinePublisherPayload = claims;
            license.OfflinePublisherPayload = null;
            return license;
        }

        internal void EnablePersistence(string databasePath)
        {
            cacheConnectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
            using (var connection = OpenCache())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"CREATE TABLE IF NOT EXISTS online_mldsa_licenses (
                    publisher_key_id TEXT NOT NULL, product_id INTEGER NOT NULL, license_key TEXT NOT NULL,
                    envelope TEXT NOT NULL, token_binding BLOB NOT NULL, signed_at INTEGER NOT NULL,
                    expires_at INTEGER NOT NULL, PRIMARY KEY(publisher_key_id,product_id,license_key));
                    DELETE FROM online_mldsa_licenses WHERE expires_at <= $now;";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                command.ExecuteNonQuery();
            }
        }

        private SqliteConnection OpenCache()
        {
            var connection = new SqliteConnection(cacheConnectionString);
            connection.Open();
            return connection;
        }

        private SqliteCommand CacheCommand(SqliteConnection connection, LAKeyGeneral key)
        {
            var command = connection.CreateCommand();
            command.Parameters.AddWithValue("$publisher", publisherKeyId);
            command.Parameters.AddWithValue("$product", key.ProductId);
            command.Parameters.AddWithValue("$key", key.Key);
            return command;
        }

        private void SaveSnapshot(LAKeyGeneral key, string fingerprint, string envelope, LAResult license)
        {
            using (var connection = OpenCache())
            using (var command = CacheCommand(connection, key))
            {
                command.CommandText = @"INSERT INTO online_mldsa_licenses
                    (publisher_key_id,product_id,license_key,envelope,token_binding,signed_at,expires_at)
                    VALUES ($publisher,$product,$key,$envelope,$binding,$signed,$expires)
                    ON CONFLICT(publisher_key_id,product_id,license_key) DO UPDATE SET
                    envelope=excluded.envelope, token_binding=excluded.token_binding,
                    signed_at=excluded.signed_at, expires_at=excluded.expires_at
                    WHERE online_mldsa_licenses.signed_at <= excluded.signed_at;";
                command.Parameters.AddWithValue("$envelope", envelope);
                command.Parameters.AddWithValue("$binding", BindSnapshot(fingerprint, envelope));
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(license.SignDate));
                var expires = license.LicenseKey.Expires;
                if ((expires - license.SignDate).TotalDays > cacheDays)
                    expires = license.SignDate.AddDays(cacheDays);
                command.Parameters.AddWithValue("$expires", Helpers.ToUnixTimestamp(expires));
                if (command.ExecuteNonQuery() != 1)
                    throw new InvalidDataException("The hosted license was superseded.");
            }
        }

        private LAResult ReadSnapshot(LAKeyGeneral key, string fingerprint, DateTimeOffset now)
        {
#if NET10_0_OR_GREATER
            using (var connection = OpenCache())
            using (var command = CacheCommand(connection, key))
            {
                command.CommandText = @"SELECT envelope,token_binding FROM online_mldsa_licenses
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND typeof(envelope) = 'text' AND length(envelope) <= $limit
                    AND typeof(token_binding) = 'blob' AND length(token_binding) = 32;";
                command.Parameters.AddWithValue("$limit", LocalLicenseFiles.MaxFileBytes);
                using (var reader = command.ExecuteReader())
                {
                    if (!reader.Read()) return null;

                    var envelope = reader.GetString(0);
                    if (!CryptographicOperations.FixedTimeEquals((byte[])reader.GetValue(1), BindSnapshot(fingerprint, envelope)))
                        return null;

                    try { return VerifySnapshot(envelope, key, now); }
                    catch (Exception ex) when (IsReadFailure(ex)) { return null; }
                }
            }
#else
            return null;
#endif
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
            if (error.Response != null)
                return false;

#if NET10_0_OR_GREATER
            // HttpWebRequest on .NET can wrap refused connections and DNS errors in UnknownError.
            if (error.Status == WebExceptionStatus.UnknownError && error.InnerException is HttpRequestException requestError)
                return requestError.HttpRequestError == HttpRequestError.ConnectionError ||
                    requestError.HttpRequestError == HttpRequestError.NameResolutionError;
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
