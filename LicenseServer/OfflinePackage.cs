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
        internal const string LicenseFormat = "MLDsaOfflineLicenseV1";
        internal const string RootFileSetting = "LICENSE_SERVER_ML_DSA_CONFIG_ROOT_FILE";
        internal const string StrictSetting = "LICENSE_SERVER_REQUIRE_ML_DSA";
        internal const string RsaKeyFileSetting = "LICENSE_SERVER_OFFLINE_RSA_KEY_FILE";

        // Public keys used for verification come from an installation trust anchor or an already verified configuration.
        internal LicenseServerConfiguration Configuration { get; private set; }

        internal static bool IsEnvelope(string text)
        {
            return text != null && text.TrimStart().StartsWith("{", StringComparison.Ordinal);
        }

        internal static OfflinePackage ReadConfiguration(string envelope, string rootPem)
        {
            var json = Verify(envelope, ConfigFormat, rootPem);
            var configuration = Parse(json).ToObject<LicenseServerConfiguration>();
            ValidateConfiguration(configuration);
            return new OfflinePackage { Configuration = configuration };
        }

        internal string ReadEntitlement(string envelope)
        {
            return Verify(envelope, LicenseFormat, Configuration.MlDsaPublisherKey);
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
                (!config.LocalFloatingServer && !config.AllowLocalNodeLockedActivations) ||
                config.Port < 1 || config.Port > 65535 || config.LogRetentionDays < 0 ||
                config.ReassignmentCooldownDays < 0 || !string.IsNullOrEmpty(config.PathToConfigFile) ||
                !string.IsNullOrEmpty(config.ServerKey) || !string.IsNullOrEmpty(config.WebAPILogAccessToken) ||
                string.IsNullOrWhiteSpace(config.MlDsaPublisherId) || config.MlDsaPublisherId.Length > 256)
            {
                throw new InvalidDataException("An ML-DSA configuration must authorize offline assignments and include a valid port, cache lifetime and publisher ID.");
            }

            ValidatePublicKey(config.MlDsaPublisherKey);
            ValidatePublicKey(config.MlDsaServerPublicKey);
            if (!string.IsNullOrEmpty(config.RSAPublicKey))
                ReadRsaPublicKey(config.RSAPublicKey);
            if (!string.IsNullOrEmpty(config.OfflineRsaServerPublicKey))
                ReadRsaPublicKey(config.OfflineRsaServerPublicKey);

            if (config.LogRetentionDays == 0) config.LogRetentionDays = null;
        }

        internal void BindLocalKeys(LocalSigningPolicy signing)
        {
            if (signing.MlDsaEnabled && !string.Equals(signing.KeyId, PublicKeyId(Configuration.MlDsaServerPublicKey), StringComparison.Ordinal))
                throw new InvalidDataException("The ML-DSA signing key does not match the key authorized by the signed configuration.");

            if (!signing.RsaEnabled) return;
            if (string.IsNullOrWhiteSpace(Configuration.OfflineRsaServerPublicKey))
                throw new InvalidDataException("The configuration must authorize a local RSA response key when RSA responses are enabled.");

            var keyPath = Environment.GetEnvironmentVariable(RsaKeyFileSetting);
            if (string.IsNullOrWhiteSpace(keyPath))
                throw new InvalidDataException(RsaKeyFileSetting + " must point to the legacy RSA private key XML.");

            var privateKey = File.ReadAllText(keyPath);
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.FromXmlString(privateKey);
                if (rsa.ToXmlString(false) != ReadRsaPublicKey(Configuration.OfflineRsaServerPublicKey))
                    throw new InvalidDataException("The RSA signing key does not match the key authorized by the signed configuration.");

                // Exercise private-key signing because the CSP's PublicOnly property varies by platform.
                rsa.SignData(Encoding.UTF8.GetBytes("Devolens offline RSA startup"), "SHA256");
            }

            Configuration.ServerKey = privateKey;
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

        private static string Verify(string text, string format, string publicPem)
        {
#if NET10_0_OR_GREATER
            if (text == null || text.Length > LocalLicenseFiles.MaxFileBytes || string.IsNullOrWhiteSpace(publicPem))
                throw new InvalidDataException("A valid bounded ML-DSA package and a trusted public key are required.");

            var envelope = Parse(text);
            if ((string)envelope["format"] != format)
                throw new InvalidDataException("The signed object is not in the required offline format.");

            using (var key = ImportPublicKey(publicPem))
            {
                var bytes = Convert.FromBase64String((string)envelope["payload"] ?? "");
                var signature = Convert.FromBase64String((string)envelope["signature"] ?? "");
                if (!key.VerifyData(bytes, signature, Encoding.UTF8.GetBytes(format)))
                    throw new InvalidDataException("The offline ML-DSA signature could not be verified.");

                return new UTF8Encoding(false, true).GetString(bytes);
            }
#else
            throw new InvalidOperationException("Offline ML-DSA packages require the .NET 10 License Server build.");
#endif
        }

        private static void ValidatePublicKey(string pem)
        {
            PublicKeyId(pem);
        }

        private static string PublicKeyId(string pem)
        {
#if NET10_0_OR_GREATER
            using (var key = ImportPublicKey(pem))
                return Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
#else
            throw new InvalidOperationException("Offline ML-DSA packages require the .NET 10 License Server build.");
#endif
        }

#if NET10_0_OR_GREATER
        private static MLDsa ImportPublicKey(string pem)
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
