using System;
#if NET10_0_OR_GREATER
// The .NET 10 ML-DSA API is experimental. Restrict its use to the opt-in pilot.
#pragma warning disable SYSLIB5006
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#endif

namespace LicenseServer
{
    internal sealed class LocalSigningPolicy
    {
        internal const string Format = "MLDsaV1";
        internal const string RsaSetting = "LICENSE_SERVER_ENABLE_RSA";
        internal const string MlDsaSetting = "LICENSE_SERVER_ENABLE_ML_DSA";

        private readonly bool rsaEnabled;
        private readonly Func<string, string> signer;

        internal LocalSigningPolicy(bool rsaEnabled, Func<string, string> signer, string keyId = null)
        {
            this.rsaEnabled = rsaEnabled;
            this.signer = signer;
            KeyId = keyId;
        }

        internal bool MlDsaEnabled => signer != null;
        internal bool RsaEnabled => rsaEnabled;
        internal string KeyId { get; }

        internal static LocalSigningPolicy FromConfiguration(LicenseServerConfiguration configuration, bool requireMlDsa = false)
        {
            var mlDsaOnlyOnline = configuration?.MlDsaOnlyOnline == true;
            var rsaEnabled = !requireMlDsa && !mlDsaOnlyOnline && ReadSetting(RsaSetting, true);
            var mlDsaEnabled = requireMlDsa || (mlDsaOnlyOnline
                ? configuration.EnableMlDsaResponses
                : ReadSetting(MlDsaSetting, configuration?.EnableMlDsaResponses == true));
            if (!mlDsaEnabled)
                return new LocalSigningPolicy(rsaEnabled, null);

#if NET10_0_OR_GREATER
            if (!MLDsa.IsSupported)
                throw new InvalidOperationException("The operating system cryptographic provider does not support ML-DSA.");

            var privateKey = configuration?.MlDsaServerPrivateKey;
            if (string.IsNullOrWhiteSpace(privateKey))
                throw new InvalidOperationException("The signed configuration must supply an ML-DSA-44 response private key.");

            return FromMlDsaKey(rsaEnabled, privateKey);
#else
            throw new InvalidOperationException("ML-DSA license signing requires the .NET 10 License Server build.");
#endif
        }

#if NET10_0_OR_GREATER
        internal static LocalSigningPolicy FromMlDsaKey(bool rsaEnabled, string privateKeyPem)
        {
            using (var key = MLDsa.ImportFromPem(privateKeyPem))
            {
                if (key.Algorithm != MLDsaAlgorithm.MLDsa44)
                    throw new InvalidOperationException("The pilot requires an ML-DSA-44 key.");

                var testMessage = Encoding.UTF8.GetBytes("Devolens License Server startup");
                if (!key.VerifyData(testMessage, key.SignData(testMessage)))
                    throw new InvalidOperationException("The ML-DSA signing self-test failed.");

                var privateKey = key.ExportPkcs8PrivateKey();
                var keyId = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
                return new LocalSigningPolicy(rsaEnabled, payload => SignMlDsa(payload, privateKey, keyId), keyId);
            }
        }
#endif

        internal string ValidateRequest(string format, out bool useMlDsa)
        {
            useMlDsa = string.Equals(format, Format, StringComparison.Ordinal);
            if (useMlDsa)
                return MlDsaEnabled ? null : "ML-DSA license responses are disabled.";

            if (!string.IsNullOrEmpty(format))
                return "Unsupported license format.";

            return rsaEnabled ? null : "RSA license responses are disabled.";
        }

        internal string Sign(string licenseJson) => signer(licenseJson);

        internal static bool ReadSetting(string name, bool defaultValue)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value == null)
                return defaultValue;

            if (!bool.TryParse(value, out var enabled))
                throw new InvalidOperationException(name + " must be true or false.");

            return enabled;
        }

#if NET10_0_OR_GREATER
        private static string SignMlDsa(string licenseJson, byte[] privateKey, string keyId)
        {
            var payload = JsonConvert.SerializeObject(new
            {
                format = Format,
                algorithm = "ML-DSA-44",
                keyId,
                license = JsonConvert.DeserializeObject<JObject>(licenseJson,
                    new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
            });
            var bytes = Encoding.UTF8.GetBytes(payload);

            using (var key = MLDsa.ImportPkcs8PrivateKey(privateKey))
            {
                return JsonConvert.SerializeObject(new
                {
                    result = 0,
                    message = "",
                    signedPayload = Convert.ToBase64String(bytes),
                    signature = Convert.ToBase64String(key.SignData(bytes))
                });
            }
        }
#endif
    }
}
