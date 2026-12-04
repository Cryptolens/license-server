using System;
using System.Security.Cryptography;
using System.Text;
using MessagePack;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public class LocalSigningTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void AlgorithmsCanBeEnabledIndependently(bool rsaEnabled, bool mlDsaEnabled)
        {
            var policy = new LocalSigningPolicy(rsaEnabled, mlDsaEnabled ? _ => "signed" : null);

            Assert.Equal(rsaEnabled, policy.ValidateRequest(null, out var rsaRequested) == null);
            Assert.False(rsaRequested);
            Assert.Equal(mlDsaEnabled, policy.ValidateRequest("MLDsaV1", out var mlDsaRequested) == null);
            Assert.True(mlDsaRequested);
            Assert.NotNull(policy.ValidateRequest("unrecognized", out _));
        }

        [Fact]
        public void DashboardConfigurationAuthenticatesTheEmbeddedResponseKey()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var responseKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            using var issuer = RSA.Create(2048);
            var configuration = new LicenseServerConfiguration
            {
                EnableMlDsaResponses = true,
                MlDsaServerPrivateKey = responseKey.ExportPkcs8PrivateKeyPem()
            };
#pragma warning restore SYSLIB5006
            var serialized = MessagePackSerializer.Serialize(configuration);
            var envelope = new SerializedLSC
            {
                LSC = serialized,
                Signature = issuer.SignData(serialized, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            };

            var signed = Convert.ToBase64String(MessagePackSerializer.Serialize(envelope));
            var authenticated = Helpers.ReadConfiguration(signed, issuer.ToXmlString(false));
            Assert.NotNull(authenticated);

            var policy = LocalSigningPolicy.FromConfiguration(authenticated);
            Assert.True(policy.RsaEnabled);
            Assert.True(policy.MlDsaEnabled);
            var response = JObject.Parse(policy.Sign(@"{""ProductId"":42,""Key"":""pilot-license""}"));
            Assert.True(responseKey.VerifyData(Convert.FromBase64String((string)response["signedPayload"]),
                Convert.FromBase64String((string)response["signature"])));

            configuration.MlDsaServerPrivateKey = "replaced key";
            envelope.LSC = MessagePackSerializer.Serialize(configuration);
            var tampered = Convert.ToBase64String(MessagePackSerializer.Serialize(envelope));
            Assert.Null(Helpers.ReadConfiguration(tampered, issuer.ToXmlString(false)));
        }

        [Fact]
        public void ResponseVerifiesWithPinnedKeyAndDetectsTampering()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var policy = LocalSigningPolicy.FromMlDsaKey(true, key.ExportPkcs8PrivateKeyPem());
            var response = JObject.Parse(policy.Sign(@"{""ProductId"":42,""Key"":""pilot-license""}"));
            var bytes = Convert.FromBase64String((string)response["signedPayload"]);
            var signature = Convert.FromBase64String((string)response["signature"]);
            using var verifier = MLDsa.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo());
#pragma warning restore SYSLIB5006

            Assert.Equal(0, (int)response["result"]);
            Assert.True(verifier.VerifyData(bytes, signature));

            var payload = JObject.Parse(Encoding.UTF8.GetString(bytes));
            Assert.Equal("MLDsaV1", (string)payload["format"]);
            Assert.Equal("ML-DSA-44", (string)payload["algorithm"]);
            Assert.Equal(42, (int)payload["license"]["ProductId"]);

            bytes[bytes.Length - 1] ^= 1;
            Assert.False(verifier.VerifyData(bytes, signature));
        }
    }
}
