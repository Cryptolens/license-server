#pragma warning disable SYSLIB5006
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed class OnlinePublisherTrust
    {
        // The hosted API and the local License Server use independent clocks.
        private static readonly TimeSpan AllowedFutureSignatureSkew = TimeSpan.FromSeconds(5);

        private readonly string publisherPem;
        private readonly string publisherKeyId;
        private readonly int cacheDays;
        private readonly DateTimeOffset configurationExpiry;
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
                var claims = ReadVerifiedClaims(response, expected, now);
                var current = Helpers.ReadOfflineLicenseClaims(claims, cacheDays, AllowedFutureSignatureSkew);
                if (!current.HasSignedDeviceList || current.LicenseKey.Block || current.LicenseKey.Expires <= now.UtcDateTime ||
                    (refreshed.TryGetValue(expected, out var previous) && current.SignDate < previous.License.SignDate))
                {
                    throw new InvalidDataException("The hosted license is blocked, expired, superseded or missing its device list.");
                }

                current.OnlinePublisherPayload = claims;
                current.OfflinePublisherPayload = null;
                refreshed[expected] = (accessTokenFingerprint, current);
                entry = current;
                return null;
            }
            catch (WebException ex) when (IsTransportUnavailable(ex))
            {
                ex.Response?.Dispose();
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
            entry = null;
            return "The hosted ML-DSA license could not be refreshed and verified.";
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

        private static bool IsTransportUnavailable(WebException error) => error.Status == WebExceptionStatus.Timeout ||
            error.Status == WebExceptionStatus.ConnectFailure || error.Status == WebExceptionStatus.NameResolutionFailure ||
            error.Status == WebExceptionStatus.ConnectionClosed || error.Status == WebExceptionStatus.ReceiveFailure;

        private static bool IsReadFailure(Exception error) => error is IOException || error is InvalidDataException || error is WebException ||
            error is JsonException || error is CryptographicException || error is FormatException ||
            error is ArgumentException || error is InvalidOperationException || error is OverflowException;
    }
}
