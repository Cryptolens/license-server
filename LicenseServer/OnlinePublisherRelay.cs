using System;
using System.Collections.Specialized;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed partial class OnlinePublisherTrust
    {
        internal string Relay(HttpWebRequest request, byte[] body, NameValueCollection form, LAKeyGeneral expected,
            out bool fromCache)
        {
            fromCache = false;
            var method = Helpers.GetAPIMethod(request.RequestUri.AbsolutePath);
            var machine = method == APIMethod.Activate ? form["MachineCode"] : null;
            var client = cacheProxyResponses ? ProxyCacheKey.Create(request, body, form, method) : null;
            const string error = "The hosted ML-DSA license could not be retrieved or verified.";

            try
            {
                var response = Download(request, body);
                var now = DateTimeOffset.UtcNow;
                var license = ReadVerifiedClaims(response, expected, now);
                if (!cacheProxyResponses)
                    return response;

                // A signed block or expiry applies to the whole license. A rejected request
                // only supersedes the response saved for that particular client.
                if ((license["Block"]?.Type == JTokenType.Boolean && (bool)license["Block"]) ||
                    (license["Expires"]?.Type == JTokenType.Integer && (long)license["Expires"] <= now.ToUnixTimeSeconds()))
                {
                    InvalidateProxyResponses(expected);
                }
                else if (client != null)
                {
                    if (CanReuse(license, machine, now, out var signedAt, out var expires))
                    {
                        if (method == APIMethod.GetKey)
                            RetireRemovedDevices(expected, license, signedAt);
                        SaveSnapshot(expected, client.Fingerprint, response, signedAt, expires, client.Id);
                    }
                    else
                        InvalidateProxyResponses(expected, client.Id);
                }

                return response;
            }
            catch (WebException ex) when (IsTransportUnavailable(ex))
            {
                ex.Response?.Dispose();
                if (client == null) return Helpers.ErrorResponse(error);

                var cached = ReadProxyResponse(expected, client, machine);
                fromCache = cached != null;
                return cached ?? Helpers.ErrorResponse(error);
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                (ex as WebException)?.Response?.Dispose();
                if (client != null)
                    InvalidateProxyResponses(expected, client.Id);

                return Helpers.ErrorResponse(error);
            }
        }

        private string ReadProxyResponse(LAKeyGeneral key, ProxyCacheKey client, string machine)
        {
            var response = ReadBoundEnvelope(key, client.Fingerprint, DateTimeOffset.UtcNow, client.Id);
            if (response == null) return null;

            try
            {
                // Recheck the original signature and lifetime every time, including after a restart.
                var now = DateTimeOffset.UtcNow;
                var license = ReadVerifiedClaims(response, key, now);
                return CanReuse(license, machine, now, out _, out _) ? response : null;
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                return null;
            }
        }

        private sealed class ProxyCacheKey
        {
            internal string Id { get; private set; }
            internal string Fingerprint { get; private set; }
            internal const string GetKeyPrefix = "proxy:get:";

            internal static string ActivationPrefix(string machine)
            {
                using (var hash = SHA256.Create())
                    return "proxy:activate:" + Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(machine))) + ":";
            }

            internal static ProxyCacheKey Create(HttpWebRequest request, byte[] body, NameValueCollection form, APIMethod method)
            {
                if (request.Method != "POST" || (method != APIMethod.GetKey && method != APIMethod.Activate))
                    return null;

                var token = form["token"] ?? HttpUtility.ParseQueryString(request.RequestUri.Query)["token"];
                if (string.IsNullOrWhiteSpace(token))
                    return null;

                var prefix = GetKeyPrefix;
                if (method == APIMethod.Activate)
                {
                    var machine = form["MachineCode"];
                    var interval = form["FloatingTimeInterval"];
                    if (!NodeLockedAssignments.ValidId(machine) ||
                        (!string.IsNullOrEmpty(interval) && (!int.TryParse(interval, out var seconds) || seconds > 0)))
                        return null;

                    prefix = ActivationPrefix(machine);
                }

                // Keep one current response per token, operation and device. An update replaces
                // the previous response, but only the exact original request can read it.
                using (var hash = SHA256.Create())
                {
                    var tokenHash = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(token)));
                    var bodyHash = Convert.ToBase64String(hash.ComputeHash(body));
                    var identity = request.RequestUri.AbsoluteUri + "\n" + request.ContentType + "\n" + bodyHash;
                    return new ProxyCacheKey
                    {
                        Id = prefix + TokenCacheId(tokenHash),
                        Fingerprint = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(identity)))
                    };
                }
            }
        }

        private bool CanReuse(JObject license, string machine, DateTimeOffset now, out DateTime signedAt, out DateTime expires)
        {
            signedAt = expires = default;
            if (license["Block"]?.Type != JTokenType.Boolean || (bool)license["Block"] ||
                license["SignDate"]?.Type != JTokenType.Integer || license["Expires"]?.Type != JTokenType.Integer)
                return false;

            signedAt = DateTimeOffset.FromUnixTimeSeconds((long)license["SignDate"]).UtcDateTime;
            expires = DateTimeOffset.FromUnixTimeSeconds((long)license["Expires"]).UtcDateTime;
            var age = now.UtcDateTime - signedAt;
            if (expires <= now.UtcDateTime || age < -AllowedFutureSignatureSkew || age.TotalDays >= cacheDays)
                return false;

            if (machine == null) return true;

            // Restricted access tokens can omit the limit. Only an explicit signed zero
            // acknowledges that no machine assignment is required.
            if (license["MaxNoOfMachines"]?.Type == JTokenType.Integer && (long)license["MaxNoOfMachines"] == 0)
                return true;

            return license["ActivatedMachines"] is JArray devices &&
                devices.OfType<JObject>().Any(device => IsAssignment(device) && (string)device["Mid"] == machine);
        }

        private static bool IsAssignment(JObject device) =>
            device["Mid"]?.Type == JTokenType.String && ((long?)device["FloatingExpires"] ?? 0) == 0;

        private void RetireRemovedDevices(LAKeyGeneral key, JObject license, DateTime signedAt)
        {
            // Only GetKey supplies a full list or omits it. Activate can show just one device.
            if (license["MaxNoOfMachines"]?.Type != JTokenType.Integer || (long)license["MaxNoOfMachines"] <= 0 ||
                !(license["ActivatedMachines"] is JArray devices))
                return;

            var active = devices.OfType<JObject>().Where(IsAssignment)
                .Select(device => ProxyCacheKey.ActivationPrefix((string)device["Mid"]));

            using (var connection = OpenCache())
            using (var command = connection.CreateCommand())
            {
                // All activation prefixes have the same length and cover every token for that device.
                command.CommandText = @"DELETE FROM online_mldsa_licenses_by_token
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND token_id GLOB 'proxy:activate:*' AND signed_at <= $signed
                    AND substr(token_id,1,$length) NOT IN (SELECT value FROM json_each($active));";
                command.Parameters.AddWithValue("$publisher", publisherKeyId);
                command.Parameters.AddWithValue("$product", key.ProductId);
                command.Parameters.AddWithValue("$key", key.Key);
                command.Parameters.AddWithValue("$signed", Helpers.ToUnixTimestamp(signedAt));
                command.Parameters.AddWithValue("$length", ProxyCacheKey.ActivationPrefix(string.Empty).Length);
                command.Parameters.AddWithValue("$active", JsonConvert.SerializeObject(active));
                command.ExecuteNonQuery();
            }
        }

        internal void InvalidateDeactivatedDevice(LAKeyGeneral key, string machine, bool floating)
        {
            if (!cacheProxyResponses) return;

            // A GetKey response may include the old assignment. Other clients can still
            // reuse their own earlier activations, and a floating release leaves them intact.
            var activation = !floating && NodeLockedAssignments.ValidId(machine)
                ? ProxyCacheKey.ActivationPrefix(machine) + "*" : null;
            InvalidateProxyResponses(key, ProxyCacheKey.GetKeyPrefix + "*", activation);
        }

        internal void InvalidateProxyResponses(LAKeyGeneral key, string pattern = "proxy:*", string activation = null)
        {
            if (!cacheProxyResponses || key.ProductId <= 0 || string.IsNullOrEmpty(key.Key))
                return;

            using (var connection = OpenCache())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"DELETE FROM online_mldsa_licenses_by_token
                    WHERE publisher_key_id=$publisher AND product_id=$product AND license_key=$key
                    AND (token_id GLOB $pattern OR token_id GLOB $activation);";
                command.Parameters.AddWithValue("$publisher", publisherKeyId);
                command.Parameters.AddWithValue("$product", key.ProductId);
                command.Parameters.AddWithValue("$key", key.Key);
                command.Parameters.AddWithValue("$pattern", pattern);
                command.Parameters.AddWithValue("$activation", (object)activation ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
        }
    }
}
