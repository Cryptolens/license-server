# Devolens License Server for On-Premises and Air-Gapped Networks

[Devolens](https://devolens.com/) (formerly Cryptolens) lets applications check licenses through one server on the customer's network. Workstations only need to reach that server. The server can forward requests to Devolens or work entirely offline.

![Client machines connecting to Devolens through a local License Server](example.png)

License Server requires a [separate subscription](https://devolens.com/capability-guides/devolens-license-server).

[Quick start](#quick-start) · [Common scenarios](#common-scenarios) · [Advanced configuration](#advanced-configuration) · [Existing installations](#existing-installations)

<a name="supported-licensing-models"></a>

## Choose a setup

| Customer requirement | Choose in the [dashboard](https://app.cryptolens.io/Extensions/LicenseServer) | Where seats are managed |
| --- | --- | --- |
| Route checks through one connected machine | **Online reverse proxy** | Devolens |
| Share a pool of concurrent seats on a disconnected network | **Offline floating licenses** | The local server grants temporary leases |
| Assign seats to specific people or machines without internet access | **Offline named users or devices** | The site administrator assigns IDs |
| Combine seat types or manage seats locally while online | **Advanced configuration** | Choose each seat type separately |

<a name="getting-started"></a>

## Quick start

For a first test with **v2.14 RC3**, use the online reverse proxy and an existing RSA client. If the server has no internet connection, follow the [offline preparation steps](#offline-setup) before starting it.

### Generate the configuration

1. Open [License Server](https://app.cryptolens.io/Extensions/LicenseServer) in the Devolens dashboard. Select your setup and signing mode. Choose **RSA** for RSA clients, **RSA and ML-DSA** for both formats, or **ML-DSA only** for ML-DSA clients.
2. Keep the defaults or open **Advanced settings** to change the port, configuration expiry, cache length or maximum license file age. Select **Generate Configuration**.
3. Use **Copy configuration string** for the server. Copy the matching **public key** for your application separately.

**Keep the configuration private.** It can contain signing keys. Give it only to server administrators and keep it out of source control. The application needs the public key.

<a name="using-the-pre-built-license-server"></a>
<a name="starting-the-server"></a>
<a name="using-environment-variables"></a>

### Start the server

Download the [.NET 10 release package](https://github.com/Cryptolens/license-server/releases) for your operating system and CPU. Extract the entire archive and open a terminal in that folder. For ML-DSA, [check native support](docs/ml-dsa.md#requirements) or use the [Linux container](container/README.md).

Set the server environment variable `cryptolens_configurationstring` to the complete signed string. If your deployment already supplies it, run `.\LicenseServer.exe` on Windows or `./LicenseServer` on Linux or macOS. Omit `-config-file`.

For an interactive test, run **one** of the commands below. They set the variable in the current terminal session. For an unattended installation, supply the variable through your deployment's secret settings or [use a signed file](docs/deployment.md#signed-configuration-file).

**Windows · elevated PowerShell**

Run this block first. At the prompt, choose **Copy configuration string** in the dashboard and press Enter in PowerShell. PowerShell reads the value from the clipboard.

```powershell
& {
    Read-Host 'Copy the configuration string, then press Enter'
    $value = Get-Clipboard -Raw
    if ([string]::IsNullOrWhiteSpace($value)) { throw 'Copy the configuration string first.' }
    $env:cryptolens_configurationstring = $value.Trim()
    .\LicenseServer.exe
}
```

**Linux or macOS · Bash**

Run this command in Bash. At the prompt, choose **Copy configuration string**, paste the value and press Enter. The input stays hidden.

```bash
IFS= read -rs -n 131072 -p 'Paste the configuration string, then press Enter: ' cryptolens_configurationstring &&
    echo && [[ -n "$cryptolens_configurationstring" ]] &&
    export cryptolens_configurationstring && ./LicenseServer
```

Open [http://localhost:8080](http://localhost:8080) on the server host. If you changed the port, use that port here and in the client. Check the mode on **Overview**. For offline use, confirm the imported key appears under **Licenses**.

### Connect to the server

In the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet), set `LicenseServerUrl` on the request you pass to `Key.Activate` or `Key.GetKey`. For example, a workstation could use `http://192.168.0.2:8080`. Use `localhost` only when the application and server run on the same machine.

Open **Configuration file and installation instructions** in the dashboard for the C# example for your setup. Replace the sample product ID, license key, server address and public key. For the online proxy, use an access token with **Activate** permission and your **publisher public key**. For locally managed seats, verify the response with the **server response public key**. Run the example with a valid test license and look for **Activation verified.**

<a name="common-use-cases"></a>

## Common scenarios

<a name="enable-caching-of-licenses"></a>

### Online reverse proxy

Allow the server to reach `api.cryptolens.io` over HTTPS on port 443. Clients connect to the local server. No activation file is needed.

The proxy contacts Devolens first. During an outage it can reuse eligible RSA responses within **Cache length (days)**. For RSA-only forwarding without caching, enter `0`. If your client passes `signatureExpirationInterval` to `HasValidSignature`, keep the cache lifetime at or below that interval so it can accept cached signatures.

In RC3, ML-DSA needs a positive value even though forwarded ML-DSA requests always require connectivity. [Locally managed ML-DSA seats](docs/ml-dsa.md#refreshing-hosted-ml-dsa-licenses) support temporary outages.

<a name="customers-who-are-permanently-offline"></a>
<a name="import-and-remove-license-files"></a>

### Offline setup

Transfer the signed server configuration and a signed activation file (`.skm`) for each license. The server configuration controls the installation. Each activation file supplies the terms of one license.

In **Products → Manage activations**, choose **RSA Other languages** for RSA or mixed clients. For ML-DSA only, the account owner selects **ML-DSA-44**. Then select **Download file only**. Put the files in `licensefiles/` under the server's working directory before starting, or [import them through Licenses](docs/offline.md#import-and-remove-license-files).

<a name="floating-licenses-offline"></a>
<a name="named-users-and-node-locked-devices-offline"></a>

- **Shared workstations.** With three [floating seats](docs/offline.md#floating-licenses-offline), three of ten workstations can use the application at once. Renew leases while in use and release them on exit.
- **Dedicated devices.** Set `LICENSE_SERVER_ADMIN_PASSWORD` before startup. On **Licenses**, [assign a user or device ID](docs/offline.md#named-users-and-node-locked-devices-offline). The client sends that exact ID as `MachineCode`.

<a name="usage-based-licensing-offline"></a>
<a name="resetting-a-license-counter"></a>
<a name="recording-feature-events-offline"></a>
<a name="exporting-activity"></a>
<a name="retaining-local-logs"></a>

### Daily build limits

Give the team [five CI runs per day](docs/usage.md#resetting-a-license-counter). Deduct a credit before starting a run. [Record completion events](docs/usage.md#recording-feature-events-offline) separately, then [export activity](docs/usage.md#exporting-activity) for reporting.

<a name="additional-features"></a>

## Advanced configuration

<a name="docker"></a>
<a name="running-the-license-server-as-a-service"></a>
<a name="running-as-a-windows-service"></a>
<a name="running-on-linux-and-mac"></a>
<a name="allowing-ports-windows-only"></a>

- [Docker Compose and air-gapped bundles](container/README.md)
- [Signed configuration files](docs/deployment.md#signed-configuration-file), [Windows services](docs/deployment.md#running-the-license-server-as-a-service) and [firewall settings](docs/deployment.md#allowing-ports-windows-only)
- [Offline imports, assignments and lease management](docs/offline.md)
- [Usage counters, activity exports and log retention](docs/usage.md)

<a name="ml-dsa-license-responses"></a>
<a name="refreshing-hosted-ml-dsa-licenses"></a>
<a name="issuing-and-running-offline-ml-dsa-packages"></a>
<a name="custom-test-issuers"></a>

- [ML-DSA signing, online refresh and offline packages](docs/ml-dsa.md)
- [Custom test issuers](docs/test-issuers.md)

<a name="building-the-server-yourself"></a>
<a name="install-net"></a>
<a name="configuring-the-server"></a>
<a name="building-and-running-the-server"></a>
<a name="packaging-self-contained-builds"></a>
<a name="building-the-combined-binarieszip"></a>

- [Build from source](docs/build.md), [package release archives](docs/build.md#packaging-self-contained-builds) or [create the combined binaries.zip](docs/build.md#building-the-combined-binarieszip)

<a name="alternative-ways-to-configure-the-server"></a>
<a name="loading-settings-from-a-config-file"></a>
<a name="providing-the-configuration-string-as-command-line-argument"></a>
<a name="keep-your-existing-rsa-response-key"></a>

## Existing installations

You can keep your current startup method. **Copy configuration string** supplies the value previously called **Configuration Data**. **Configuration file and installation instructions** includes a download of the same signed value. Use one source. For older command lines, embedded configurations or `config.json`, see [configuration precedence and legacy options](docs/deployment.md#existing-installations).

Before upgrading, keep a backup of the current configuration and data directory. [Preserve the RSA response key](docs/deployment.md#keep-your-existing-rsa-response-key) so existing clients can still verify responses. Review the [ML-DSA migration steps](docs/ml-dsa.md#moving-named-seats-to-ml-dsa-only-online) before switching a named-seat installation.
