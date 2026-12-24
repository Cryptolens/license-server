# Deploy and upgrade the License Server

[Quick start](../README.md#quick-start) · [Docker](../container/README.md) · [Build from source](build.md)

## Choose a package

Extract the complete [release archive](https://github.com/Cryptolens/license-server/releases) for your operating system and CPU. Run the server from the extracted directory. The self-contained packages include the .NET runtime. For ML-DSA, use .NET 10 and [check the provider requirements](ml-dsa.md#requirements).

The server listens on HTTP. Allow clients to reach the configured port on the internal network. Use localhost for administration or put HTTPS in front of the server for remote administration. On Linux, port `8080` works without `sudo`.

## Using environment variables

Set `cryptolens_configurationstring` to the **complete configuration string** from the [dashboard](https://app.cryptolens.io/Extensions/LicenseServer). For the interactive PowerShell and Bash commands, see [Start the server](../README.md#start-the-server). For unattended launches, set the variable for the service or container. A variable in an interactive shell only reaches programs started from that shell.

If your deployment already sets the variable, start the executable without extra arguments. Use `.\LicenseServer.exe` in elevated PowerShell or `./LicenseServer` in a Linux or macOS shell. For a framework-dependent build, install its matching runtime and use `dotnet LicenseServer.dll`.

## Signed configuration file

When transferring the configuration to an offline site or running a service, you can use the downloaded file instead of the environment variable.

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

For offline use, [prepare the activation files](offline.md) as well. If a folder is configured, create it before launching. The server checks configured paths even if there are no licenses to import.

## Running the license server as a service

Use absolute paths for the server, configuration, activation folder and cache folder. Give the service account read access to the configuration and activation files, and write access to the cache folder. In elevated PowerShell, register and start the service.

```powershell
sc.exe create license-server binPath= "C:\Devolens\LicenseServer.exe -config-file C:\Devolens\license-server-config.txt" start= auto
sc.exe start license-server
```

Check the service status with `sc.exe queryex license-server`. Use `sc.exe stop license-server` to stop it and `sc.exe delete license-server` to remove it.

Check the Windows Event Log for the listening address and startup errors. For help, contact [support@cryptolens.io](mailto:support@cryptolens.io).

## Allowing ports (Windows only)

If Windows Firewall blocks connections from client computers, allow inbound TCP traffic on the port in your signed configuration. The default is `8080`.

1. Open `wf.msc` on the server and choose **Inbound Rules** → **New Rule**.
2. Select **Port**, then **TCP** and **Specific local ports**. Enter the configured port.
3. Choose **Allow the connection** and select the network profiles used by your clients.
4. Name the rule and finish the wizard. In the rule’s **Scope** settings, restrict remote addresses to the client networks that need access.

## Existing installations

The 1.x server handles request forwarding. The following configuration options describe 2.x. For an existing RSA deployment, keep using its working launch method and preserve the signed configuration and local data when changing versions.

### Configuration precedence

For a native server, the first applicable source wins.

1. An explicit `-config-file` path.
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

Only configurations that allow external settings can use these options. To opt in, set **Path To Config File** to `USE_ENVIRONMENT_VARIABLES` when generating the configuration. This setting is unnecessary for passing the complete signed string. ML-DSA-signed configurations require **Path To Config File** to stay empty.

| Variable | Value |
| --- | --- |
| `cryptolens_offlinemode` | `true` for offline operation or `false` for online refresh. |
| `cryptolens_port` | TCP port for the server. |
| `cryptolens_activationfilefolder` | Path to the activation file folder. |
| `cryptolens_cachelength` | Lifetime in days for the response cache or maximum age of an imported file. |
| `cryptolens_pathtoconfigfile` | JSON settings file with a port or additional activation paths. |
| `cryptolens_cachefolder` | Directory for persistent state. |

### Positional arguments

These examples are for older interactive deployments. Keep the existing paths if the site already uses these commands. On RC3, prefer a signed configuration. In particular, the four-argument path can still prompt for interactive settings.

```powershell
.\LicenseServer.exe 8080 10
.\LicenseServer.exe 8080 10 work-offline
.\LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads"
.\LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads;C:\temp\file.skm"
```

The first two values are the port and cache length in days. Keep multiple paths in a single quoted argument separated by semicolons. For the dashboard equivalents, start with the [ten-day online cache](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False&CacheLength=10&Port=8080) or [offline configuration without local seat management](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=True&LocalFloatingServer=False&CacheLength=10&Port=8080).
