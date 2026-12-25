/**
 * Copyright (c) 2019 - 2023 Cryptolens AB
 * To use the license server, a separate subscription is needed. 
 * Pricing information can be found on the following page: https://cryptolens.io/products/license-server/
 * */

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using System.Net;
using System.Threading;
using System.IO;
using System.Web;
using System.Net.Sockets;

using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

using SKM.V3;
using SKM.V3.Models;

using System.ServiceProcess;

using System.Net.Http;

namespace LicenseServer
{
    class Program
    {
        internal static string DisplayVersion { get; } = GetDisplayVersion();

        private static string GetDisplayVersion()
        {
            var assembly = typeof(Program).Assembly;
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "LicenseServerReleaseVersion");
            var releaseVersion = metadata?.Value ?? assembly.GetName().Version.ToString();

            var candidate = Regex.Match(releaseVersion, @"^(?<version>\d+\.\d+\.\d+)-rc\.(?<number>\d+)\.(?<date>\d{4}-\d{2}-\d{2})$");
            if (!candidate.Success)
                return $"v{releaseVersion}";

            var version = Version.Parse(candidate.Groups["version"].Value);
            var display = version.ToString(version.Build == 0 ? 2 : 3);
            return $"v{display} ({candidate.Groups["date"].Value}, release candidate {candidate.Groups["number"].Value})";
        }

        public const string ServiceName = "license-server";

        public class Service : ServiceBase
        {
            public string[] args;
            public Service(string[] args)
            {
                ServiceName = Program.ServiceName;

                if (!System.Diagnostics.EventLog.SourceExists("MySource"))
                {
                    System.Diagnostics.EventLog.CreateEventSource(
                        "MySource", "MyNewLog");
                }
                this.args = args;
            }

            protected override void OnStart(string[] args)
            {
                //Program.Start(args);
                Program.Initialization(this.args, runAsService: true, x=> EventLog.WriteEntry(x), 
                    x => EventLog.WriteEntry(x, System.Diagnostics.EventLogEntryType.Error));
            }

            protected override void OnStop()
            {
                //Program.Stop();
                EventLog.WriteEntry("Closed.");
            }
        }


        static HttpListener httpListener = new HttpListener();
        public static int port = 8080;
        public static Dictionary<LAKey, LAResult> licenseCache = new Dictionary<LAKey, LAResult>();
        internal static readonly Dictionary<string, string> LicenseFileErrors = new Dictionary<string, string>();
        public static ConcurrentDictionary<LAKey, string> keysToUpdate = new ConcurrentDictionary<LAKey, string>();
        internal static FloatingLeaseStore FloatingLeases { get; private set; }
        internal static NodeLockedAssignments NamedAssignments { get; private set; }
        internal static LocalLicenseFiles LocalFiles { get; private set; }
        internal static ActivityLog Activity { get; private set; }

        internal static LAResult FindLoadedLicense(LAKeyGeneral identity)
        {
            var key = new LAKey { ProductId = identity.ProductId, Key = identity.Key, SignMethod = 1 };
            licenseCache.TryGetValue(key, out var signed);
            key.SignMethod = 0;
            licenseCache.TryGetValue(key, out var legacy);
            if (signed == null || (legacy != null && legacy.SignDate > signed.SignDate)) return legacy;
            return signed;
        }
        public static int cacheLength = 0;
        public static bool attemptToRefresh = true;
        public static bool localFloatingServer = true;
        public static string RSAServerKey = "";
        internal static int MlDsaPublisherCacheDays { get; private set; }
        internal static OfflinePackage OfflineTrust { get; private set; }
        internal static bool EnforceOffline { get; private set; }
        internal static bool LocalOnly => EnforceOffline || OfflineTrust != null;
        internal static string CacheLengthLabel => LocalOnly ? "Maximum License File Age" : "Cache Length";
        internal static OnlinePublisherTrust OnlineTrust { get; private set; }
        internal static OnlinePublisherTrust RsaProxy { get; private set; }
        internal static bool MlDsaOnlyOnline { get; private set; }
        internal static LocalSigningPolicy LocalSigning { get; private set; } = new LocalSigningPolicy(true, null);
        public static string RSAPublicKey = "";
        public static string pathToCacheFolder = "";

        public static DateTimeOffset? ConfigurationExpires = null;
        internal static DateTimeOffset? OfflineFeatureEventsUntil { get; private set; }

