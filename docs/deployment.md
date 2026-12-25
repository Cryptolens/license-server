<a name="deploy-and-upgrade-the-license-server"></a>

# Deploy the License Server

[Quick start](../README.md#quick-start) · [Docker](../container/README.md) · [Build from source](build.md)

## Choose a package

Extract the complete [release archive](https://github.com/Cryptolens/license-server/releases) for your operating system and CPU. Run the server from the extracted directory. The self-contained packages include the .NET runtime. For ML-DSA, use .NET 10 and [check the provider requirements](ml-dsa.md#requirements).

The server listens on HTTP. Allow clients to reach the configured port on the internal network. Use localhost for administration or put HTTPS in front of the server for remote administration. On Linux, port `8080` works without `sudo`.

## Using environment variables

Use **Copy configuration string** on the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer). Both v2.13 and v2.14 read this value from `cryptolens_configurationstring`. Leave out `-config-file` when you use the environment variable.

If you've already set the variable, run `.\LicenseServer.exe` in elevated PowerShell or `./LicenseServer` in a Linux or macOS shell. For a framework-dependent build, install its matching runtime and use `dotnet LicenseServer.dll`.

Otherwise, open a terminal in the extracted folder and use the command for your platform. It sets the variable for this session. A service or container needs the variable in its own environment.

### Windows (elevated PowerShell)

Run this block first. When PowerShell prompts you, click **Copy configuration string** in the dashboard, then press Enter in PowerShell. The command reads the string from the clipboard.

```powershell
& {
    Read-Host 'Copy the configuration string, then press Enter'
    $value = Get-Clipboard -Raw
    if ([string]::IsNullOrWhiteSpace($value)) { throw 'Copy the configuration string first.' }
    $env:cryptolens_configurationstring = $value.Trim()
    .\LicenseServer.exe
}
```

### Linux or macOS (Bash)

Run this command, paste the configuration string at the prompt and press Enter. The input stays hidden.

```bash
IFS= read -rs -n 131072 -p 'Paste the configuration string, then press Enter: ' cryptolens_configurationstring &&
    echo && [[ -n "$cryptolens_configurationstring" ]] &&
    export cryptolens_configurationstring && ./LicenseServer
```

## How long can the proxy use a cached response?

The proxy checks with Devolens first. Under **Advanced settings**, set **Cache length (days)** to the maximum age of a signed response the proxy can reuse during an outage. With a three-day limit, a response signed two days ago has one day left. Enter `0` to require an online check every time.

If your .NET client passes `signatureExpirationInterval` to `HasValidSignature`, keep the cache length at or below that interval. Otherwise the client may reject a response that the proxy still considers current.

With a dashboard configuration, RC4 saves signed RSA and ML-DSA responses in `license-service.sqlite`. It stores `GetKey` separately from each device's `Activate` response. The access token, URL and form data must match the original request. The proxy can reuse a previous activation for the same device even if the license has no device limit. New activations and floating license renewals require a connection.

For offline licensing, set [Maximum license file age (days)](offline.md#prepare-the-site) instead.

## Signed configuration file

On v2.14 or later, you can use the downloaded file when transferring the configuration to an offline site or running a service. On v2.13, use the [environment variable](#using-environment-variables) or keep your existing `-config` argument.

1. Choose **Generate Configuration** and expand **Configuration file and installation instructions**.
2. Select **Download configuration file**. Save `license-server-config.txt` where only the service account and its administrators can read it. Keep it out of source control.
3. Leave `cryptolens_configurationstring` unset. Pass the file to the server using one of these commands, adjusting the path as needed.

**Windows · elevated PowerShell**

```powershell
.\LicenseServer.exe -config-file "C:\Devolens\license-server-config.txt"
```

**Linux or macOS**

```sh
./LicenseServer -config-file /path/to/license-server-config.txt
```

For offline use, [choose how to load the licenses](offline.md#prepare-the-site). To upload files on **Licenses**, set `LICENSE_SERVER_ADMIN_PASSWORD` before startup. To load files automatically, set **Activation File Folder** in the dashboard before generating the configuration. Create the specified folder before launching the server.

## Running the license server as a service

Use absolute paths for the server, configuration, activation folder and data folder. Give the service account read access to the configuration and activation files, and write access to the data folder. For web uploads on v2.14 or later, set `LICENSE_SERVER_ADMIN_PASSWORD` in the service environment. If the service is already installed, update its configuration and restart it. Register a new service only once.

### With an environment variable (v2.13 and later)

Set `cryptolens_configurationstring` in the environment available to the Windows service. Use the complete string from the dashboard. Setting `$env:cryptolens_configurationstring` in a PowerShell window only affects that session and the processes it starts.

For a new installation in `C:\Devolens`, run these commands in elevated PowerShell.

```powershell
sc.exe create license-server binPath= "C:\Devolens\LicenseServer.exe" start= auto
sc.exe start license-server
```

### With a signed file (v2.14 and later)

Save the [configuration file](#signed-configuration-file) beside the executable and leave `cryptolens_configurationstring` unset. Use this command pair for a new service.

```powershell
sc.exe create license-server binPath= "C:\Devolens\LicenseServer.exe -config-file C:\Devolens\license-server-config.txt" start= auto
sc.exe start license-server
```

### Existing Windows services

If your service already passes the configuration string with `-config`, you can keep that argument on v2.13 and v2.14. Leave `cryptolens_configurationstring` unset so the service uses the argument. Custom builds with an embedded configuration can keep using `ConfigurationFromCryptolens`.

Check the service status with `sc.exe queryex license-server`. Use `sc.exe stop license-server` to stop it and `sc.exe delete license-server` to remove it.

Check the Windows Event Log for the listening address and startup errors. For help, contact [help@devolens.com](mailto:help@devolens.com).

## Allowing ports (Windows only)

If Windows Firewall blocks connections from client computers, allow inbound TCP traffic on the port in your signed configuration. The default is `8080`.

1. Open `wf.msc` on the server and choose **Inbound Rules** → **New Rule**.
2. Select **Port**, then **TCP** and **Specific local ports**. Enter the configured port.
3. Choose **Allow the connection** and select the network profiles used by your clients.
4. Name the rule and finish the wizard. In the rule’s **Scope** settings, restrict remote addresses to the client networks that need access.

## Existing installations

If you're upgrading from v2.13, follow the [migration guide](upgrading.md) before switching servers. To stay on v2.13, select **2.13 Stable** in the dashboard. For offline use, load the signed RSA files from the activation folder. Version 2.13 can still contact Devolens when a license is missing.

### Data folder

Under **Advanced settings**, set **Data folder** to a writable directory on the server. Leave it blank to use the working directory. For a Windows service, use an absolute path. With the supplied Docker Compose setup, leave it blank so the database stays in the `license-data` volume.

This was **Cache File Folder** in v2.13. The configuration property is still `PathToCacheFolder`. The data folder contains `license-service.sqlite`, which stores uploaded licenses, assignments, floating leases, counter balances, logs and cached responses. Use the [cache length](#how-long-can-the-proxy-use-a-cached-response) and [log retention](usage.md#retaining-local-logs) settings to control how long the server keeps responses and logs.

### Configuration precedence

For a native server, the first applicable source wins.

1. An explicit `-config-file` path (v2.14 and later).
2. A nonempty `ConfigurationFromCryptolens` value in an existing custom build.
3. The `cryptolens_configurationstring` environment variable.
4. The `-config` argument containing the whole configuration string.

The standard [Compose entrypoint](../container/entrypoint.sh) runs without arguments. When `cryptolens_configurationstring` is set and nonempty, it uses that variable. Otherwise it supplies the mounted file with `-config-file`. To switch back to the file, unset the variable and run `docker compose up -d` again.

Older deployments can keep `-config`. Prefer the environment or file for new installations because a literal string on the command line can appear in process listings and shell history.

### Keep your existing RSA response key

When generating an **RSA** or **RSA and ML-DSA** configuration, the dashboard may show **Import Existing RSA Response Key**. Paste the public RSA XML from a client that already verifies this License Server's responses. Leave **Generate New RSA Public Key** off and select **Generate Configuration** again. If the keys match, the dashboard keeps the existing response key so clients can continue verifying responses with the same public key. If verification fails or you cannot find the client key, keep using the current configuration and contact Devolens support.

### Loading settings from a config file

Older interactive installations can use `config.json` in the working directory when no signed configuration is supplied. This is a separate JSON format. A signed configuration already specifies the license server's keys and policy.

```json
{
    "Port": 8080,
    "CacheLength": 365,
    "OfflineMode": true,
    "ActivationFiles": ["C:\\Devolens\\licensefiles"]
}
```

`ActivationFiles` accepts a file or a directory. For a directory, the server loads all files with the `.skm` extension.

### Environment overrides for existing configurations

To override individual settings, enter `USE_ENVIRONMENT_VARIABLES` in **Advanced settings → Additional settings file** (previously **Path To Config File**). Leave this field blank to pass the complete signed string through `cryptolens_configurationstring`. ML-DSA-signed configurations don't allow external overrides.

You can also enter a path to a separate JSON file in this field. The server reads `Port` and adds the paths in `ActivationFiles`. Keep the downloaded `license-server-config.txt` separate from this JSON file.

| Variable | Value |
| --- | --- |
| `cryptolens_offlinemode` | In legacy configurations, `true` checks the cache first and `false` requests an online refresh. A new RC4 offline configuration always stays offline. |
| `cryptolens_port` | TCP port for the server. |
| `cryptolens_activationfilefolder` | Path to the activation file folder. |
| `cryptolens_cachelength` | Maximum age in days for cached responses or imported files. For the proxy cache and new offline configurations, this can shorten the signed limit. Offline files require at least one day. |
| `cryptolens_pathtoconfigfile` | JSON settings file with a port or additional activation paths. |
| `cryptolens_cachefolder` | [Data folder](#data-folder) for the SQLite database and legacy cache. |

### Positional arguments

These examples are for older interactive deployments. Keep the existing paths if the site already uses these commands. For new installations, use the signed dashboard configuration. The four-argument command can still prompt for interactive settings.

```powershell
.\LicenseServer.exe 8080 10
.\LicenseServer.exe 8080 10 work-offline
.\LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads"
.\LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads;C:\temp\file.skm"
```

The first two values are the port and cache length in days. Keep multiple paths in a single quoted argument separated by semicolons. For the dashboard equivalents, start with the [ten-day online cache](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False&CacheLength=10&Port=8080) or [offline checks for previously activated devices](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=True&LocalFloatingServer=False&CacheLength=10&Port=8080).
