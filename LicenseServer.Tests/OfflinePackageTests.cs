using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        [Fact]
        public void LocalIssuanceRequiresSignedAuthorizationForStandardActivationFiles()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var issuer = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisherKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var otherPublisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var config = new LicenseServerConfiguration
            {
                Port = 8080, CacheLength = 30, OfflineMode = true, LocalFloatingServer = true,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(1), MlDsaPublisherId = "test-publisher",
                MlDsaPublisherKey = publisherKey.ExportSubjectPublicKeyInfoPem(),
                MlDsaServerPublicKey = issuer.ExportSubjectPublicKeyInfoPem()
            };
            var trust = OfflinePackage.ReadConfiguration(
                OfflinePackage.Sign(JsonConvert.SerializeObject(config), OfflinePackage.ConfigFormat, issuer.ExportPkcs8PrivateKeyPem()),
                issuer.ExportSubjectPublicKeyInfoPem());
            var now = DateTimeOffset.UtcNow;
            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = now.AddSeconds(-1).ToUnixTimeSeconds(),
                ["Expires"] = now.AddDays(7).ToUnixTimeSeconds(), ["Block"] = false, ["MaxNoOfMachines"] = 2,
                ["ActivatedMachines"] = new JArray()
            };
            var publisherKeyId = Convert.ToHexString(SHA256.HashData(publisherKey.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
            var signed = new JObject
            {
                ["format"] = LocalSigningPolicy.Format, ["algorithm"] = "ML-DSA-44", ["keyId"] = publisherKeyId,
                ["license"] = claims
            };

            var ordinaryFile = Sign(signed, publisherKey);
            Assert.False(Import(ordinaryFile, out _));
            var outsideAuthorization = JObject.Parse(ordinaryFile);
            outsideAuthorization["offlineLicenseServer"] = true;
            Assert.False(Import(outsideAuthorization.ToString(), out _));
            signed["offlineLicenseServer"] = "true";
            Assert.False(Import(Sign(signed, publisherKey), out _));
            signed["offlineLicenseServer"] = false;
            Assert.False(Import(Sign(signed, publisherKey), out _));
            signed["offlineLicenseServer"] = true;
            Assert.False(Import(Sign(signed, otherPublisher), out _));
            var forgedAuthorization = JObject.Parse(ordinaryFile);
            forgedAuthorization["signedPayload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(signed.ToString(Formatting.None)));
            Assert.False(Import(forgedAuthorization.ToString(), out _));

            Assert.True(Import(Sign(signed, publisherKey), out var authorized));
            Assert.Equal(2, authorized.SignedMachineLimit);
            Assert.True(authorized.PublisherVerified);
            Assert.True(authorized.HasSignedDeviceList);
            var legacy = OfflinePackage.Sign(claims.ToString(Formatting.None), OfflinePackage.LicenseFormat, publisherKey.ExportPkcs8PrivateKeyPem());
            Assert.True(Import(legacy, out var previous));
            Assert.Equal(authorized.OfflinePublisherPayload, previous.OfflinePublisherPayload);

            bool Import(string file, out LAResult entry) =>
                Helpers.TryReadLicenseFile(file, "license.skm", null, 30, out _, out entry, out _, trust);

            static string Sign(JObject content, MLDsa signer)
            {
                var payload = Encoding.UTF8.GetBytes(content.ToString(Formatting.None));
                return JsonConvert.SerializeObject(new
                {
                    result = 0,
                    signedPayload = Convert.ToBase64String(payload),
                    signature = Convert.ToBase64String(signer.SignData(payload))
                });
            }
#pragma warning restore SYSLIB5006
        }

        [Fact]
        public void DefaultBuildEmbedsDevolensConfigurationIssuer()
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LICENSE_SERVER_TEST_ISSUER_PRIVATE_KEY_FILE")))
                return;

            using var stream = typeof(OfflinePackage).Assembly.GetManifestResourceStream("LicenseServer.ConfigurationIssuer.pem");
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream);
            var pem = reader.ReadToEnd();
            var fields = PemEncoding.Find(pem);
            Assert.Equal("PUBLIC KEY", pem[fields.Label]);

            // Hash the DER so Git's line ending conversion cannot change the fingerprint.
            var der = Convert.FromBase64String(pem[fields.Base64Data]);
            Assert.Equal("A66B77E9475440A16FA0480CB357265CABA3A24BCB252D903DC3A7103994103D",
                Convert.ToHexString(SHA256.HashData(der)));
        }

        [Theory]
        [InlineData(OfflinePackage.ConfigFormat)]
        [InlineData(OfflinePackage.OnlineConfigFormat)]
        [InlineData(OfflinePackage.MlDsaOnlyOnlineConfigFormat)]
        public void PinnedIssuerVerifiesConfigurationWithoutAnEnvironmentOverride(string format)
        {
            var fixturePath = Environment.GetEnvironmentVariable("LICENSE_SERVER_TEST_ISSUER_PRIVATE_KEY_FILE");
            if (string.IsNullOrEmpty(fixturePath))
                return;

            Assert.True(MLDsa.IsSupported);
            var expectedIssuer = File.ReadAllText(fixturePath);
#pragma warning disable SYSLIB5006
            using var untrustedIssuer = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var serverKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var publisherPem = publisher.ExportSubjectPublicKeyInfoPem();
            var serverPublicPem = serverKey.ExportSubjectPublicKeyInfoPem();
            var untrustedPrivatePem = untrustedIssuer.ExportPkcs8PrivateKeyPem();
#pragma warning restore SYSLIB5006
            var offline = format == OfflinePackage.ConfigFormat;
            var config = new LicenseServerConfiguration
            {
                Port = 8080,
                CacheLength = 30,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(1),
                OfflineMode = offline,
                LocalFloatingServer = offline,
                MlDsaPublisherId = offline ? "test-publisher" : null,
                MlDsaPublisherKey = offline ? publisherPem : null,
                MlDsaServerPublicKey = offline ? serverPublicPem : null,
                OnlineMlDsaPublisherKey = offline ? null : publisherPem
            };
            var json = JsonConvert.SerializeObject(config);
            const string formerOverride = "LICENSE_SERVER_ML_DSA_CONFIG_ROOT";
            var previousOverride = Environment.GetEnvironmentVariable(formerOverride);
            try
            {
#pragma warning disable SYSLIB5006
                Environment.SetEnvironmentVariable(formerOverride, untrustedIssuer.ExportSubjectPublicKeyInfoPem());
#pragma warning restore SYSLIB5006
                var trusted = OfflinePackage.Sign(json, format, expectedIssuer);
                Assert.Equal(config.Port, Read(trusted).Port);
                Assert.Equal(config.Port, Read(Encode(trusted)).Port);

                var untrusted = OfflinePackage.Sign(json, format, untrustedPrivatePem);
                Assert.Throws<InvalidDataException>(() => Read(Encode(untrusted)));

                var tampered = JObject.Parse(trusted);
                tampered["payload"] = Encode(json.Replace("8080", "8081"));
                Assert.Throws<InvalidDataException>(() => Read(Encode(tampered.ToString(Formatting.None))));
            }
            finally
            {
                Environment.SetEnvironmentVariable(formerOverride, previousOverride);
            }

            static string Encode(string jsonText) => Convert.ToBase64String(Encoding.UTF8.GetBytes(jsonText));

            LicenseServerConfiguration Read(string configurationText) =>
                OfflinePackage.ReadPinnedConfiguration(OfflinePackage.UnwrapConfigurationEnvelope(configurationText), offline, !offline, out _,
                    requireMlDsaOnlyOnlineConfig: format == OfflinePackage.MlDsaOnlyOnlineConfigFormat);
        }

        [Fact]
        public void OnlineMlDsaConfigurationAuthenticatesThePublisherAndRefreshPolicy()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var issuer = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var issuerPrivateKey = issuer.ExportPkcs8PrivateKeyPem();
            var issuerPublicKey = issuer.ExportSubjectPublicKeyInfoPem();
            var config = new LicenseServerConfiguration
            {
                Port = 8080,
                CacheLength = 30,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(1),
                OnlineMlDsaPublisherKey = publisher.ExportSubjectPublicKeyInfoPem(),
                ServerKey = policy.ServerKey,
                RSAPublicKey = policy.RSAPublicKey
            };