        // A configuration can be generated on https://app.cryptolens.io/extensions/licenseserver
        // See https://github.com/Cryptolens/license-server/blob/master/docs/deployment.md#configuration-precedence
        public static string ConfigurationFromCryptolens = "";
        static void Main(string[] args)
        {
            if (OfflinePackage.TryRunIssuer(args)) return;

            if (Environment.OSVersion.Platform == PlatformID.Win32NT && !Environment.UserInteractive)
            {
                using (var service = new Service(args))
                {
                    ServiceBase.Run(service);
                }
            }
            else
            {
                Program.Initialization(args);
            }

        }

        public static void Initialization(string[] args, bool runAsService = false, Action<string> writeMessage = null, Action<string> writeError = null)
        {
            LicenseFileErrors.Clear();
            var activationSources = new HashSet<string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            Console.WriteLine($"Devolens License Server {DisplayVersion}\n");

            var environmentConfig = Environment.GetEnvironmentVariable("cryptolens_configurationstring");

            var arguments = Helpers.ProcessCommandLineArgs(args, WriteMessage);
            var configurationSource = "Server defaults";
            DateTimeOffset? signedConfigurationExpiry = null;
            int? logRetentionDays = null;
            OfflineFeatureEventsUntil = null;
            LicenseServerConfiguration signedConfiguration = null;
            LicenseServerConfiguration namedPolicy = null;
            int signedCacheLength = 0;

            if (args.LastOrDefault() == "-config-file")
            {
                FailStartup("Provide the path to the signed configuration after -config-file.");
                return;
            }

            var hasConfigFile = arguments.TryGetValue("config-file", out var configPath);
            var hasConfigArgument = arguments.TryGetValue("config", out var configArgument);
            var useEnvironmentConfig = !hasConfigFile && string.IsNullOrEmpty(ConfigurationFromCryptolens) &&
                !string.IsNullOrEmpty(environmentConfig);
            bool strictMlDsa;
            bool requireOnlineMlDsaConfig;
            bool requireMlDsaOnlyOnlineConfig;
            OfflineTrust = null;
            EnforceOffline = false;
            OnlineTrust = null;
            RsaProxy = null;
            MlDsaOnlyOnline = false;
            LocalFiles = null;
            try
            {
                strictMlDsa = LocalSigningPolicy.ReadSetting(OfflinePackage.StrictSetting, false);
                requireOnlineMlDsaConfig = LocalSigningPolicy.ReadSetting(OfflinePackage.RequireOnlineConfigSetting, false);
                requireMlDsaOnlyOnlineConfig = LocalSigningPolicy.ReadSetting(OfflinePackage.RequireMlDsaOnlyOnlineConfigSetting, false);
                if (strictMlDsa && (requireOnlineMlDsaConfig || requireMlDsaOnlyOnlineConfig))
                    throw new InvalidOperationException("Strict offline ML-DSA and required online ML-DSA configuration cannot be enabled together.");
            }
            catch (InvalidOperationException ex)
            {
                FailStartup(ex.Message);
                return;
            }

            var requireSignedConfig = hasConfigFile || useEnvironmentConfig || strictMlDsa ||
                requireOnlineMlDsaConfig || requireMlDsaOnlyOnlineConfig;
            if (requireSignedConfig || !string.IsNullOrEmpty(ConfigurationFromCryptolens) || runAsService || hasConfigArgument)
            {
                var configString = ConfigurationFromCryptolens;
                if (hasConfigFile)
                {
                    configurationSource = "Signed configuration file";
                    try
                    {
                        configString = File.ReadAllText(configPath).Trim();
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
                    {
                        FailStartup($"Could not read the signed configuration file: {ex.Message}");
                        return;
                    }
                }
                else if (string.IsNullOrEmpty(configString))
                {
                    configString = useEnvironmentConfig ? environmentConfig : configArgument;
                    configurationSource = useEnvironmentConfig ? "Environment variable (cryptolens_configurationstring)" : "Command line (-config)";
                }
                else
                {
                    configurationSource = "Embedded configuration";
                }

                LicenseServerConfiguration config;
                var mlDsaEnvelope = OfflinePackage.UnwrapConfigurationEnvelope(configString);
                if (requireMlDsaOnlyOnlineConfig || mlDsaEnvelope != null)
                {
                    try
                    {
                        config = OfflinePackage.ReadPinnedConfiguration(mlDsaEnvelope,
                            strictMlDsa, requireOnlineMlDsaConfig, out var offlineTrust, requireMlDsaOnlyOnlineConfig);
                        OfflineTrust = offlineTrust;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                        ex is FormatException || ex is InvalidOperationException || ex is System.Security.Cryptography.CryptographicException ||
                        ex is Newtonsoft.Json.JsonException || ex is InvalidDataException || ex is System.Xml.XmlException)
                    {
                        FailStartup("Could not verify the ML-DSA configuration: " + ex.Message);
                        return;
                    }
                }
                else
                {
                    if (strictMlDsa)
                    {
                        FailStartup("Strict ML-DSA requires an ML-DSA-signed offline configuration.");
                        return;
                    }

                    if (requireOnlineMlDsaConfig)
                    {
                        FailStartup("This server requires an ML-DSA-signed online configuration.");
                        return;
                    }

                    config = Helpers.ReadConfiguration(configString, Constants.RSAPubKey);
                }
                if (requireSignedConfig && config == null)
                {
                    var source = hasConfigFile ? "The signed configuration file" : "The configuration in cryptolens_configurationstring";
                    FailStartup($"{source} is empty, invalid, or has an invalid signature. Use the complete configuration string from the License Server page in Devolens.");
                    return;
                }

                if (config == null)
                {
                    WriteMessage($"Configuration data could not be read. Attempting to read environment variables.");

                    if(runAsService)
                    {
                        writeError($"Configuration data could not be read. Attempting to read environment variables.");
                    }

                    config = Helpers.ReadFromEnvironmentVariables(null);
                    configurationSource = "Environment variables";
                }
                else
                {
                    signedConfiguration = config;
                    EnforceOffline = config.EnforceOffline;
                    MlDsaOnlyOnline = config.MlDsaOnlyOnline;
                    signedConfigurationExpiry = config.ValidUntil;
                    logRetentionDays = config.LogRetentionDays;
                    if (config.AllowOfflineFeatureEvents) OfflineFeatureEventsUntil = config.ValidUntil;
                    signedCacheLength = config.CacheLength;
                    if (config.AllowLocalNodeLockedActivations)
                    {
                        namedPolicy = config;
                    }
                    if (config.PathToConfigFile == "USE_ENVIRONMENT_VARIABLES")
                    {
                        WriteMessage("Attempting to read environment variables.");
                        if (runAsService)
                        {
                            writeMessage("Attempting to read environment variables.");
                        }
                        config = Helpers.ReadFromEnvironmentVariables(config);
                        configurationSource += " (environment overrides enabled)";
                    }
                }

                if (config.ValidUntil < DateTimeOffset.UtcNow)
                {
                    const string expired = "The signed configuration has expired. Generate a new configuration on the License Server page in Devolens.";
                    if (requireSignedConfig)
                    {
                        FailStartup(expired);
                        return;
                    }

                    WriteMessage(expired);
                    if (runAsService)
                    {
                        writeError(expired);
                    }
                    return;
                }

                cacheLength = config.CacheLength;
                if (LocalOnly && cacheLength <= 0)
                {
                    FailStartup("Offline license files require a maximum age of at least one day.");
                    return;
                }

                var ageSetting = $"{CacheLengthLabel} (days) set to {cacheLength}";
                WriteMessage(ageSetting);

                if (runAsService)
                {
                    writeMessage(ageSetting);
                }

                port = config.Port;
                WriteMessage($"Port set to {port}");

                if (runAsService)
                {
                    writeMessage($"Port set to {port}");
                }

                // A signed offline-only export stays local even with environment overrides.
                attemptToRefresh = !LocalOnly && !config.OfflineMode;
                WriteMessage($"Offline mode is set to {!attemptToRefresh}");

                if (runAsService)
                {
                    writeMessage($"Offline mode is set to {!attemptToRefresh}");
                }

                localFloatingServer = config.LocalFloatingServer;
                WriteMessage($"Local floating license server is set to {localFloatingServer}");

                if (runAsService)
                {
                    writeMessage($"Local floating license server is set to {localFloatingServer}");
                }

                RSAServerKey = config.ServerKey;
                RSAPublicKey = config.RSAPublicKey;

                pathToCacheFolder = config.PathToCacheFolder;

                if (config.ActivationFiles != null)
                {
                    foreach (var file in config.ActivationFiles)
                    {
                        string result = Helpers.LoadLicenseFromPath(licenseCache, keysToUpdate, file, WriteMessage, LicenseFileErrors, activationSources) ? "Processed" : "Error";
                        WriteMessage($"Path '{file}' {result}");
                        if (runAsService)
                        {
                            writeError($"Path '{file}' {result}");
                        }
                    }
                }

                ConfigurationExpires = config.ValidUntil;

                if (!string.IsNullOrWhiteSpace(config.PathToConfigFile) && config.PathToConfigFile != "USE_ENVIRONMENT_VARIABLES")
                {
                    try 
                    {
                        var configData = Newtonsoft.Json.JsonConvert.DeserializeObject<Config>(System.IO.File.ReadAllText(config.PathToConfigFile));

                        if (configData.Port != 0)
                        {
                            port = configData.Port;
                            configurationSource += " (port from settings file)";
                            WriteMessage($"Port changed to {port}.");
                            if (runAsService)
                            {
                                writeMessage($"Port changed to {port}.");
                            }
                        }

                        if(configData.ActivationFiles != null)
                        {
                            foreach (var file in configData.ActivationFiles)
                            {
                                string result = Helpers.LoadLicenseFromPath(licenseCache, keysToUpdate, file, WriteMessage, LicenseFileErrors, activationSources) ? "Processed" : "Error";
                                WriteMessage($"Path '{file}' {result}");
                                if (runAsService)
                                {
                                    writeMessage($"Path '{file}' {result}");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteMessage($"Config file {config.PathToConfigFile} could not be read. Detailed error message {ex.Message}");
                        if (runAsService)
                        {
                            writeError($"Config file {config.PathToConfigFile} could not be read. Detailed error message {ex.Message}");
                        }
                    }
                }
            }
            else
            {
                try
                {
                    var config = Newtonsoft.Json.JsonConvert.DeserializeObject<Config>(System.IO.File.ReadAllText((Path.Combine(Directory.GetCurrentDirectory(), "config.json"))));

                    WriteMessage("Loading settings from config.json.");

                    if (config != null)
                    {
                        configurationSource = "Local settings file (config.json)";
                        cacheLength = config.CacheLength;
                        WriteMessage($"Cache length set to {cacheLength}");
                        port = config.Port;
                        WriteMessage($"Port set to {port}");
                        attemptToRefresh = !config.OfflineMode;
                        WriteMessage($"Offline mode is set to {!attemptToRefresh}");

                        localFloatingServer = config.LocalFloatingServer;
                        WriteMessage($"Local floating license server is set to {localFloatingServer}");

                        foreach (var file in config.ActivationFiles)
                        {
                            string result = Helpers.LoadLicenseFromPath(licenseCache, keysToUpdate, file, WriteMessage, LicenseFileErrors, activationSources) ? "Processed" : "Error";
                            WriteMessage($"Path '{file}' {result}");
                        }
                    }
                }
                catch (Exception ex3)
                {
                    configurationSource = "Command line";
                    if (args.Length == 4)
                    {
                        port = Convert.ToInt32(args[0]);
                        cacheLength = Convert.ToInt32(args[1]);
                        attemptToRefresh = args[2] == "work-offline" ? false : true;

                        var paths = args[3].Split(';');

                        foreach (var path in paths)
                        {
                            string result = Helpers.LoadLicenseFromPath(licenseCache, keysToUpdate, path, WriteMessage, LicenseFileErrors, activationSources) ? "Processed" : "Error";
                            WriteMessage($"Path '{path}' {result}");
                        }
                    }
                    if (args.Length == 3)
                    {
                        port = Convert.ToInt32(args[0]);
                        cacheLength = Convert.ToInt32(args[1]);
                        attemptToRefresh = args[2] == "work-offline" ? false : true;
                    }
                    else if (args.Length == 2)
                    {
                        port = Convert.ToInt32(args[0]);
                        cacheLength = Convert.ToInt32(args[1]);
                    }
                    else if (args.Length == 1)
                    {
                        port = Convert.ToInt32(args[0]);
                    }
                    else
                    {
                        configurationSource = args.Length == 4 ? "Command line and interactive settings" : "Interactive settings";
                        Console.WriteLine("\nPlease enter the port on which the server will run (default is 8080):");

                        try
                        {
                            var portString = Console.ReadLine();

                            if (!string.IsNullOrWhiteSpace(portString))
                            {
                                port = Convert.ToInt32(portString);
                            }
                        }
                        catch (Exception ex)
                        {
                            WriteMessage("The port was incorrect.");
                            Console.ReadLine();
                            return;
                        }

                        Console.WriteLine("\nWould you like to enable caching of license files? If yes, please specify how often a license file should be updated. If you are not sure, keep the default value (default is 0):");

                        try
                        {
                            var cacheLengthString = Console.ReadLine();

                            if (!string.IsNullOrWhiteSpace(cacheLengthString))
                            {
                                cacheLength = Convert.ToInt32(cacheLengthString);
                            }
                        }
                        catch (Exception ex)
                        {
                            WriteMessage("The cache value could not be parsed. The default value will be used.");
                            Console.ReadLine();
                            return;
                        }

                        if (cacheLength > 0)
                        {
                            Console.WriteLine("\nCheck the cache before contacting Devolens? [y/N] (default is N):");

                            if (Console.ReadLine() == "y")
                            {
                                attemptToRefresh = false;
                            }
                        }

                        Console.WriteLine("\nIf you have received a license file from your vendor, you can load it into the license server so that other " +
                            "applications on your network can access it. If you have multiple license files, they can either be separated with a semi-colon ';' or by specifying the folder (by default, no files will be loaded):");

                        var licenseFilePaths = Console.ReadLine();

                        if (string.IsNullOrWhiteSpace(licenseFilePaths))
                        {
                            WriteMessage("No license files were provided.");
                        }
                        else
                        {
                            var paths = licenseFilePaths.Split(';');

                            foreach (var path in paths)
                            {
                                string result = Helpers.LoadLicenseFromPath(licenseCache, keysToUpdate, path, WriteMessage, LicenseFileErrors, activationSources) ? "Processed" : "Error";
                                WriteMessage($"Path '{path}' {result}");
                            }
                        }

                    }
                }
            }

            var proxy = attemptToRefresh && !localFloatingServer && namedPolicy == null;
            try
            {
                LocalSigning = OfflineTrust?.CreateSigningPolicy(strictMlDsa)
                    ?? LocalSigningPolicy.FromConfiguration(signedConfiguration, strictMlDsa);
                MlDsaPublisherCacheDays = Math.Min(cacheLength, signedCacheLength);
                if (proxy && signedConfiguration != null && !string.IsNullOrWhiteSpace(signedConfiguration.RSAPublicKey))
                {
                    RsaProxy = OnlinePublisherTrust.ForRsaProxy(signedConfiguration.RSAPublicKey,
                        Math.Min(cacheLength, signedCacheLength), signedConfiguration.ValidUntil);
                }

                if (!string.IsNullOrEmpty(signedConfiguration?.OnlineMlDsaPublisherKey))
                {
                    if (LocalOnly || !attemptToRefresh || MlDsaPublisherCacheDays < 0)
                        throw new InvalidOperationException("Online ML-DSA checks require online mode and a nonnegative cache length.");

                    if (!proxy && MlDsaPublisherCacheDays == 0)
                        throw new InvalidOperationException("Local licensing requires a cache length of at least one day.");

                    OnlineTrust = new OnlinePublisherTrust(signedConfiguration.OnlineMlDsaPublisherKey,
                        MlDsaPublisherCacheDays, signedConfiguration.ValidUntil);
                }
                if (LocalSigning.MlDsaEnabled && (!signedConfigurationExpiry.HasValue || cacheLength <= 0 ||
                    signedCacheLength <= 0 || (!localFloatingServer && namedPolicy == null)))
                {
                    throw new InvalidOperationException("Local ML-DSA signing requires a signed configuration, a positive cache length and floating licenses or assignments.");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException ||
                ex is System.Security.Cryptography.CryptographicException || ex is ArgumentException ||
                ex is InvalidDataException || ex is System.Xml.XmlException)
            {
                FailStartup("Could not configure license signing: " + ex.Message);
                return;
            }

            var dataDirectory = string.IsNullOrWhiteSpace(pathToCacheFolder)
                ? Directory.GetCurrentDirectory() : Path.GetFullPath(pathToCacheFolder);
            var enableFileManagement = !MlDsaOnlyOnline && signedConfigurationExpiry.HasValue && cacheLength > 0
                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LICENSE_SERVER_ADMIN_PASSWORD"));
            var databasePath = Path.Combine(dataDirectory, "license-service.sqlite");
            var cacheProxyResponses = proxy && (OnlineTrust != null || RsaProxy != null) && cacheLength > 0;
            var needsLicenseStore = cacheProxyResponses || localFloatingServer || namedPolicy != null ||
                LocalOnly || (licenseCache.Count > 0 && cacheLength > 0) ||
                enableFileManagement || File.Exists(databasePath);
            Activity = new ActivityLog(databasePath, logRetentionDays);
            try
            {
                ServerDatabase.PreparePath(dataDirectory);
                Activity.Initialize();
                Activity.PruneExpired(DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is SqliteException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Activity.ReportFailure();
            }

            if (needsLicenseStore)
            {
                try
                {
                    if (OnlineTrust != null && (proxy || MlDsaOnlyOnline))
                        OnlineTrust.EnablePersistence(databasePath, cacheProxyResponses: proxy, pairedProxy: RsaProxy);
                    RsaProxy?.EnablePersistence(databasePath, cacheProxyResponses: true, pairedProxy: OnlineTrust);
                    if (localFloatingServer || namedPolicy != null) FloatingLeases = new FloatingLeaseStore(databasePath, Activity);
                    if (namedPolicy != null)
                    {
                        namedPolicy.CacheLength = Math.Min(signedCacheLength, cacheLength);
                        NamedAssignments = new NodeLockedAssignments(databasePath, namedPolicy, licenseCache.Values, LicenseFileErrors, Activity);
                        WriteMessage("Local named-user and device assignments enabled.");
                    }
                    if (!MlDsaOnlyOnline)
                    {
                        LocalFiles = new LocalLicenseFiles(databasePath, licenseCache, NamedAssignments, RSAPublicKey,
                            Math.Min(cacheLength, signedCacheLength), signedConfigurationExpiry, Activity, activationSources, OfflineTrust);
                    }
                }
                catch (Exception ex)
                {
                    FailStartup($"Could not open the license server database: {ex.GetBaseException().Message}");
                    return;
                }
            }

            // inspired by https://www.codeproject.com/Tips/485182/%2FTips%2F485182%2FCreate-a-local-server-in-Csharp.

            try
            {
                httpListener.Prefixes.Add($"http://+:{port}/");
                httpListener.Start();
                WriteMessage("Starting server...");
                if (runAsService)
                {
                    writeMessage("Starting server...");
                }

            }
            catch (Exception ex)
            {
                if (requireSignedConfig)
                {
                    FailStartup($"Could not listen on port {port}: {ex.Message}");
                    return;
                }
                WriteMessage($"Error: Please make sure that the license server runs as an administrator " +
                    $"and that there is no other application that is listening to port {port}.\n\n" +
                    $"Detailed error shown below: {ex.StackTrace.ToString()}");
                if (runAsService)
                {
                    writeError($"Error: Please make sure that the license server runs as an administrator " +
                    $"and that there is no other application that is listening to port {port}.\n\n" +
                    $"Detailed error shown below: {ex.StackTrace.ToString()}");
                }
                Console.ReadLine();
                return;
            }
            WriteMessage("Server started.");
            if (runAsService)
            {
                writeMessage("Server started.");
            }

            try
            {
                WriteMessage($"Server address is: {GetLocalIPAddress()}:{port}");
                if (runAsService)
                {
                    writeMessage($"Server address is: {GetLocalIPAddress()}:{port}");
                }
            }
            catch (Exception ex)
            {
                WriteMessage("Could not get the IP of the license server.");
                if (runAsService)
                {
                    writeError("Could not get the IP of the license server.");
                }

            }

            // Only RSA responses use the legacy disk cache.
            if (cacheLength > 0 && !LocalOnly && !MlDsaOnlyOnline && RsaProxy == null)
            {
                WriteMessage(Helpers.LoadFromLocalCache(licenseCache, WriteMessage, pathToCacheFolder));
                try
                {
                    var cached = licenseCache.Values.Where(f => f.ActivationFileName == null && f.PublisherVerified)
                        .GroupBy(f => new LAKeyGeneral { ProductId = f.LicenseKey.ProductId, Key = f.LicenseKey.Key })
                        .Select(group => group.OrderByDescending(f => f.SignDate).First()).ToList();
                    if (cached.Count > 0)
                    {
                        using (var connection = Activity.Open())
                        using (var transaction = connection.BeginTransaction(deferred: false))
                        {
                            foreach (var file in cached)
                                UsageCounters.Seed(transaction, new LAKeyGeneral { ProductId = file.LicenseKey.ProductId, Key = file.LicenseKey.Key }, file);
                            transaction.Commit();
                        }
                    }
                }
                catch (SqliteException) { Activity.ReportFailure(); }

                var tm = new System.Timers.Timer(3000);
                tm.Elapsed += Tm_Elapsed;
                tm.AutoReset = true;
                tm.Enabled = true;
            }

            var activityLog = Activity;
            Thread responseThread = new Thread(() =>
            {
                var cleanupInterval = TimeSpan.FromHours(1);
                using (var retentionTimer = logRetentionDays > 0
                    ? new Timer(_ => activityLog.PruneExpired(DateTimeOffset.UtcNow), null, cleanupInterval, cleanupInterval)
                    : null)
                {
                    ResponseThread(configurationSource, signedConfigurationExpiry, logRetentionDays);
                }
            });
            responseThread.Start(); // start the response thread

            void FailStartup(string message)
            {
                Console.Error.WriteLine(message);
                Environment.ExitCode = 1;

                if (runAsService)
                {
                    writeError?.Invoke(message);
                    // OnStart must fail for the Windows Service Control Manager to report a stopped service.
                    throw new InvalidOperationException(message);
                }
            }
        }

        private static void Tm_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            Helpers.UpdateLocalCache(keysToUpdate, pathToCacheFolder);
        }

        internal static void ServeApiRequest(HttpListenerContext context, Uri upstream, ref ActivityEvent activity)
        {
            var request = context.Request;
            WriteMessage(request.Url.AbsolutePath);
            var method = Helpers.GetAPIMethod(request.Url.AbsolutePath);
            var body = Helpers.ReadToByteArray(request.InputStream);
            var featureRequest = method == APIMethod.RegisterEvent || method == APIMethod.RegisterEvents;
            NameValueCollection form = null;
            if (featureRequest)
            {
                form = FeatureEvents.ReadFields(body, request.ContentType);
                activity = ActivityEvent.Request(method, form ?? new NameValueCollection());
            }
            else if (method == APIMethod.Deactivate && (OnlineTrust != null || RsaProxy != null) && !localFloatingServer &&
                NamedAssignments == null && string.Equals(request.ContentType?.Split(';')[0].Trim(),
                    "application/json", StringComparison.OrdinalIgnoreCase))
            {
                activity = ActivityEvent.ProxyDeactivation(body);
            }
            else if (method != APIMethod.Unknown)
            {
                form = HttpUtility.ParseQueryString(System.Text.Encoding.UTF8.GetString(body));
                activity = ActivityEvent.Request(method, form);
            }

            if (request.HttpMethod == "GET")
            {
                Helpers.ReturnResponse(Helpers.ErrorResponse("GET requests are not supported in this version of the license server."), context, activity);
                return;
            }

            if (featureRequest && !attemptToRefresh)
            {
                var response = request.HttpMethod == "POST"
                    ? FeatureEvents.Register(Activity, activity, form, method == APIMethod.RegisterEvents, OfflineFeatureEventsUntil)
                    : Helpers.ErrorResponse("Submit feature events using POST.");
                Helpers.ReturnResponse(response, context, activity);
                return;
            }

            if (MlDsaOnlyOnline && method == APIMethod.Unknown)
            {
                Helpers.ReturnResponse(Helpers.ErrorResponse("This API method is unavailable in ML-DSA-only online mode."), context, activity);
                return;
            }

            var target = new UriBuilder(upstream) { Path = request.Url.AbsolutePath,
                Query = request.Url.GetComponents(UriComponents.Query, UriFormat.UriEscaped) };
            var destination = Helpers.CreateUpstreamRequest(upstream, target.Uri);
            destination.ContentType = request.ContentType;
            destination.Method = request.HttpMethod;
            destination.UserAgent = request.UserAgent;

            if (method == APIMethod.GetKey || method == APIMethod.Activate)
            {
                try
                {
                    var message = Helpers.ProcessActivateRequest(body, licenseCache, cacheLength, destination, context,
                        keysToUpdate, attemptToRefresh, localFloatingServer, FloatingLeases, method, activity);
                    if (message != null) WriteMessage(message);
                }
                catch (System.Security.Cryptography.CryptographicException) when (form?.Get("LicenseFormat") == LocalSigningPolicy.Format)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                    Helpers.ReturnResponse(Helpers.ErrorResponse("The license could not be signed with ML-DSA. Retry the request."), context);
                }
            }
            else if (method == APIMethod.Deactivate && (localFloatingServer || NamedAssignments != null))
            {
                var message = Helpers.ProcessDeactivateRequest(body, destination, context, method, FloatingLeases, activity);
                if (message != null) WriteMessage(message);
            }
            else if (activity?.IsCounterRequest == true && !attemptToRefresh)
            {
                var response = UsageCounters.Execute(Activity, activity, form, activity.File, NamedAssignments,
                    LocalFiles, cacheLength, ConfigurationExpires);
                Helpers.ReturnResponse(response, context, activity);
            }
            else if (LocalOnly)
            {
                var error = method == APIMethod.Deactivate
                    ? "Offline verification cannot deactivate devices. Local assignments and floating licenses are disabled."
                    : "This API method is unavailable in the signed offline configuration.";
                Helpers.ReturnResponse(Helpers.ErrorResponse(error), context, activity);
            }
            else
            {
                Helpers.ForwardRequest(body, destination, context, activity);
            }
        }

        static void ResponseThread(string configurationSource, DateTimeOffset? signedConfigurationExpiry, int? logRetentionDays)
        {
            while (true)
            {
                HttpListenerContext context = httpListener.GetContext(); // get a context
                ActivityEvent activity = null;
                bool exporting = false;
                try
                {
                    if (context.Request.Url.AbsolutePath == ServerPages.ExportPath || context.Request.Url.AbsolutePath == ServerPages.FeatureExportPath)
                    {
                        exporting = ServerPages.BeginActivityExport(context, Activity);
                    }
                    else if (context.Request.Url.AbsolutePath == ServerPages.AssignmentPath)
                    {
                        ServerPages.ManageAssignment(context, NamedAssignments, localFloatingServer ? FloatingLeases : null);
                    }
                    else if (context.Request.Url.AbsolutePath == ServerPages.ImportPath || context.Request.Url.AbsolutePath == ServerPages.RemovePath)
                    {
                        ServerPages.ManageLicenseFile(context, LocalFiles);
                    }
                    else if (context.Request.Url.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    {
                        ServeApiRequest(context, new Uri("https://api.cryptolens.io"), ref activity);
                    }
                    else if (!ServerPages.TryServeAsset(context))
                    {
                        ServerPages.Serve(context, configurationSource, signedConfigurationExpiry, logRetentionDays);
                        WriteMessage("Web dashboard served successfully.");
                    }
                }
                catch (SqliteException ex)
                {
                    Activity?.ReportFailure();
                    if (activity != null && !activity.Recorded)
                    {
                        activity.After = activity.Before;
                        activity.LeaseExpiry = null;
                        activity.ReleasedOverdraft = null;
                        activity.EventName = null;
                        Activity?.TryRecord(activity, KeyLogStates.Error);
                    }
                    WriteMessage($"License database error: {ex.Message}");
                    const string message = "The license database is unavailable. Retry the request.";
                    context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                    if (context.Request.Url.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    {
                        Helpers.ReturnResponse(Newtonsoft.Json.JsonConvert.SerializeObject(new BasicResult { Result = ResultType.Error, Message = message }), context);
                    }
                    else
                    {
                        ServerPages.WriteHtmlPage(context.Response, "Statistics", "<p>" + message + "</p>");
                    }
                }
                catch(Exception ex)
                {
                    WriteMessage(ex?.Message + "\n" + ex?.InnerException?.ToString() + "\n" + ex?.StackTrace);
                }
                finally
                {
                    if (activity != null && !activity.Recorded) Activity?.TryRecord(activity, KeyLogStates.Unknown);
                    if (!exporting) context.Response.Close();
                }
            }
        }

        private static void WriteMessage(string message)
        {
            var time = DateTime.UtcNow;
            Console.WriteLine($"[{time.ToShortDateString()} {time.ToShortTimeString()}] {message}");
        }


        private static string GetLocalIPAddress()
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    return ip.ToString();
                }
            }
            throw new Exception("No network adapters with an IPv4 address in the system!");
        }
    }
}
