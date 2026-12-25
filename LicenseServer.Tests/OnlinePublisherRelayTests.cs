#pragma warning disable SYSLIB5006
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        private string ProxyRequest(OnlinePublisherTrust proxy, string operation, string format,
            string response = null, bool cached = false, WebException failure = null)
        {
            var origin = new Uri("http://127.0.0.1/");
            var request = Helpers.CreateUpstreamRequest(origin, new Uri(origin, "/api/key/" + operation));
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            var fields = $"ProductId={key.ProductId}&Key={key.Key}&token=fixture&{format}";
            if (operation == "Activate") fields += "&MachineCode=a";

            var result = proxy.Relay(request, Encoding.UTF8.GetBytes(fields), HttpUtility.ParseQueryString(fields),
                key, out var fromCache, () => response ?? throw (failure ?? new WebException("Offline", WebExceptionStatus.ConnectFailure)));
            Assert.Equal(cached, fromCache);
            return result;
        }

        [Theory]
        [InlineData(SocketError.ConnectionRefused)]
        [InlineData(SocketError.HostNotFound)]
        [InlineData(SocketError.NetworkUnreachable)]
        public void RsaProxyRecognizesWrappedDotNet6ConnectionFailures(SocketError error)
        {
            var proxy = OnlinePublisherTrust.ForRsaProxy(policy.RSAPublicKey, 2, policy.ValidUntil);
            proxy.EnablePersistence(DatabasePath, cacheProxyResponses: true);
            const string format = "Sign=true&SignMethod=1";
            var active = FileWith(2, Now - 10, "a").Response;
            ProxyRequest(proxy, "Activate", format, active);

            var socket = new SocketException((int)error);
            var failure = new WebException("Offline", new HttpRequestException("Connection failed", socket),
                WebExceptionStatus.UnknownError, null);
            Assert.Equal(active, ProxyRequest(proxy, "Activate", format, cached: true, failure: failure));

            var other = new WebException("Other", new HttpRequestException("Invalid response"),
                WebExceptionStatus.UnknownError, null);
            Assert.Throws<WebException>(() => ProxyRequest(proxy, "Activate", format, failure: other));
            AssertError(ProxyRequest(proxy, "Activate", format));
        }

        [Fact]
        public void ProxyKeepsBothV213RsaWireFormatsAcrossRestart()
        {
            var legacy = new SKM.V3.LicenseKey
            {
                ProductId = key.ProductId, Key = key.Key, SignDate = DateTime.UtcNow.AddMinutes(-1),
                Expires = DateTime.UtcNow.AddDays(1), Signature = ""
            };
            // Sign the legacy .NET SDK's comma-separated property representation.
            var values = typeof(SKM.V3.LicenseKey).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(property => property.Name != "RawResponse" && property.Name != "Reseller")
                .Select(property => property.GetValue(legacy))
                .Select(value => value is DateTime date ? date.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : value?.ToString());
            var bytes = SKM.V3.Internal.HelperMethods.GetBytes(string.Join(",", values));
            legacy.Signature = Convert.ToBase64String(publisher.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var linq = JsonConvert.SerializeObject(new { Result = 0, LicenseKey = legacy });
            var modern = FileWith(2, Now - 10, "a").Response;
            const string first = "Sign=true&SignMethod=0";
            const string second = "Sign=true&SignMethod=1";

            var proxy = Open();
            Assert.Equal(linq, ProxyRequest(proxy, "GetKey", first, linq));
            Assert.Equal(modern, ProxyRequest(proxy, "GetKey", second, modern));
            proxy = Open();
            Assert.Equal(linq, ProxyRequest(proxy, "GetKey", first, cached: true));
            Assert.Equal(modern, ProxyRequest(proxy, "GetKey", second, cached: true));

            OnlinePublisherTrust Open()
            {
                var store = OnlinePublisherTrust.ForRsaProxy(policy.RSAPublicKey, 2, policy.ValidUntil);
                store.EnablePersistence(DatabasePath, cacheProxyResponses: true);
                return store;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ProxyAppliesPublisherChangesAcrossConfiguredFormats(bool updateViaRsa)
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

            using var mlKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var issuer = LocalSigningPolicy.FromMlDsaKey(false, mlKey.ExportPkcs8PrivateKeyPem());
            var rsa = OnlinePublisherTrust.ForRsaProxy(policy.RSAPublicKey, 2, policy.ValidUntil);
            var ml = new OnlinePublisherTrust(mlKey.ExportSubjectPublicKeyInfoPem(), 2, policy.ValidUntil);
            rsa.EnablePersistence(DatabasePath, cacheProxyResponses: true, pairedProxy: ml);
            ml.EnablePersistence(DatabasePath, cacheProxyResponses: true, pairedProxy: rsa);
            var reader = updateViaRsa ? ml : rsa;
            var writer = updateViaRsa ? rsa : ml;
            const string rsaFormat = "Sign=true&SignMethod=1";
            const string mlFormat = "LicenseFormat=MLDsaV1";
            var readFormat = updateViaRsa ? mlFormat : rsaFormat;
            var updateFormat = updateViaRsa ? rsaFormat : mlFormat;
            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = Now - 10,
                ["Expires"] = Now + 3600, ["Block"] = false, ["MaxNoOfMachines"] = 2,
                ["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "a" })
            };
            var active = Sign(reader);
            Assert.Equal(active, ProxyRequest(reader, "Activate", readFormat, active));
            AssertError(ProxyRequest(writer, "Activate", updateFormat));

            claims["SignDate"] = Now - 5;
            claims["ActivatedMachines"] = new JArray(JValue.CreateNull());
            var restricted = Sign(writer);
            Assert.Equal(restricted, ProxyRequest(writer, "GetKey", updateFormat, restricted));
            Assert.Equal(restricted, ProxyRequest(writer, "GetKey", updateFormat, cached: true));
            Assert.Equal(active, ProxyRequest(reader, "Activate", readFormat, cached: true));

            claims["ActivatedMachines"] = new JArray();
            ProxyRequest(writer, "GetKey", updateFormat, Sign(writer));
            AssertError(ProxyRequest(reader, "Activate", readFormat));

            foreach (var blocked in new[] { true, false })
            {
                ProxyRequest(reader, "GetKey", readFormat, active);
                Assert.Equal(active, ProxyRequest(reader, "GetKey", readFormat, cached: true));
                claims["Block"] = blocked;
                if (!blocked) claims["Expires"] = Now - 1;
                ProxyRequest(writer, "GetKey", updateFormat, Sign(writer));
                AssertError(ProxyRequest(reader, "GetKey", readFormat));
            }

            string Sign(OnlinePublisherTrust proxy) =>
                proxy == rsa ? SignRsaClaims(claims) : issuer.Sign(claims.ToString(Formatting.None));
        }

        private string SignRsaClaims(JObject claims)
        {
            var data = Encoding.UTF8.GetBytes(claims.ToString(Formatting.None));
            return JsonConvert.SerializeObject(new
            {
                Result = 0, LicenseKey = Convert.ToBase64String(data),
                Signature = Convert.ToBase64String(publisher.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            });
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ProxyCachesPerOperationAndRetiresAffectedResponses(bool mlDsaOnly, bool rsa)
        {
            if (!rsa && !MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

            using var publisherKey = rsa ? null : MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var issuer = rsa ? null : LocalSigningPolicy.FromMlDsaKey(false, publisherKey.ExportPkcs8PrivateKeyPem());
            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = Now - 10,
                ["Expires"] = Now + 3600, ["Block"] = false, ["MaxNoOfMachines"] = 2,
                ["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "a" }, new JObject { ["Mid"] = "b" })
            };
            string Sign() => rsa ? SignRsaClaims(claims) : issuer.Sign(claims.ToString(Formatting.None));

            var signed = Sign();

            using var upstream = StartListener(out var origin);
            using var local = StartListener(out var url);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = url };
            const HttpStatusCode outage = HttpStatusCode.ServiceUnavailable;
            const string released = "{\"result\":0}";
            const string denied = "{\"result\":1}";

            var oldRefresh = Program.attemptToRefresh;
            var oldFloating = Program.localFloatingServer;
            var oldCache = Program.licenseCache;
            var names = new[] { rsa ? nameof(Program.RsaProxy) : nameof(Program.OnlineTrust), nameof(Program.MlDsaOnlyOnline),
                nameof(Program.NamedAssignments), nameof(Program.LocalFiles), nameof(Program.Activity) };
            var properties = Array.ConvertAll(names, name => typeof(Program).GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic));
            var previousValues = Array.ConvertAll(properties, property => property.GetValue(null));

            try
            {
                Program.attemptToRefresh = true;
                Program.localFloatingServer = false;
                Program.licenseCache = new Dictionary<LAKey, LAResult>();
                properties[1].SetValue(null, mlDsaOnly);
                properties[2].SetValue(null, null);
                properties[3].SetValue(null, null);
                properties[4].SetValue(null, null);
                RestartProxy();

                Assert.Equal(signed, await Call("Activate", "a", signed));
                if (rsa)
                {
                    var displayed = Assert.Single(Program.licenseCache).Value;
                    Assert.True(displayed.PublisherVerified);
                    Assert.Equal(key.Key, displayed.LicenseKey.Key);
                }
                AssertError(await Call("GetKey", null, "", outage));
                Assert.Equal(signed, await Call("Activate", "b", signed));
                Assert.Equal(signed, await Call("GetKey", null, signed));
                Assert.Equal(denied, await Call("Deactivate", "a", denied));
                Assert.Equal(signed, await Call("Activate", "a", "", outage, cached: true));

                Assert.Equal(released, await Call("Deactivate", "a", released, floating: true));
                Assert.Equal(signed, await Call("Activate", "a", "", outage, cached: true));
                Assert.Equal(released, await Call("Deactivate", "a", released));
                RestartProxy();
                AssertError(await Call("Activate", "a", "", outage));
                AssertError(await Call("GetKey", null, "", outage));
                Assert.Equal(signed, await Call("Activate", "b", "", outage, cached: true));

                // A restricted GetKey may omit the device list. A full list from a later
                // check can confirm that a device was removed outside this proxy.
                Assert.Equal(signed, await Call("Activate", "a", signed));
                claims["SignDate"] = Now - 5;
                claims.Remove("ActivatedMachines");
                var restricted = Sign();
                Assert.Equal(restricted, await Call("GetKey", null, restricted));
                Assert.Equal(signed, await Call("Activate", "a", "", outage, cached: true));

                claims["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "b" });
                var removed = Sign();
                Assert.Equal(removed, await Call("GetKey", null, removed));
                RestartProxy();
                AssertError(await Call("Activate", "a", "", outage));
                Assert.Equal(signed, await Call("Activate", "b", "", outage, cached: true));
                Assert.Equal(removed, await Call("GetKey", null, "", outage, cached: true));

                claims["MaxNoOfMachines"] = 0;
                claims["ActivatedMachines"] = new JArray();
                var unlimited = Sign();
                Assert.Equal(unlimited, await Call("Activate", "a", unlimited));
                RestartProxy();
                Assert.Equal(unlimited, await Call("Activate", "a", "", outage, cached: true));
                AssertError(await Call("Activate", "c", "", outage));
                claims["ActivatedMachines"] = null;
                var noList = Sign();
                Assert.Equal(noList, await Call("Activate", "a", noList));
                Assert.Equal(noList, await Call("Activate", "a", "", outage, cached: true));
                AssertError(await Call("Activate", "a", denied));
                AssertError(await Call("Activate", "a", "", outage));

                Assert.Equal(unlimited, await Call("Activate", "a", unlimited));
                RestartProxy(days: 0);
                AssertError(await Call("Activate", "a", "", outage));
                RestartProxy();
                AssertError(await Call("Activate", "a", "", outage));
            }
            finally
            {
                Program.attemptToRefresh = oldRefresh;
                Program.localFloatingServer = oldFloating;
                Program.licenseCache = oldCache;
                for (int i = 0; i < properties.Length; i++)
                    properties[i].SetValue(null, previousValues[i]);
            }

            void RestartProxy(int days = 2)
            {
                var store = rsa
                    ? OnlinePublisherTrust.ForRsaProxy(policy.RSAPublicKey, days, policy.ValidUntil)
                    : new OnlinePublisherTrust(publisherKey.ExportSubjectPublicKeyInfoPem(), days, policy.ValidUntil);
                store.EnablePersistence(DatabasePath, cacheProxyResponses: true);
                properties[0].SetValue(null, store);
            }

            async Task<string> Call(string method, string machine, string response,
                HttpStatusCode status = HttpStatusCode.OK, bool cached = false, bool floating = false)
            {
                var fields = $"ProductId={key.ProductId}&Key={key.Key}";
                if (machine != null) fields += "&MachineCode=" + machine;
                if (method != "Deactivate") fields += rsa ? "&Sign=true&SignMethod=1" : "&LicenseFormat=MLDsaV1";
                if (floating) fields += "&Floating=true";
                var json = method == "Deactivate" && !mlDsaOnly;
                if (json)
                    fields = JsonConvert.SerializeObject(new { key.ProductId, key.Key, MachineCode = machine, Floating = floating });
                using var content = new StringContent(fields, Encoding.UTF8, json ? "application/json" : "application/x-www-form-urlencoded");
                var reply = Respond();
                var pending = client.PostAsync("/api/key/" + method + "/?token=fixture", content);
                var context = await local.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                ActivityEvent activity = null;
                try { Program.ServeApiRequest(context, origin, ref activity); }
                finally { context.Response.Close(); }
                await reply;
                using var result = await pending;
                result.EnsureSuccessStatusCode();
                Assert.Equal(cached ? "local" : "forwarded", activity.Source);
                return await result.Content.ReadAsStringAsync();

                async Task Respond()
                {
                    var hosted = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    using var output = hosted.Response;
                    output.StatusCode = (int)status;
                    var bytes = Encoding.UTF8.GetBytes(response);
                    output.ContentLength64 = bytes.Length;
                    await output.OutputStream.WriteAsync(bytes);
                }
            }
        }

        private static void AssertError(string response) =>
            Assert.Equal(1, (int)JObject.Parse(response).GetValue("result", StringComparison.OrdinalIgnoreCase));

        [Theory]
        [InlineData("GetKey")]
        [InlineData("Activate")]
        public async Task MlDsaProxyReusesOnlyTheOriginalVerifiedResponseDuringOutages(string method)
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

            using var publisherKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var publicKey = publisherKey.ExportSubjectPublicKeyInfoPem();
            var issuer = LocalSigningPolicy.FromMlDsaKey(false, publisherKey.ExportPkcs8PrivateKeyPem());
            using var upstream = StartListener(out var origin);
            var proxy = OpenProxy();
            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = Now - 10,
                ["Expires"] = Now + 3600, ["Block"] = false,
                ["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "machine-a" })
            };
            var valid = Sign();
            const HttpStatusCode outage = HttpStatusCode.ServiceUnavailable;

            Assert.Equal(valid, await Request(HttpStatusCode.OK, valid));
            proxy = OpenProxy();
            Assert.Equal(valid, await Request(outage, cached: true));
            Assert.Equal(valid, await Request(HttpStatusCode.BadGateway, cached: true));
            Assert.Equal(valid, await Request(HttpStatusCode.GatewayTimeout, cached: true));
            AssertError(await Request(outage, token: "other"));
            AssertError(await Request(outage, machine: "machine-b"));
            AssertError(await Request(outage, operation: method == "Activate" ? "GetKey" : "Activate"));
            AssertError(await Request(outage, additionalFields: "&Metadata=true"));
            AssertError(await Request(outage, query: "?token=other"));
            AssertError(await Request(HttpStatusCode.Forbidden, token: "other"));
            Assert.Equal(valid, await Request(outage, cached: true));

            // A client changing options replaces its old response. The replacement still
            // belongs only to the exact request that fetched it.
            Assert.Equal(valid, await Request(HttpStatusCode.OK, valid, additionalFields: "&Metadata=true"));
            AssertError(await Request(outage));
            Assert.Equal(valid, await Request(outage, cached: true, additionalFields: "&Metadata=true"));
            AssertError(await Request(HttpStatusCode.Forbidden));
            AssertError(await Request(outage, additionalFields: "&Metadata=true"));
            Assert.Equal(valid, await Request(HttpStatusCode.OK, valid));

            // Disabling caching must not leave a response to revive when caching is re-enabled.
            proxy = OpenProxy(days: 0);
            Assert.Equal(valid, await Request(HttpStatusCode.OK, valid));
            AssertError(await Request(outage));
            proxy = OpenProxy();
            AssertError(await Request(outage));
            Assert.Equal(valid, await Request(HttpStatusCode.OK, valid));
            proxy = OpenProxy(expired: true);
            AssertError(await Request(outage));

            proxy = OpenProxy();
            claims["SignDate"] = Now - 5;
            claims["F1"] = true;
            var updated = Sign();
            Assert.Equal(updated, await Request(HttpStatusCode.OK, updated));
            Assert.Equal(updated, await Request(outage, cached: true));

            foreach (var rejection in new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized,
                HttpStatusCode.InternalServerError, HttpStatusCode.OK })
            {
                Assert.Equal(updated, await Request(HttpStatusCode.OK, updated));
                AssertError(await Request(rejection, "{\"result\":1}"));
                AssertError(await Request(outage));
            }

            Assert.Equal(updated, await Request(HttpStatusCode.OK, updated));
            var tampered = JObject.Parse(updated);
            tampered["signature"] = JObject.Parse(valid)["signature"];
            AssertError(await Request(HttpStatusCode.OK, tampered.ToString(Formatting.None)));
            AssertError(await Request(outage));

            Assert.Equal(updated, await Request(HttpStatusCode.OK, updated));
            claims["Block"] = true;
            var blocked = Sign();
            Assert.Equal(blocked, await Request(HttpStatusCode.OK, blocked, token: "other"));
            AssertError(await Request(outage));
            claims["Block"] = false;

            claims["Expires"] = Now - 1;
            await Request(HttpStatusCode.OK, Sign());
            AssertError(await Request(outage));
            claims["Expires"] = Now + 3600;
            claims["SignDate"] = Now - 86400;
            await Request(HttpStatusCode.OK, Sign());
            AssertError(await Request(outage));
            claims["SignDate"] = Now + 120;
            await Request(HttpStatusCode.OK, Sign());
            AssertError(await Request(outage));

            if (method == "Activate")
            {
                // Devolens does not add a device record when the signed machine limit is zero.
                claims["SignDate"] = Now - 5;
                claims["ActivatedMachines"] = new JArray();
                claims["MaxNoOfMachines"] = 0;
                var unlimited = Sign();
                Assert.Equal(unlimited, await Request(HttpStatusCode.OK, unlimited));
                Assert.Equal(unlimited, await Request(outage, cached: true));
                AssertError(await Request(outage, machine: "machine-b"));
                claims.Remove("MaxNoOfMachines");
                await Request(HttpStatusCode.OK, Sign());
                AssertError(await Request(outage));

                await Request(HttpStatusCode.OK, updated, machine: "machine-b");
                AssertError(await Request(outage, machine: "machine-b"));
                await Request(HttpStatusCode.OK, updated, additionalFields: "&FloatingTimeInterval=120");
                AssertError(await Request(outage, additionalFields: "&FloatingTimeInterval=120"));
            }

            await Request(HttpStatusCode.OK, updated);
            proxy.InvalidateProxyResponses(key);
            AssertError(await Request(outage));
            await Request(HttpStatusCode.OK, updated);
            using (var connection = new SqliteConnection("Data Source=" + DatabasePath))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE online_mldsa_licenses_by_token SET envelope=$value";
                command.Parameters.AddWithValue("$value", valid);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            AssertError(await Request(outage));

            // Exercise a failed connection as well as HTTP responses from a reachable upstream.
            Assert.Equal(updated, await Request(HttpStatusCode.OK, updated));
            upstream.Stop();
            Assert.Equal(updated, await Request(outage, cached: true));

            string Sign() => issuer.Sign(claims.ToString(Formatting.None));

            OnlinePublisherTrust OpenProxy(int days = 1, bool expired = false)
            {
                var store = new OnlinePublisherTrust(publicKey, days, DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1));
                store.EnablePersistence(DatabasePath, cacheProxyResponses: true);
                return store;
            }

            async Task<string> Request(HttpStatusCode status, string response = "", bool cached = false,
                string token = "test-token", string machine = "machine-a", string operation = null,
                string additionalFields = "", string query = "")
            {
                var path = "/api/key/" + (operation ?? method) + query;
                var request = Helpers.CreateUpstreamRequest(origin, new Uri(origin, path));
                request.Method = "POST";
                request.ContentType = "application/x-www-form-urlencoded";
                request.Proxy = null;
                var form = $"ProductId={key.ProductId}&Key={key.Key}&token={token}&MachineCode={machine}&LicenseFormat=MLDsaV1" + additionalFields;
                var reply = upstream.IsListening ? Respond() : Task.CompletedTask;
                var result = proxy.Relay(request, Encoding.UTF8.GetBytes(form), HttpUtility.ParseQueryString(form), key, out var fromCache);
                await reply;
                Assert.Equal(cached, fromCache);
                return result;

                async Task Respond()
                {
                    var context = await upstream.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    using var output = context.Response;
                    output.StatusCode = (int)status;
                    var bytes = Encoding.UTF8.GetBytes(response);
                    output.ContentLength64 = bytes.Length;
                    await output.OutputStream.WriteAsync(bytes);
                }
            }
        }
    }
}