#pragma warning restore SYSLIB5006

            var signed = Sign();
            var verified = OfflinePackage.ReadSignedConfiguration(signed, issuerPublicKey, false, true, out var offlineTrust);
            Assert.Null(offlineTrust);
            Assert.Equal(config.OnlineMlDsaPublisherKey, verified.OnlineMlDsaPublisherKey);
            Assert.Equal(config.CacheLength, verified.CacheLength);
            Assert.Equal(config.ValidUntil, verified.ValidUntil);
            Assert.True(LocalSigningPolicy.FromConfiguration(verified).RsaEnabled);

            config.CacheLength = 0;
            Assert.Equal(0, Read(Sign(), issuerPublicKey).CacheLength);
            config.LocalFloatingServer = true;
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));
            config.LocalFloatingServer = false;
            config.AllowLocalNodeLockedActivations = true;
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));
            config.AllowLocalNodeLockedActivations = false;
            config.CacheLength = -1;
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));
            config.CacheLength = 30;

            Assert.Throws<InvalidDataException>(() => Read(signed, config.OnlineMlDsaPublisherKey));
            Assert.Throws<InvalidDataException>(() =>
                OfflinePackage.ReadSignedConfiguration(signed, issuerPublicKey, true, false, out _));
            Assert.Throws<InvalidDataException>(() => Read(Sign(OfflinePackage.ConfigFormat), issuerPublicKey));

            var tampered = JObject.Parse(signed);
            config.CacheLength = 90;
            tampered["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(config)));
            Assert.Throws<InvalidDataException>(() => Read(tampered.ToString(), issuerPublicKey));

            config.OfflineMode = true;
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));
            config.OfflineMode = false;
            config.PathToConfigFile = "USE_ENVIRONMENT_VARIABLES";
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));
            config.PathToConfigFile = null;
            config.ValidUntil = DateTimeOffset.UtcNow.AddDays(-1);
            Assert.Throws<InvalidDataException>(() => Read(Sign(), issuerPublicKey));

            string Sign(string format = OfflinePackage.OnlineConfigFormat) =>
                OfflinePackage.Sign(JsonConvert.SerializeObject(config), format, issuerPrivateKey);

            static LicenseServerConfiguration Read(string envelope, string root) =>
                OfflinePackage.ReadSignedConfiguration(envelope, root, false, true, out _);
        }

        [Fact]
        public void MlDsaOnlyOnlineFormatDisablesRsaAndRejectsLegacyTrustInputs()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var issuer = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var response = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var config = new LicenseServerConfiguration
            {
                Port = 8080,
                CacheLength = 30,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(1),
                OnlineMlDsaPublisherKey = publisher.ExportSubjectPublicKeyInfoPem()
            };
            var privateKey = issuer.ExportPkcs8PrivateKeyPem();
            var publicKey = issuer.ExportSubjectPublicKeyInfoPem();
            var responseKey = response.ExportPkcs8PrivateKeyPem();
