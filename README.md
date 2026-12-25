<a name="license-server"></a>

# Devolens License Server for On-Premises and Air-Gapped Networks

<a name="idea"></a>

The [Devolens](https://devolens.com/) License Server lets your software verify licenses on a customer's network. Client devices connect to the local server. If the server has internet access, it can forward requests to Devolens (formerly Cryptolens). On an air-gapped network, it checks licenses against signed files you import.

Start with the configuration from the [Devolens dashboard](https://app.cryptolens.io/Extensions/LicenseServer). You can [run the server directly](#start-the-server), [install it as a Windows service](docs/deployment.md#running-the-license-server-as-a-service) or [run it in Docker](container/README.md).

Already running v2.13? See [what's new in v2.14 and how to upgrade](docs/upgrading.md).

![Client machines connecting to Devolens through a local License Server](example.png)

License Server requires a [separate subscription](https://devolens.com/capability-guides/devolens-license-server).

<a name="getting-started"></a>

## Quick start

<a name="supported-licensing-models"></a>
<a name="generate-the-configuration"></a>
<a name="choose-a-setup"></a>

### Choose a template

Open [License Server](https://app.cryptolens.io/Extensions/LicenseServer?serverVersion=2.14) in your dashboard, select **2.14 RC** and choose a template.

| What you want to do | Choose in the dashboard |
| --- | --- |
| Forward license checks to Devolens through one server | **Online reverse proxy** |
| Verify existing activations against a signed RSA or ML-DSA license file | **Offline verification only** |
| Limit the number of concurrent users | **Offline floating licenses** |
| Assign licenses to individual users or devices | **Offline named users or node-locked devices** |
| Offer floating licenses alongside individual assignments | **Offline floating licenses, named users and node-locked devices** |

Every offline template supports [usage-based licensing](docs/usage.md#usage-based-licensing-offline). You can track usage, deduct prepaid credits or enforce recurring quotas.

You can adjust any template under **Advanced settings**. For example, to manage floating licenses on a server with internet access, select **Offline floating licenses** and change **Connectivity** to **Online**. The dashboard shows **Custom setup** when your settings differ from the templates.

Choose the signing mode your application supports. For **Offline verification only**, select **RSA** or **ML-DSA only** to match the license file. The other templates also support **RSA and ML-DSA** for networks with both types of clients.

If you want the server to load files at startup, set **Activation File Folder** under **Advanced settings**. Leave it blank for web uploads. Select **Generate Configuration**.

- **Server configuration.** Select **Copy configuration string** and set the [`cryptolens_configurationstring` environment variable](docs/deployment.md#using-environment-variables) on the server. You can also [download the configuration as a file](docs/deployment.md#signed-configuration-file).
- **Public key.** Use the publisher's public key to verify licenses signed by Devolens. For responses signed locally, use the server's response public key. Switching between mixed and ML-DSA-only signing offline changes the [ML-DSA response key](docs/ml-dsa.md#choose-the-client-key).

Keep the configuration private. It can contain signing keys. Only the server administrator needs the complete configuration.

<a name="using-the-pre-built-license-server"></a>
<a name="starting-the-server"></a>
<a name="using-environment-variables"></a>
<a name="docker"></a>
<a name="running-the-license-server-as-a-service"></a>
<a name="running-as-a-windows-service"></a>
<a name="running-on-linux-and-mac"></a>

### Start the server

For offline use, [choose how to load your licenses](#offline-setup). To upload files through **Licenses** (v2.14 or later), set `LICENSE_SERVER_ADMIN_PASSWORD` in the server, service or Compose environment before startup.

- **Run the server directly.** Extract the [.NET 10 package](https://github.com/Cryptolens/license-server/releases). [Set `cryptolens_configurationstring` in PowerShell or Bash](docs/deployment.md#using-environment-variables), then run `.\LicenseServer.exe` in elevated PowerShell or `./LicenseServer` on Linux or macOS.
- **Run as a Windows service.** [Configure and register the service](docs/deployment.md#running-the-license-server-as-a-service). Set the environment variable for the service. It won't inherit variables from your PowerShell session.
- **Run in Docker.** Follow the [Docker Compose guide](container/README.md) to build the image or load it from an offline bundle, then run `docker compose up -d`.

Open [http://localhost:8080](http://localhost:8080) on the server to confirm it's running. If you changed the port in **Advanced settings**, use that port here and in the client configuration.

### Connect to the server

For example, if the server runs at `192.168.0.2`, set `LicenseServerUrl` to `http://192.168.0.2:8080` on your `Key.Activate` or `Key.GetKey` request in the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet). Use `localhost` only when the client and server run on the same computer.

For a working C# example, expand **Configuration file and installation instructions** in the dashboard. Enter your product ID, license key, server address, public key and any required access token. Run the example and look for **Activation verified.**

<a name="common-use-cases"></a>

## Common scenarios

<a name="enable-caching-of-licenses"></a>

### Online reverse proxy

Only the local server needs access to `api.cryptolens.io` over HTTPS on port 443. Clients continue to use your Devolens access token and publisher public key. The proxy requires no activation file.

The proxy checks with Devolens first. During an outage, it can [reuse a recent signed response](docs/deployment.md#how-long-can-the-proxy-use-a-cached-response) for the same request. RC4 stores `Activate` and `GetKey` responses separately for both RSA and ML-DSA. New activations and floating license renewals require a connection.

<a name="customers-who-are-permanently-offline"></a>
<a name="import-and-remove-license-files"></a>

### Offline setup

In **Products**, open **Manage activations** next to each license. [Choose the file format for your signing mode](docs/offline.md#prepare-the-site), then click **Download file only**. Choose how to load the signed `.skm` file.

- **Upload a file (v2.14 or later).** Set `LICENSE_SERVER_ADMIN_PASSWORD` before startup. On the local server, open **Licenses → Import License File**, choose the file, enter the administrator password and click **Import**. The server keeps [uploaded files](docs/offline.md#import-and-remove-license-files) across restarts.
- **Load from a folder.** Put the files in the folder you set in **Activation File Folder**. For Docker Compose, set it to `licensefiles` and put the files in `site/licenses/` beside `compose.yaml`. Restart the server after replacing a file.

Create the folder before startup if you specified one. Existing configurations keep their folder setting. The v2.13 offline default is `licensefiles/` in the working directory.

<a name="floating-licenses-offline"></a>
<a name="named-users-and-node-locked-devices-offline"></a>

A team of ten has three licenses. With [floating licenses](docs/offline.md#floating-licenses-offline), any three team members can use the software at the same time. With [named licenses](docs/offline.md#named-users-and-node-locked-devices-offline), three specific people have access until you reassign the licenses.

If you enable both models, the limits are independent. A limit of 3 allows up to 3 concurrent floating users and 3 assigned users or devices.

If you already activated the devices in Devolens, choose **Offline verification only**. For activation requests, the server checks the machine code against the imported file. Your application verifies the original signed license with the publisher's public key. This mode cannot assign licenses or issue floating licenses.

For [ML-DSA verification](docs/ml-dsa.md#issuing-and-running-offline-ml-dsa-packages), use the .NET 10 build of **v2.14 RC4** or later. Import a standard signed **ML-DSA-44** activation file.

With an **Offline** configuration generated in **2.14 RC**, the server checks licenses locally and returns an error if a license is missing. [Older RSA configurations](docs/upgrading.md#start-the-new-server) can still contact Devolens.

<a name="usage-based-licensing-offline"></a>
<a name="resetting-a-license-counter"></a>
<a name="recording-feature-events-offline"></a>
<a name="exporting-activity"></a>
<a name="retaining-local-logs"></a>

<a name="daily-build-limits"></a>

### Usage-based licensing and quotas

Use [local counters](docs/usage.md#usage-based-licensing-offline) to share a prepaid balance across a team or give each assigned device its own allowance. For a recurring quota such as [five builds per day](docs/usage.md#resetting-a-license-counter), set a reset rule on the license key.

<a name="additional-features"></a>
<a name="allowing-ports-windows-only"></a>
<a name="ml-dsa-license-responses"></a>
<a name="refreshing-hosted-ml-dsa-licenses"></a>
<a name="issuing-and-running-offline-ml-dsa-packages"></a>
<a name="custom-test-issuers"></a>
<a name="building-the-server-yourself"></a>
<a name="building-the-server"></a>
<a name="install-net"></a>
<a name="configuring-the-server"></a>
<a name="building-and-running-the-server"></a>
<a name="packaging-self-contained-builds"></a>
<a name="building-the-combined-binarieszip"></a>
<a name="advanced-configuration"></a>

## More guides

- [Deployment, caching and firewall settings](docs/deployment.md)
- [Importing licenses and managing assignments](docs/offline.md)
- [Usage counters, activity reports and log retention](docs/usage.md)
- [ML-DSA requirements and setup](docs/ml-dsa.md) and [custom test issuers](docs/test-issuers.md)
- [Building and packaging the server](docs/build.md)

<a name="alternative-ways-to-configure-the-server"></a>
<a name="loading-settings-from-a-config-file"></a>
<a name="providing-the-configuration-string-as-command-line-argument"></a>
<a name="keep-your-existing-rsa-response-key"></a>
<a name="if-you-have-compiled-the-server-yourself"></a>
<a name="if-you-are-using-the-pre-built-binaries"></a>

## Existing installations

<a name="upgrading-from-v213"></a>

If you run v2.13, follow the [migration guide](docs/upgrading.md) before switching to v2.14. It covers your existing configuration, cached licenses, floating leases and usage balances.

For service settings, configuration options and the data folder, see [Deployment](docs/deployment.md#existing-installations).
