#pragma warning disable SYSLIB5006
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LicenseServer
{
    internal sealed class OfflinePackage
    {
        internal const string ConfigFormat = "MLDsaOfflineConfigV1";
        internal const string OnlineConfigFormat = "MLDsaOnlineConfigV1";
        internal const string MlDsaOnlyOnlineConfigFormat = "MLDsaOnlyOnlineConfigV1";
        internal const string LicenseFormat = "MLDsaOfflineLicenseV1";
        internal const string StrictSetting = "LICENSE_SERVER_REQUIRE_ML_DSA";
        internal const string RequireOnlineConfigSetting = "LICENSE_SERVER_REQUIRE_ML_DSA_ONLINE_CONFIG";
        internal const string RequireMlDsaOnlyOnlineConfigSetting = "LICENSE_SERVER_REQUIRE_ML_DSA_ONLY_ONLINE_CONFIG";

        // Public keys used for verification come from an installation trust anchor or an already verified configuration.
        internal LicenseServerConfiguration Configuration { get; private set; }
        internal bool VerificationOnly => !Configuration.LocalFloatingServer && !Configuration.AllowLocalNodeLockedActivations;

        internal static string UnwrapConfigurationEnvelope(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            text = text.Trim();
            // Existing exports contain JSON. New exports wrap the same JSON in Base64.
            if (text[0] == '{')
                return text;

            const int maxEncodedLength = ((LocalLicenseFiles.MaxFileBytes + 2) / 3) * 4;
            if (text.Length > maxEncodedLength)
                return null;

            try
            {
                var bytes = Convert.FromBase64String(text);
                if (bytes.Length == 0 || bytes.Length > LocalLicenseFiles.MaxFileBytes || bytes[0] != (byte)'{')
                    return null;

                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (FormatException)
            {
                return null;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        internal static OfflinePackage ReadConfiguration(string envelope, string rootPem)
        {
            return ReadOfflineConfiguration(ReadEnvelope(envelope), rootPem);
        }

        private static OfflinePackage ReadOfflineConfiguration(JObject envelope, string rootPem)
        {
            var json = Verify(envelope, ConfigFormat, rootPem);
            var configuration = Parse(json).ToObject<LicenseServerConfiguration>();
            ValidateConfiguration(configuration);
            return new OfflinePackage { Configuration = configuration };
        }

        internal static LicenseServerConfiguration ReadPinnedConfiguration(string text,
            bool requireOfflineConfig, bool requireOnlineConfig, out OfflinePackage offlineTrust,
            bool requireMlDsaOnlyOnlineConfig = false)
        {
            using (var stream = typeof(OfflinePackage).Assembly.GetManifestResourceStream("LicenseServer.ConfigurationIssuer.pem"))
            {
                if (stream == null)
                    throw new InvalidDataException("This License Server build has no pinned ML-DSA configuration issuer public key.");

                using (var reader = new StreamReader(stream))
                    return ReadSignedConfiguration(text, reader.ReadToEnd(), requireOfflineConfig, requireOnlineConfig,
                        out offlineTrust, requireMlDsaOnlyOnlineConfig);
            }
        }

        internal static LicenseServerConfiguration ReadSignedConfiguration(string text, string rootPem,
            bool requireOfflineConfig, bool requireOnlineConfig, out OfflinePackage offlineTrust,
            bool requireMlDsaOnlyOnlineConfig = false)
        {
            const string onlyOnlineRequired = "This server requires an ML-DSA-only online configuration (MLDsaOnlyOnlineConfigV1).";
            if (requireMlDsaOnlyOnlineConfig && (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith("{", StringComparison.Ordinal)))
                throw new InvalidDataException(onlyOnlineRequired);

            var envelope = ReadEnvelope(text);
            var format = (string)envelope["format"];
            offlineTrust = null;
            var mlDsaOnlyOnline = format == MlDsaOnlyOnlineConfigFormat;
            if (requireMlDsaOnlyOnlineConfig && !mlDsaOnlyOnline)
                throw new InvalidDataException(onlyOnlineRequired);

            if ((format == OnlineConfigFormat || mlDsaOnlyOnline) && !requireOfflineConfig)
            {
                var json = Verify(envelope, format, rootPem);
                var config = Parse(json).ToObject<LicenseServerConfiguration>();
                if (config.OfflineMode || config.EnforceOffline || config.CacheLength < 0 ||
                    config.Port < 1 || config.Port > 65535 || config.ValidUntil <= DateTimeOffset.UtcNow ||
                    config.LogRetentionDays < 0 || config.ReassignmentCooldownDays < 0 ||
                    !string.IsNullOrEmpty(config.PathToConfigFile))
                {
                    throw new InvalidDataException("Online ML-DSA configuration requires online mode, a nonnegative cache length, a valid port and a future expiry. External settings are disabled.");
                }

                if (config.CacheLength == 0 && (config.LocalFloatingServer || config.AllowLocalNodeLockedActivations))
                    throw new InvalidDataException("Local licensing requires a cache length of at least one day.");

                ValidatePublicKey(config.OnlineMlDsaPublisherKey);
                if (mlDsaOnlyOnline)
                {
                    ValidateMlDsaOnlyOnlineConfiguration(config);
                    config.MlDsaOnlyOnline = true;
                }

                if (config.LogRetentionDays == 0) config.LogRetentionDays = null;
                return config;
            }

            if (format == ConfigFormat && !requireOnlineConfig)
            {
                offlineTrust = ReadOfflineConfiguration(envelope, rootPem);
                return offlineTrust.Configuration;
            }

            throw new InvalidDataException("The ML-DSA configuration format does not match the required server mode.");
        }

        private static void ValidateMlDsaOnlyOnlineConfiguration(LicenseServerConfiguration config)
        {
            if (!string.IsNullOrEmpty(config.RSAPublicKey) || !string.IsNullOrEmpty(config.ServerKey) ||
                !string.IsNullOrEmpty(config.OfflineRsaServerPublicKey) ||
                (config.ActivationFiles != null && config.ActivationFiles.Count > 0) ||
                config.AllowOfflineFeatureEvents)
            {
                throw new InvalidDataException("ML-DSA-only online configuration cannot include RSA keys, activation files or offline feature events.");
            }

            if (config.AllowLocalNodeLockedActivations &&
                (string.IsNullOrWhiteSpace(config.MlDsaPublisherId) || config.MlDsaPublisherId.Length > 256))
                throw new InvalidDataException("Local node-locked assignments require a stable publisher identifier.");

            var localSigning = config.LocalFloatingServer || config.AllowLocalNodeLockedActivations;
            var hasResponseKey = !string.IsNullOrWhiteSpace(config.MlDsaServerPrivateKey);
            if (localSigning != config.EnableMlDsaResponses || localSigning != hasResponseKey)
                throw new InvalidDataException("ML-DSA-only online configuration requires a local response key for floating or node-locked assignments.");
        }

        internal string ReadEntitlement(string envelope)
        {
            var file = ReadEnvelope(envelope);
            if ((string)file["format"] == LicenseFormat)
            {
                // Legacy entitlements contain claims for local signing, not a client-verifiable MLDsaV1 response.
                if (VerificationOnly)
                    throw new InvalidDataException("Offline verification requires an MLDsaV1 activation file.");

                return Verify(file, LicenseFormat, Configuration.MlDsaPublisherKey);
            }

            var signed = ReadSignedLicense(file, Configuration.MlDsaPublisherKey);
            // Only local issuance needs delegation. Verification returns the original signed file.
            if (!VerificationOnly && (signed["offlineLicenseServer"]?.Type != JTokenType.Boolean || !(bool)signed["offlineLicenseServer"]))
                throw new InvalidDataException("This ML-DSA license file is not authorized for offline License Server use.");

            return ((JObject)signed["license"]).ToString(Formatting.None);
        }

        internal static JObject ReadSignedLicense(JObject envelope, string publisherPem)
        {
            if (envelope["result"]?.Type != JTokenType.Integer || (int)envelope["result"] != 0 ||
                envelope["signedPayload"]?.Type != JTokenType.String || envelope["signature"]?.Type != JTokenType.String)
            {
                throw new InvalidDataException("A signed ML-DSA license is required.");
            }

#if NET10_0_OR_GREATER
            var payload = Convert.FromBase64String((string)envelope["signedPayload"]);
            var signature = Convert.FromBase64String((string)envelope["signature"]);
            using (var publisher = ImportPublicKey(publisherPem))
            {
                if (!publisher.VerifyData(payload, signature))
                    throw new InvalidDataException("The publisher license signature could not be verified.");

                var signed = Parse(new UTF8Encoding(false, true).GetString(payload));
                var publisherKeyId = PublicKeyId(publisher);
                if ((string)signed["format"] != LocalSigningPolicy.Format || (string)signed["algorithm"] != "ML-DSA-44" ||
                    (string)signed["keyId"] != publisherKeyId || !(signed["license"] is JObject))
                {
                    throw new InvalidDataException("The signed object is not a license from the trusted ML-DSA publisher.");
                }

                return signed;
            }
#else
            throw new InvalidOperationException("ML-DSA license verification requires the .NET 10 License Server build.");
#endif
        }

        internal static JObject Parse(string text)
        {
            using (var json = new StringReader(text))
            using (var reader = new JsonTextReader(json) { DateParseHandling = DateParseHandling.None })
            {
                var value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new JsonReaderException("Unexpected content after the signed object.");
                return value;
            }
        }

        internal static void ValidateConfiguration(LicenseServerConfiguration config)
        {
            if (config == null || !config.OfflineMode || config.CacheLength <= 0 ||
                config.Port < 1 || config.Port > 65535 || config.LogRetentionDays < 0 ||
                config.ReassignmentCooldownDays < 0 || !string.IsNullOrEmpty(config.PathToConfigFile) ||
                !string.IsNullOrEmpty(config.WebAPILogAccessToken) || !string.IsNullOrEmpty(config.OnlineMlDsaPublisherKey) ||
                string.IsNullOrWhiteSpace(config.MlDsaPublisherId) || config.MlDsaPublisherId.Length > 256)
            {
                throw new InvalidDataException("An offline ML-DSA configuration requires a valid port, file lifetime and publisher ID.");
            }

            if (config.LogRetentionDays == 0) config.LogRetentionDays = null;

            ValidatePublicKey(config.MlDsaPublisherKey);
            if (!config.LocalFloatingServer && !config.AllowLocalNodeLockedActivations)
            {
                if (config.EnableMlDsaResponses || !string.IsNullOrEmpty(config.MlDsaServerPrivateKey) ||
                    !string.IsNullOrEmpty(config.MlDsaServerPublicKey) || !string.IsNullOrEmpty(config.ServerKey) ||
                    !string.IsNullOrEmpty(config.OfflineRsaServerPublicKey) || !string.IsNullOrEmpty(config.RSAPublicKey))
                {
                    throw new InvalidDataException("Offline ML-DSA verification accepts only the publisher's ML-DSA public key.");
                }

                return;
            }

            ValidatePublicKey(config.MlDsaServerPublicKey);
            if (!string.IsNullOrEmpty(config.RSAPublicKey))
                ReadRsaPublicKey(config.RSAPublicKey);
            if (!string.IsNullOrEmpty(config.OfflineRsaServerPublicKey))
                ReadRsaPublicKey(config.OfflineRsaServerPublicKey);
        }

        internal LocalSigningPolicy CreateSigningPolicy(bool requireMlDsa)
        {
            // Verification returns the original publisher response. No local signer is authorized.
            if (VerificationOnly)
                return new LocalSigningPolicy(false, null);

            // RSA is available only when the verified offline configuration explicitly authorizes its key.
            var mlDsaOnly = requireMlDsa || string.IsNullOrEmpty(Configuration.OfflineRsaServerPublicKey);
            var signing = LocalSigningPolicy.FromConfiguration(Configuration, mlDsaOnly);
            ValidateResponseKeys(signing);
            return signing;
        }

        internal void ValidateResponseKeys(LocalSigningPolicy signing)
        {
            if (signing.MlDsaEnabled && !string.Equals(signing.KeyId, PublicKeyId(Configuration.MlDsaServerPublicKey), StringComparison.Ordinal))
                throw new InvalidDataException("The ML-DSA signing key does not match the key authorized by the signed configuration.");

            if (!signing.RsaEnabled) return;
            if (string.IsNullOrWhiteSpace(Configuration.OfflineRsaServerPublicKey))
                throw new InvalidDataException("The configuration must authorize a local RSA response key when RSA responses are enabled.");

            if (string.IsNullOrWhiteSpace(Configuration.ServerKey))
                throw new InvalidDataException("The signed configuration must supply an RSA response private key when RSA responses are enabled.");
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.FromXmlString(Configuration.ServerKey);
                if (rsa.ToXmlString(false) != ReadRsaPublicKey(Configuration.OfflineRsaServerPublicKey))
                    throw new InvalidDataException("The RSA signing key does not match the key authorized by the signed configuration.");

                // Exercise private-key signing because the CSP's PublicOnly property varies by platform.
                rsa.SignData(Encoding.UTF8.GetBytes("Devolens offline RSA startup"), "SHA256");
            }
        }

        private static string ReadRsaPublicKey(string xml)
        {
            var root = XElement.Parse(xml);
            var fields = root.Elements().ToList();
            if (root.Name != "RSAKeyValue" || root.HasAttributes || fields.Count != 2 ||
                fields.Any(field => field.HasElements || field.HasAttributes) ||
                fields.Count(field => field.Name == "Modulus") != 1 || fields.Count(field => field.Name == "Exponent") != 1)
            {
                throw new InvalidDataException("An RSA public key must contain only its modulus and exponent.");
            }

            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.FromXmlString(xml);
                return rsa.ToXmlString(false);
            }
        }

        internal static string Sign(string text, string format, string privatePem)
        {
#if NET10_0_OR_GREATER
            if (!MLDsa.IsSupported)
                throw new InvalidOperationException("The operating system cryptographic provider does not support ML-DSA.");

            using (var key = MLDsa.ImportFromPem(privatePem))
            {
                RequireMlDsa44(key);
                var payload = Encoding.UTF8.GetBytes(text);
                return JsonConvert.SerializeObject(new
                {
                    format,
                    payload = Convert.ToBase64String(payload),
                    signature = Convert.ToBase64String(key.SignData(payload, Encoding.UTF8.GetBytes(format)))
                });
            }
#else
            throw new InvalidOperationException("Offline ML-DSA packages require the .NET 10 License Server build.");
#endif
        }

        private static JObject ReadEnvelope(string text)
        {
            if (text == null || text.Length > LocalLicenseFiles.MaxFileBytes)
                throw new InvalidDataException("A bounded ML-DSA package is required.");

            return Parse(text);
        }

        private static string Verify(JObject envelope, string format, string publicPem)
        {
#if NET10_0_OR_GREATER
            if (string.IsNullOrWhiteSpace(publicPem))
                throw new InvalidDataException("A trusted ML-DSA public key is required.");
            if ((string)envelope["format"] != format)
                throw new InvalidDataException("The signed object is not in the required ML-DSA format.");

            using (var key = ImportPublicKey(publicPem))
            {
                var bytes = Convert.FromBase64String((string)envelope["payload"] ?? "");
                var signature = Convert.FromBase64String((string)envelope["signature"] ?? "");
                if (!key.VerifyData(bytes, signature, Encoding.UTF8.GetBytes(format)))
                    throw new InvalidDataException("The ML-DSA signature could not be verified.");

                return new UTF8Encoding(false, true).GetString(bytes);
            }
#else
            throw new InvalidOperationException("ML-DSA packages require the .NET 10 License Server build.");
#endif
        }

        private static void ValidatePublicKey(string pem)
        {
            PublicKeyId(pem);
        }

        internal static string PublicKeyId(string pem)
        {
#if NET10_0_OR_GREATER
            using (var key = ImportPublicKey(pem))
                return PublicKeyId(key);
#else
            throw new InvalidOperationException("Offline ML-DSA packages require the .NET 10 License Server build.");
#endif
        }

#if NET10_0_OR_GREATER
        private static string PublicKeyId(MLDsa key) =>
            Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();

        internal static MLDsa ImportPublicKey(string pem)
        {
            if (!MLDsa.IsSupported)
                throw new InvalidOperationException("The operating system cryptographic provider does not support ML-DSA.");

            if (!PemEncoding.TryFind(pem.AsSpan(), out var fields) || !pem.AsSpan()[fields.Label].SequenceEqual("PUBLIC KEY".AsSpan()))
                throw new InvalidDataException("A SubjectPublicKeyInfo ML-DSA public key in PEM format is required.");

            var bounds = fields.Location.GetOffsetAndLength(pem.Length);
            if (!string.IsNullOrWhiteSpace(pem.Substring(0, bounds.Offset)) ||
                !string.IsNullOrWhiteSpace(pem.Substring(bounds.Offset + bounds.Length)))
                throw new InvalidDataException("A trusted ML-DSA key must contain exactly one public PEM block.");

            var key = MLDsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pem[fields.Base64Data]));
            if (key.Algorithm == MLDsaAlgorithm.MLDsa44) return key;
            key.Dispose();
            throw new InvalidDataException("Offline packages require an ML-DSA-44 key.");
        }

        private static void RequireMlDsa44(MLDsa key)
        {
            if (key.Algorithm != MLDsaAlgorithm.MLDsa44)
                throw new InvalidDataException("Offline packages require an ML-DSA-44 key.");
        }
#endif

        internal static bool TryRunIssuer(string[] args)
        {
            var command = args.Length == 0 ? "" : args[0];
            if (command != "--sign-offline-config" && command != "--sign-offline-license") return false;

            try
            {
                if (args.Length != 4)
                    throw new ArgumentException("Supply an input JSON file, a signing private key PEM file, and a new output file.");

                var isConfiguration = command == "--sign-offline-config";
                var text = File.ReadAllText(args[1]);
                if (isConfiguration) ValidateConfiguration(Parse(text).ToObject<LicenseServerConfiguration>());
                else Helpers.ReadOfflineLicenseClaims(text, cacheDays: null);

                var envelope = Sign(text, isConfiguration ? ConfigFormat : LicenseFormat, File.ReadAllText(args[2]));
                if (envelope.Length > LocalLicenseFiles.MaxFileBytes)
                    throw new InvalidDataException("The signed package exceeds the 8 MiB server limit.");

                using (var output = new StreamWriter(new FileStream(args[3], FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
                    output.Write(envelope);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is CryptographicException ||
                ex is JsonException || ex is ArgumentException || ex is FormatException || ex is InvalidOperationException ||
                ex is InvalidDataException || ex is System.Xml.XmlException)
            {
                Console.Error.WriteLine("Could not issue the offline package: " + ex.Message);
                Environment.ExitCode = 1;
            }

            return true;
        }
    }
}