#pragma warning restore SYSLIB5006

            var relay = Read();
            var mixed = OfflinePackage.Sign(JsonConvert.SerializeObject(config), OfflinePackage.OnlineConfigFormat, privateKey);
            Assert.False(OfflinePackage.ReadSignedConfiguration(mixed, publicKey, false, true, out _).MlDsaOnlyOnline);
            Assert.Throws<InvalidDataException>(() =>
                OfflinePackage.ReadSignedConfiguration(mixed, publicKey, false, true, out _, requireMlDsaOnlyOnlineConfig: true));

            var rsaPayload = MessagePack.MessagePackSerializer.Serialize(policy);
            var rsaExport = Convert.ToBase64String(MessagePack.MessagePackSerializer.Serialize(new SerializedLSC
            {
                LSC = rsaPayload,
                Signature = this.publisher.SignData(rsaPayload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            }));
            Assert.Null(OfflinePackage.UnwrapConfigurationEnvelope(rsaExport));
            Assert.NotNull(Helpers.ReadConfiguration(rsaExport, policy.RSAPublicKey));
            Assert.Throws<InvalidDataException>(() =>
                OfflinePackage.ReadSignedConfiguration(rsaExport, publicKey, false, false, out _, requireMlDsaOnlyOnlineConfig: true));
            Assert.True(relay.MlDsaOnlyOnline);
            Assert.False(LocalSigningPolicy.FromConfiguration(relay).RsaEnabled);
            Assert.False(LocalSigningPolicy.FromConfiguration(relay).MlDsaEnabled);

            config.CacheLength = 0;
            Assert.Equal(0, Read().CacheLength);
            config.CacheLength = -1;
            Assert.Throws<InvalidDataException>(() => Read());
            config.CacheLength = 30;

            config.LocalFloatingServer = true;
            config.EnableMlDsaResponses = true;
            Assert.Throws<InvalidDataException>(() => Read());
            config.MlDsaServerPrivateKey = responseKey;
            var floatingSigning = LocalSigningPolicy.FromConfiguration(Read());
            Assert.True(floatingSigning.MlDsaEnabled);
            Assert.False(floatingSigning.RsaEnabled);

            config.RSAPublicKey = policy.RSAPublicKey;
            Assert.Throws<InvalidDataException>(() => Read());
            config.RSAPublicKey = null;
            config.ServerKey = policy.ServerKey;
            Assert.Throws<InvalidDataException>(() => Read());
            config.ServerKey = null;
            config.ActivationFiles = new List<string> { "legacy.skm" };
            Assert.Throws<InvalidDataException>(() => Read());
            config.ActivationFiles = null;
            config.LocalFloatingServer = false;
            config.AllowLocalNodeLockedActivations = true;
            Assert.Throws<InvalidDataException>(() => Read());
            config.MlDsaPublisherId = "devolens:42";
            var named = Read();
            Assert.True(named.AllowLocalNodeLockedActivations);
            Assert.True(LocalSigningPolicy.FromConfiguration(named).MlDsaEnabled);
            Assert.False(LocalSigningPolicy.FromConfiguration(named).RsaEnabled);

            string Sign() => OfflinePackage.Sign(JsonConvert.SerializeObject(config),
                OfflinePackage.MlDsaOnlyOnlineConfigFormat, privateKey);

            LicenseServerConfiguration Read() =>
                OfflinePackage.ReadSignedConfiguration(Sign(), publicKey, false, false, out _, requireMlDsaOnlyOnlineConfig: true);
        }

        [Fact]
        public void OnlineMlDsaRefreshPinsThePublisherAndNeverFallsBackAfterAnApiRejection()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var publisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var wrongPublisher = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var issuer = LocalSigningPolicy.FromMlDsaKey(false, publisher.ExportPkcs8PrivateKeyPem());
            var otherIssuer = LocalSigningPolicy.FromMlDsaKey(false, wrongPublisher.ExportPkcs8PrivateKeyPem());
            var now = DateTimeOffset.UtcNow;
            var trust = new OnlinePublisherTrust(publisher.ExportSubjectPublicKeyInfoPem(), 30, now.AddDays(1));
            var claims = new JObject
            {
                ["ProductId"] = 42, ["Key"] = "online-license", ["SignDate"] = now.AddSeconds(-1).ToUnixTimeSeconds(),
                ["Expires"] = now.AddDays(7).ToUnixTimeSeconds(), ["Block"] = false, ["MaxNoOfMachines"] = 4,
                ["ActivatedMachines"] = new JArray()
            };
            var expected = new LAKeyGeneral { ProductId = 42, Key = "online-license" };
            var valid = issuer.Sign(claims.ToString(Formatting.None));

            const string accessTokenFingerprint = "fixture-token-fingerprint";
            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, () => valid, now, out var verified));
            Assert.Equal(4, verified.SignedMachineLimit);
            Assert.Null(verified.OfflinePublisherPayload);
            Assert.NotNull(verified.OnlinePublisherPayload);
            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, NoConnection, now, out var cached));
            Assert.Same(verified, cached);
            Assert.NotNull(trust.Refresh(expected, "different-token", NoConnection, now, out _));
            Assert.Null(trust.Refresh(expected, "different-token", () => valid, now, out var secondVerified));
            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, NoConnection, now, out var firstCached));
            Assert.Same(verified, firstCached);
            Assert.Null(trust.Refresh(expected, "different-token", NoConnection, now, out var secondCached));
            Assert.Same(secondVerified, secondCached);

            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, () => valid, now, out _));
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint, () => otherIssuer.Sign(claims.ToString(Formatting.None)), now, out _));
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint, NoConnection, now, out _));

            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, () => valid, now, out _));
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint, () => "{\"result\":1}", now, out _));
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint, NoConnection, now, out _));

            claims["SignDate"] = DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds();
            var slightlyAheadClaims = claims.ToString(Formatting.None);
            Assert.Throws<InvalidDataException>(() => Helpers.ReadOfflineLicenseClaims(slightlyAheadClaims, 30));
            Assert.Null(trust.Refresh(expected, accessTokenFingerprint, () => issuer.Sign(slightlyAheadClaims), now, out _));

            claims["SignDate"] = now.AddSeconds(30).ToUnixTimeSeconds();
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint,
                () => issuer.Sign(claims.ToString(Formatting.None)), now, out _));

            claims["SignDate"] = now.AddDays(-31).ToUnixTimeSeconds();
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint,
                () => issuer.Sign(claims.ToString(Formatting.None)), now, out _));
            claims["SignDate"] = now.AddSeconds(-1).ToUnixTimeSeconds();

            Assert.Throws<InvalidDataException>(() => trust.ReadVerifiedClaims(valid,
                new LAKeyGeneral { ProductId = 43, Key = expected.Key }, now));
            claims.Remove("MaxNoOfMachines");
            Assert.NotNull(trust.Refresh(expected, accessTokenFingerprint, () => issuer.Sign(claims.ToString(Formatting.None)), now, out _));
