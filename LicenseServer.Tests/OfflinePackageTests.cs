using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
            var signing = LocalSigningPolicy.FromConfiguration(trust.Configuration);
            trust.ValidateResponseKeys(signing);
            Assert.True(signing.RsaEnabled);
            Assert.True(signing.MlDsaEnabled);

            var wrongResponseKey = LocalSigningPolicy.FromMlDsaKey(true, publisherMlDsa.ExportPkcs8PrivateKeyPem());
            Assert.Throws<InvalidDataException>(() => trust.ValidateResponseKeys(wrongResponseKey));

            var strictSigning = LocalSigningPolicy.FromConfiguration(trust.Configuration, requireMlDsa: true);
            trust.ValidateResponseKeys(strictSigning);
            Assert.False(strictSigning.RsaEnabled);
            Assert.True(strictSigning.MlDsaEnabled);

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