#pragma warning restore SYSLIB5006

            static string NoConnection() => throw new WebException("Unavailable", WebExceptionStatus.ConnectFailure);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OnlineNamedActivationUsesVerifiedDiskCacheAfterRestartOverHttp(bool mlDsaOnly)
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var publisherKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var responseKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var publisherPem = publisherKey.ExportSubjectPublicKeyInfoPem();
            var issuer = LocalSigningPolicy.FromMlDsaKey(false, publisherKey.ExportPkcs8PrivateKeyPem());
            var configuration = new LicenseServerConfiguration
            {
                MlDsaOnlyOnline = mlDsaOnly,
                AllowLocalNodeLockedActivations = true,
                EnableMlDsaResponses = true,
                MlDsaPublisherId = "devolens:42",
                RSAPublicKey = mlDsaOnly ? null : policy.RSAPublicKey,
                ServerKey = mlDsaOnly ? null : policy.ServerKey,
                OnlineMlDsaPublisherKey = publisherPem,
                MlDsaServerPrivateKey = responseKey.ExportPkcs8PrivateKeyPem(),
                CacheLength = 1,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(1)
            };
            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = Now - 10,
                ["Expires"] = Now + 3600, ["Block"] = false, ["MaxNoOfMachines"] = 2, ["F1"] = true,
                ["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "assigned", ["Time"] = Now - 10 })
            };
            var database = Path.Combine(directory.FullName, "online-test.sqlite");
            using var local = StartListener(out var localUrl);
            using var upstream = StartListener(out var upstreamUrl);
            using var unavailablePort = new TcpListener(IPAddress.Loopback, 0);
            unavailablePort.Start();
            var unavailableUrl = new Uri($"http://127.0.0.1:{((IPEndPoint)unavailablePort.LocalEndpoint).Port}/");
            unavailablePort.Stop();
            var currentUpstream = upstreamUrl;
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };

            var previousRefresh = Program.attemptToRefresh;
            var previousFloating = Program.localFloatingServer;
            var previousCache = Program.licenseCache;
            const string adminPasswordVariable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previousAdminPassword = Environment.GetEnvironmentVariable(adminPasswordVariable);
            var adminPassword = Guid.NewGuid().ToString();
            var flags = new[] { nameof(Program.MlDsaOnlyOnline), nameof(Program.NamedAssignments),
                nameof(Program.OnlineTrust), nameof(Program.LocalSigning), nameof(Program.LocalFiles) };
            var properties = Array.ConvertAll(flags, name => typeof(Program).GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic));
            var previousValues = Array.ConvertAll(properties, property => property.GetValue(null));
            try
            {
                Program.attemptToRefresh = true;
                Program.localFloatingServer = false;
                Program.licenseCache = new Dictionary<LAKey, LAResult>();
                Environment.SetEnvironmentVariable(adminPasswordVariable, adminPassword);
                ConfigureServer();

                claims["SignDate"] = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeSeconds();
                var hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                AssertSigned(await Call("Activate", "assigned", "fixture-token"), "assigned");
                await hosted;

                var licensesPage = client.GetStringAsync(new Uri(localUrl, "/licenses"));
                var dashboardRequest = await local.GetContextAsync().WaitAsync(client.Timeout);
                try { ServerPages.Serve(dashboardRequest, "test configuration", configuration.ValidUntil); }
                finally { dashboardRequest.Response.Close(); }
                var page = await licensesPage;
                Assert.Contains(key.Key, page);
                Assert.Contains("Assign Seat", page);
                Assert.DoesNotContain("No licenses are loaded on this server.", page);

                if (!mlDsaOnly)
                {
                    AssertRsaSigned(await Call("Activate", "assigned", "fixture-token", format: false));
                    AssertRsaSigned(await Call("GetKey", "assigned", "fixture-token", format: false));
                }
                // Recreate the previous schema with the verified entry still bound to the first token.
                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = @"CREATE TABLE online_mldsa_licenses AS
                        SELECT publisher_key_id,product_id,license_key,envelope,token_binding,signed_at,expires_at
                        FROM online_mldsa_licenses_by_token;
                        DROP TABLE online_mldsa_licenses_by_token;
                        ALTER TABLE node_license_files DROP COLUMN online_claims_hash;";
                    command.ExecuteNonQuery();
                }

                ConfigureServer();
                var secondClaims = new JObject(claims.Properties().Reverse());
                secondClaims["SignDate"] = (long)claims["SignDate"] + 1;
                hosted = RespondUpstream(issuer.Sign(secondClaims.ToString(Formatting.None)));
                AssertSigned(await Call("GetKey", "assigned", "second-token"), "assigned");
                claims["SignDate"] = secondClaims["SignDate"];
                await hosted;
                using var assignment = new HttpRequestMessage(HttpMethod.Post, new Uri(localUrl, ServerPages.AssignmentPath))
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["productId"] = key.ProductId.ToString(),
                        ["key"] = key.Key,
                        ["action"] = "assign",
                        ["machineCode"] = "local-seat",
                        ["password"] = adminPassword
                    })
                };
                assignment.Headers.Accept.ParseAdd("text/plain");
                var assignmentResult = client.SendAsync(assignment);
                var assignmentRequest = await local.GetContextAsync().WaitAsync(client.Timeout);
                ServerPages.ManageAssignment(assignmentRequest, Program.NamedAssignments, null);
                using var assignmentResponse = await assignmentResult;
                Assert.Equal(HttpStatusCode.NoContent, assignmentResponse.StatusCode);

                foreach (var status in new[] { HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout })
                {
                    ConfigureServer();
                    hosted = RespondUpstream("{\"result\":1}", status);
                    AssertSigned(await Call("GetKey", "assigned", "fixture-token"), "local-seat");
                    await hosted;
                    hosted = RespondUpstream("{\"result\":1}", status);
                    AssertSigned(await Call("Activate", "local-seat", "fixture-token"), "local-seat");
                    await hosted;
                }

                currentUpstream = unavailableUrl;
                ConfigureServer(); // Fresh verifier and assignments store, same SQLite file.
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "other-token")));
                AssertSigned(await Call("GetKey", "assigned", "second-token"), "local-seat");
                AssertSigned(await Call("GetKey", "assigned", "fixture-token"), "local-seat");
                AssertSigned(await Call("Activate", "local-seat", "fixture-token"), "local-seat");
                Assert.Equal(1, Result(await Call("Activate", "unassigned", "fixture-token")));
                if (mlDsaOnly)
                    Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token", format: false)));
                else
                    AssertRsaSigned(await Call("GetKey", "assigned", "fixture-token", format: false));

                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE online_mldsa_licenses_by_token SET envelope = '{}'";
                    Assert.Equal(2, command.ExecuteNonQuery());
                }
                ConfigureServer();
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token")));

                currentUpstream = upstreamUrl;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                AssertSigned(await Call("GetKey", "assigned", "fixture-token"), "local-seat");
                await hosted;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                AssertSigned(await Call("GetKey", "assigned", "second-token"), "local-seat");
                await hosted;
                hosted = RespondUpstream("{\"result\":1}");
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token")));
                await hosted;
                ConfigureServer();
                hosted = RespondUpstream("{\"result\":1}", HttpStatusCode.ServiceUnavailable);
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token")));
                await hosted;
                hosted = RespondUpstream("{\"result\":1}", HttpStatusCode.ServiceUnavailable);
                AssertSigned(await Call("GetKey", "assigned", "second-token"), "local-seat");
                await hosted;

                // A verified permission change supersedes the older token snapshot across restarts.
                claims["SignDate"] = (long)claims["SignDate"] + 1;
                claims["F1"] = false;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                AssertSigned(await Call("GetKey", "assigned", "fixture-token"), "local-seat");
                await hosted;
                currentUpstream = unavailableUrl;
                ConfigureServer();
                AssertSigned(await Call("Activate", "local-seat", "fixture-token"), "local-seat");
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "second-token")));

                // Same-second conflicting snapshots cannot establish which permissions are current.
                currentUpstream = upstreamUrl;
                claims["F1"] = true;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "second-token")));
                await hosted;
                currentUpstream = unavailableUrl;
                ConfigureServer();
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token")));
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "second-token")));

                // A signed block also supersedes earlier successes for other tokens.
                currentUpstream = upstreamUrl;
                claims["SignDate"] = (long)claims["SignDate"] + 1;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                AssertSigned(await Call("GetKey", "assigned", "fixture-token"), "local-seat");
                await hosted;
                claims["SignDate"] = (long)claims["SignDate"] + 1;
                claims["Block"] = true;
                hosted = RespondUpstream(issuer.Sign(claims.ToString(Formatting.None)));
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "second-token")));
                await hosted;
                currentUpstream = unavailableUrl;
                ConfigureServer();
                Assert.Equal(1, Result(await Call("GetKey", "assigned", "fixture-token")));
            }
            finally
            {
                Program.attemptToRefresh = previousRefresh;
                Program.localFloatingServer = previousFloating;
                Program.licenseCache = previousCache;
                Environment.SetEnvironmentVariable(adminPasswordVariable, previousAdminPassword);
                for (int i = 0; i < properties.Length; i++)
                    properties[i].SetValue(null, previousValues[i]);
            }

            void ConfigureServer()
            {
                var store = new OnlinePublisherTrust(publisherPem, configuration.CacheLength, configuration.ValidUntil);
                store.EnablePersistence(database);
                properties[0].SetValue(null, mlDsaOnly);
                properties[1].SetValue(null, new NodeLockedAssignments(database, configuration, Array.Empty<LAResult>(), errors));
                properties[2].SetValue(null, store);
                properties[3].SetValue(null, LocalSigningPolicy.FromConfiguration(configuration));
                properties[4].SetValue(null, null);
            }

            async Task<JObject> Call(string method, string machine, string token, bool format = true)
            {
                var fields = "ProductId=" + key.ProductId + "&Key=" + key.Key + "&MachineCode=" + machine + "&token=" + token;
                if (format) fields += "&LicenseFormat=MLDsaV1";
                else fields += "&Sign=true&SignMethod=1";
                using var content = new StringContent(fields, Encoding.UTF8, "application/x-www-form-urlencoded");
                var pending = client.PostAsync(new Uri(localUrl, "/api/key/" + method), content);
                var context = await local.GetContextAsync().WaitAsync(client.Timeout);
                var activity = (ActivityEvent)null;
                try { Program.ServeApiRequest(context, currentUpstream, ref activity); }
                finally { context.Response.Close(); }
                using var response = await pending;
                response.EnsureSuccessStatusCode();
                return JObject.Parse(await response.Content.ReadAsStringAsync());
            }

            async Task RespondUpstream(string body, HttpStatusCode status = HttpStatusCode.OK)
            {
                var context = await upstream.GetContextAsync().WaitAsync(client.Timeout);
                try
                {
                    Assert.Equal("/api/key/GetKey", context.Request.Url.AbsolutePath);
                    using var reader = new StreamReader(context.Request.InputStream);
                    Assert.Contains("LicenseFormat=MLDsaV1", await reader.ReadToEndAsync());
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.StatusCode = (int)status;
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                }
                finally { context.Response.Close(); }
            }

            static int Result(JObject response) => (int)response.GetValue("result", StringComparison.OrdinalIgnoreCase);

            void AssertSigned(JObject response, string machine)
            {
                Assert.True(Result(response) == 0, (string)response.GetValue("message", StringComparison.OrdinalIgnoreCase));
                var payload = Convert.FromBase64String((string)response["signedPayload"]);
                Assert.True(responseKey.VerifyData(payload, Convert.FromBase64String((string)response["signature"])));
                var devices = (JArray)JObject.Parse(Encoding.UTF8.GetString(payload))["license"]["ActivatedMachines"];
                Assert.Contains(devices, device => (string)device["Mid"] == machine);
            }

            void AssertRsaSigned(JObject response)
            {
                Assert.True(Result(response) == 0, (string)response.GetValue("message", StringComparison.OrdinalIgnoreCase));
                Assert.True(server.VerifyData(Convert.FromBase64String((string)response.GetValue("LicenseKey", StringComparison.OrdinalIgnoreCase)),
                    Convert.FromBase64String((string)response.GetValue("Signature", StringComparison.OrdinalIgnoreCase)),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }

#pragma warning restore SYSLIB5006
        }

        private static HttpListener StartListener(out Uri url)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            url = new Uri($"http://localhost:{port}/");
            var listener = new HttpListener();
            listener.Prefixes.Add(url.AbsoluteUri);
            listener.Start();
            return listener;
        }


        [Fact]
        public async Task RsaOfflineVerificationStaysLocalAndLegacyExportsKeepTheirFallback()
        {
            using var upstream = StartListener(out var origin);
            using var local = StartListener(out var url);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = url };
            var requests = 0;
            using var stopping = new CancellationTokenSource();
            var mock = Respond();
            var previousRefresh = Program.attemptToRefresh;
            var previousFloating = Program.localFloatingServer;
            var previousCache = Program.licenseCache;
            var flags = new[] { nameof(Program.EnforceOffline), nameof(Program.LocalFiles) };
            var properties = Array.ConvertAll(flags, name => typeof(Program).GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic));
            var previousValues = Array.ConvertAll(properties, property => property.GetValue(null));
            var format = new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 };
            var file = FileWith(2, Now - 30, "listed");

            try
            {
                Program.attemptToRefresh = false;
                Program.localFloatingServer = false;
                Program.licenseCache = new Dictionary<LAKey, LAResult> { [format] = file };
                properties[0].SetValue(null, true);
                properties[1].SetValue(null, FileStore(Program.licenseCache));

                var overview = ServerPages.Overview("Offline configuration", null, 0);
                Assert.Contains("Maximum License File Age", overview.Value);
                Assert.DoesNotContain("Cache Length", overview.Value);

                Assert.Equal(file.Response, await Call("Activate"));
                Assert.Equal(file.Response, await Call("GetKey"));
                AssertError(await Call("Deactivate"));
                AssertError(await Call("GetKey", "missing"));
                AssertError(await Call("Activate", "missing"));
                AssertError(await Call("Activate", extra: "&FloatingTimeInterval=120"));
                AssertError(await Call("Activate", extra: "&LicenseFormat=MLDsaV1"));

                foreach (var blocked in new[] { false, true })
                {
                    var inactive = SignTestLicense(new LicenseKeyPI
                    {
                        ProductId = key.ProductId, Key = key.Key, SignDate = Now - 10,
                        Block = blocked, Expires = blocked ? Now + 86400 : Now - 1,
                        ActivatedMachines = new List<ActivationDataPIV3> { new ActivationDataPIV3 { Mid = "listed" } }
                    });
                    Program.licenseCache[format] = inactive;
                    Assert.Equal(inactive.Response, await Call("GetKey"));
                    AssertError(await Call("Activate"));
                }

                Assert.Equal(0, requests);
                properties[0].SetValue(null, false);
                Assert.Contains("Cache Length", ServerPages.Overview("Legacy configuration", null, 0).Value);
                Assert.Contains("mock upstream", await Call("GetKey", "missing"));
                Assert.Equal(1, requests);
            }
            finally
            {
                Program.attemptToRefresh = previousRefresh;
                Program.localFloatingServer = previousFloating;
                Program.licenseCache = previousCache;
                for (int i = 0; i < properties.Length; i++) properties[i].SetValue(null, previousValues[i]);
                stopping.Cancel();
                upstream.Stop();
                await mock.WaitAsync(TimeSpan.FromSeconds(10));
            }

            async Task Respond()
            {
                try
                {
                    while (!stopping.IsCancellationRequested)
                    {
                        var request = await upstream.GetContextAsync();
                        requests++;
                        using var response = request.Response;
                        var body = Encoding.UTF8.GetBytes(Helpers.ErrorResponse("mock upstream"));
                        response.ContentLength64 = body.Length;
                        await response.OutputStream.WriteAsync(body);
                    }
                }
                catch (HttpListenerException) when (stopping.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { }
            }

            async Task<string> Call(string method, string license = "sample", string extra = "")
            {
                using var form = new StringContent("ProductId=7&Key=" + license + "&SignMethod=1&MachineCode=listed" + extra,
                    Encoding.UTF8, "application/x-www-form-urlencoded");
                var pending = client.PostAsync("/api/key/" + method, form);
                var context = await local.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                ActivityEvent activity = null;
                Program.ServeApiRequest(context, origin, ref activity);
                using var result = await pending;
                return await result.Content.ReadAsStringAsync();
            }
        }

        [Fact]
        public void FloatingResponsesPreservePublisherFieldsForBothFormats()
        {
            var input = new LicenseKeyPI
            {
                ProductId = key.ProductId, Key = key.Key, SignDate = Now - 60, Expires = Now + 3600,
                AllowedMachines = "workstation", Notes = "2026-10-14T01:02:03.123Z", MaxNoOfMachines = 1
            };
            var file = SignTestLicense(input);
            var devices = new List<ActivationDataPIV3> { new ActivationDataPIV3 { Mid = "floating:workstation" } };
            var rsa = JObject.Parse(Helpers.SignLocalResponse(file, devices, policy.ServerKey));
            var bytes = Convert.FromBase64String((string)rsa["LicenseKey"]);
            Assert.True(server.VerifyData(bytes, Convert.FromBase64String((string)rsa["Signature"]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var data = JsonConvert.DeserializeObject<LicenseKeyPI>(Encoding.UTF8.GetString(bytes));
            Assert.Equal(input.AllowedMachines, data.AllowedMachines);
            Assert.Equal(input.Notes, data.Notes);
            Assert.Equal("floating:workstation", Assert.Single(data.ActivatedMachines).Mid);
            Assert.True(data.SignDate > input.SignDate);

            if (!MLDsa.IsSupported) return;
#pragma warning disable SYSLIB5006
            using var responseKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var signer = LocalSigningPolicy.FromMlDsaKey(true, responseKey.ExportPkcs8PrivateKeyPem());
#pragma warning restore SYSLIB5006
            var ml = JObject.Parse(Helpers.SignLocalResponse(file, devices, null, signer.Sign));
            var payload = Convert.FromBase64String((string)ml["signedPayload"]);
            Assert.True(responseKey.VerifyData(payload, Convert.FromBase64String((string)ml["signature"])));
            var claims = JObject.Parse(Encoding.UTF8.GetString(payload))["license"];
            Assert.Equal(data.AllowedMachines, (string)claims["AllowedMachines"]);
            Assert.Equal(data.ActivatedMachines[0].Mid, (string)claims["ActivatedMachines"][0]["Mid"]);
        }

        [Fact]
        public async Task OfflineVerificationAcceptsRegularSignedFilesWithoutLocalSigning()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var issuer = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisherKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var now = DateTimeOffset.UtcNow;
            var config = new LicenseServerConfiguration
            {
                OfflineMode = true, Port = 8080, CacheLength = 1, ValidUntil = now.AddDays(2),
                MlDsaPublisherId = "devolens:42", MlDsaPublisherKey = publisherKey.ExportSubjectPublicKeyInfoPem()
            };
            OfflinePackage ReadConfig() => OfflinePackage.ReadConfiguration(
                OfflinePackage.Sign(JsonConvert.SerializeObject(config), OfflinePackage.ConfigFormat, issuer.ExportPkcs8PrivateKeyPem()),
                issuer.ExportSubjectPublicKeyInfoPem());

            var trust = ReadConfig();
            Assert.True(trust.VerificationOnly);
            Assert.False(trust.CreateSigningPolicy(true).MlDsaEnabled);
            Assert.False(trust.CreateSigningPolicy(false).RsaEnabled);
            config.EnableMlDsaResponses = true;
            Assert.Throws<InvalidDataException>(() => ReadConfig());
            config.EnableMlDsaResponses = false;
            config.MlDsaServerPrivateKey = publisherKey.ExportPkcs8PrivateKeyPem();
            Assert.Throws<InvalidDataException>(() => ReadConfig());
            config.MlDsaServerPrivateKey = null;
            config.ValidUntil = now.AddMinutes(10);
            var shortLived = ReadConfig();

            var claims = new JObject
            {
                ["ProductId"] = key.ProductId, ["Key"] = key.Key, ["SignDate"] = Now - 10,
                ["Expires"] = Now + 259200, ["Block"] = false, ["MaxNoOfMachines"] = 2,
                ["ActivatedMachines"] = new JArray(new JObject { ["Mid"] = "listed", ["Time"] = Now - 30 },
                    new JObject { ["Mid"] = "floating:lease", ["Time"] = Now - 30 })
            };
            string ActivationFile(bool? authorized = null)
            {
                var signed = JObject.FromObject(new
                {
                    format = LocalSigningPolicy.Format, algorithm = "ML-DSA-44",
                    keyId = OfflinePackage.PublicKeyId(config.MlDsaPublisherKey),
                    license = claims
                });
                if (authorized.HasValue) signed["offlineLicenseServer"] = authorized.Value;

                var payload = Encoding.UTF8.GetBytes(signed.ToString(Formatting.None));
                return JsonConvert.SerializeObject(new
                {
                    result = 0, signedPayload = Convert.ToBase64String(payload),
                    signature = Convert.ToBase64String(publisherKey.SignData(payload))
                }, Formatting.Indented);
            }

            var original = ActivationFile();
            var cache = new Dictionary<LAKey, LAResult>();
            LocalLicenseFiles OpenStore() => new LocalLicenseFiles(DatabasePath, cache, null, null,
                1, trust.Configuration.ValidUntil, offlineTrust: trust);
            var store = OpenStore();
            Assert.Equal(claims.ToString(Formatting.None), trust.ReadEntitlement(ActivationFile(true)));
            var legacy = OfflinePackage.Sign(claims.ToString(), OfflinePackage.LicenseFormat, publisherKey.ExportPkcs8PrivateKeyPem());
            Assert.NotNull(store.Import("legacy.skm", Encoding.UTF8.GetBytes(legacy)));
            Assert.Null(store.Import("upload.skm", Encoding.UTF8.GetBytes(original)));
            cache.Clear();
            store = OpenStore();
            var file = Assert.Single(cache).Value;
            var shortStore = new LocalLicenseFiles(DatabasePath, cache, null, null, 1,
                shortLived.Configuration.ValidUntil, offlineTrust: shortLived);
            Assert.True(shortStore.CanReturnPublisherResponse(file, APIMethod.GetKey, null, now));
            Assert.False(shortStore.CanReturnPublisherResponse(file, APIMethod.GetKey, null, now.AddMinutes(11)));
            Assert.False(store.CanReturnPublisherResponse(file, APIMethod.GetKey, null, now.AddDays(1)));
            Assert.False(store.CanReturnPublisherResponse(file, APIMethod.GetKey, null, now.AddMinutes(-1)));

            using var local = StartListener(out var localUrl);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
            var previousRefresh = Program.attemptToRefresh;
            var previousFloating = Program.localFloatingServer;
            var previousCache = Program.licenseCache;
            var flags = new[] { nameof(Program.OfflineTrust), nameof(Program.LocalSigning), nameof(Program.LocalFiles) };
            var properties = Array.ConvertAll(flags, name => typeof(Program).GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic));
            var previousValues = Array.ConvertAll(properties, property => property.GetValue(null));
            try
            {
                Program.attemptToRefresh = false;
                Program.localFloatingServer = false;
                Program.licenseCache = cache;
                properties[0].SetValue(null, trust);
                properties[1].SetValue(null, trust.CreateSigningPolicy(true));
                properties[2].SetValue(null, store);

                Assert.Equal(original, await Call("GetKey"));
                Assert.Equal(original, await Call("Activate", "listed"));
                AssertDenied(await Call("Activate", "unknown"));
                AssertDenied(await Call("Activate", ""));
                AssertDenied(await Call("Activate", "floating:lease"));
                AssertDenied(await Call("Activate", "listed", "&FloatingTimeInterval=10"));
                AssertDenied(await Call("GetKey", format: false));
                AssertDenied(await Call("Deactivate", "listed"));
                Assert.Null(store.Remove(key));
                AssertDenied(await Call("Activate", "listed"));

                var path = Path.Combine(directory.FullName, "verification.skm");
                File.WriteAllText(path, original);
                Assert.True(Helpers.LoadLicenseFromFile(cache, new ConcurrentDictionary<LAKey, string>(), path,
                    null, 1, out var error, trust), error);
                properties[2].SetValue(null, OpenStore());
                Assert.Equal(original, await Call("Activate", "listed"));

                claims["Block"] = true;
                claims["SignDate"] = Now - 5;
                File.WriteAllText(path, ActivationFile(true));
                Assert.True(Helpers.LoadLicenseFromFile(cache, new ConcurrentDictionary<LAKey, string>(), path,
                    null, 1, out error, trust), error);
                Assert.Equal(File.ReadAllText(path), await Call("GetKey"));
                AssertDenied(await Call("Activate", "listed"));
                claims["Block"] = false;
                claims["Expires"] = Now - 20;
                claims["SignDate"] = Now - 2;
                File.WriteAllText(path, ActivationFile(true));
                Assert.True(Helpers.LoadLicenseFromFile(cache, new ConcurrentDictionary<LAKey, string>(), path,
                    null, 1, out error, trust), error);
                Assert.Equal(File.ReadAllText(path), await Call("GetKey"));
                AssertDenied(await Call("Activate", "listed"));
            }
            finally
            {
                Program.attemptToRefresh = previousRefresh;
                Program.localFloatingServer = previousFloating;
                Program.licenseCache = previousCache;
                for (int i = 0; i < properties.Length; i++) properties[i].SetValue(null, previousValues[i]);
            }

            static void AssertDenied(string response) =>
                Assert.Equal(1, (int)JObject.Parse(response).GetValue("result", StringComparison.OrdinalIgnoreCase));

            async Task<string> Call(string method, string machine = "", string extra = "", bool format = true)
            {
                var fields = "ProductId=" + key.ProductId + "&Key=" + key.Key + "&MachineCode=" + machine + extra;
                fields += format ? "&LicenseFormat=MLDsaV1" : "&Sign=true&SignMethod=1";
                using var content = new StringContent(fields, Encoding.UTF8, "application/x-www-form-urlencoded");
                var pending = client.PostAsync(new Uri(localUrl, "/api/key/" + method), content);
                var context = await local.GetContextAsync().WaitAsync(client.Timeout);
                ActivityEvent activity = null;
                try { Program.ServeApiRequest(context, new Uri("http://127.0.0.1:1/"), ref activity); }
                finally { context.Response.Close(); }
                using var response = await pending;
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
#pragma warning restore SYSLIB5006
        }

        [Fact]
        public void MlDsaEntitlementSupportsLegacyClientsAndPreservesAssignmentsAcrossMigration()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var root = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var publisherMlDsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var serverMlDsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var file = FileWith(3, Now - 10, "from-publisher");
            var legacy = Open(file);
            Assert.Null(legacy.Change(key, "local-assignment", false));

            var nextPolicy = new LicenseServerConfiguration
            {
                Port = 8080, CacheLength = 30, OfflineMode = true, AllowLocalNodeLockedActivations = true,
                ValidUntil = policy.ValidUntil, RSAPublicKey = policy.RSAPublicKey,
                MlDsaPublisherId = "test-publisher",
                MlDsaPublisherKey = publisherMlDsa.ExportSubjectPublicKeyInfoPem(),
                EnableMlDsaResponses = true,
                MlDsaServerPrivateKey = serverMlDsa.ExportPkcs8PrivateKeyPem(),
                MlDsaServerPublicKey = serverMlDsa.ExportSubjectPublicKeyInfoPem(),
                ServerKey = policy.ServerKey,
                OfflineRsaServerPublicKey = server.ToXmlString(false)
            };
            var configuration = OfflinePackage.Sign(JsonConvert.SerializeObject(nextPolicy),
                OfflinePackage.ConfigFormat, root.ExportPkcs8PrivateKeyPem());
            Assert.Throws<InvalidDataException>(() => OfflinePackage.ReadConfiguration(configuration, nextPolicy.MlDsaPublisherKey));
            var trust = OfflinePackage.ReadConfiguration(configuration, root.ExportSubjectPublicKeyInfoPem());
            var signing = trust.CreateSigningPolicy(requireMlDsa: false);
            Assert.True(signing.RsaEnabled);
            Assert.True(signing.MlDsaEnabled);

            var wrongResponseKey = LocalSigningPolicy.FromMlDsaKey(true, publisherMlDsa.ExportPkcs8PrivateKeyPem());
            Assert.Throws<InvalidDataException>(() => trust.ValidateResponseKeys(wrongResponseKey));

            var strictSigning = trust.CreateSigningPolicy(requireMlDsa: true);
            Assert.False(strictSigning.RsaEnabled);
            Assert.True(strictSigning.MlDsaEnabled);

            // The RSA publisher key can remain in the export for assignment migration.
            // Only the explicit offline RSA response key authorizes local RSA responses.
            nextPolicy.OfflineRsaServerPublicKey = null;
            var mlDsaOnlyConfiguration = OfflinePackage.Sign(JsonConvert.SerializeObject(nextPolicy),
                OfflinePackage.ConfigFormat, root.ExportPkcs8PrivateKeyPem());
            var mlDsaOnlyTrust = OfflinePackage.ReadConfiguration(mlDsaOnlyConfiguration, root.ExportSubjectPublicKeyInfoPem());
            var inferredSigning = mlDsaOnlyTrust.CreateSigningPolicy(requireMlDsa: false);
            Assert.False(inferredSigning.RsaEnabled);
            Assert.True(inferredSigning.MlDsaEnabled);
            Assert.NotNull(inferredSigning.ValidateRequest(null, out _));
            Assert.Null(inferredSigning.ValidateRequest(LocalSigningPolicy.Format, out _));

            var licensePath = Path.Combine(directory.FullName, "license.skm");
            var rsaSource = File.ReadAllText(licensePath);
            Assert.False(Helpers.TryReadLicenseFile(rsaSource, "license.skm", policy.RSAPublicKey, 30,
                out _, out _, out _, trust));
            var claims = Encoding.UTF8.GetString(Convert.FromBase64String((string)JObject.Parse(rsaSource)["LicenseKey"]));
            var wrongPurpose = OfflinePackage.Sign(claims, OfflinePackage.ConfigFormat, publisherMlDsa.ExportPkcs8PrivateKeyPem());
            var wrongPublisher = OfflinePackage.Sign(claims, OfflinePackage.LicenseFormat, root.ExportPkcs8PrivateKeyPem());
            var entitlement = OfflinePackage.Sign(claims, OfflinePackage.LicenseFormat, publisherMlDsa.ExportPkcs8PrivateKeyPem());
#pragma warning restore SYSLIB5006

            Assert.False(Helpers.TryReadLicenseFile(wrongPurpose, "license.skm", null, 30, out _, out _, out _, trust));
            Assert.False(Helpers.TryReadLicenseFile(wrongPublisher, "license.skm", null, 30, out _, out _, out _, trust));
            var tampered = JObject.Parse(entitlement);
            tampered["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.Replace("from-publisher", "forged-device")));
            Assert.False(Helpers.TryReadLicenseFile(tampered.ToString(), "license.skm", null, 30, out _, out _, out _, trust));

            File.WriteAllText(licensePath, entitlement);
            var cache = new Dictionary<LAKey, LAResult>();
            Assert.True(Helpers.LoadLicenseFromFile(cache, new ConcurrentDictionary<LAKey, string>(), licensePath,
                null, 30, out var error, trust), error);

            var migrated = new NodeLockedAssignments(DatabasePath, trust.Configuration, cache.Values, errors);
            Assert.Empty(errors);
            var rsa = JObject.Parse(migrated.SignedResponse(key, false, "local-assignment", null));
            Assert.True(server.VerifyData(Convert.FromBase64String((string)rsa["LicenseKey"]),
                Convert.FromBase64String((string)rsa["Signature"]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            var pqc = JObject.Parse(migrated.SignedResponse(key, false, "local-assignment", null, mlDsaSigner: signing.Sign));
            var payload = Convert.FromBase64String((string)pqc["signedPayload"]);
            Assert.True(serverMlDsa.VerifyData(payload, Convert.FromBase64String((string)pqc["signature"])));
            Assert.Equal("local-assignment", (string)JObject.Parse(Encoding.UTF8.GetString(payload))["license"]["ActivatedMachines"][0]["Mid"]);

            var legacyUploads = new LocalLicenseFiles(DatabasePath, new Dictionary<LAKey, LAResult>(), null,
                policy.RSAPublicKey, 30, policy.ValidUntil);
            Assert.Null(legacyUploads.Import("rsa.skm", Encoding.UTF8.GetBytes(rsaSource)));

            var uploads = new LocalLicenseFiles(DatabasePath, new Dictionary<LAKey, LAResult>(), null,
                null, 30, trust.Configuration.ValidUntil, offlineTrust: trust);
            Assert.NotNull(uploads.Import("rsa.skm", Encoding.UTF8.GetBytes(rsaSource)));
            Assert.Null(uploads.Import("mldsa.skm", Encoding.UTF8.GetBytes(entitlement)));
            var restored = new Dictionary<LAKey, LAResult>();
            _ = new LocalLicenseFiles(DatabasePath, restored, null, null, 30, trust.Configuration.ValidUntil, offlineTrust: trust);
            Assert.Single(restored);
        }
    }
}
