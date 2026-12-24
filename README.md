<a name="license-server"></a>

# Devolens License Server for On-Premises and Air-Gapped Networks

<a name="idea"></a>

Your app can check licenses on your customer's network even when the computers running it have no internet access. If one machine can reach [Devolens](https://devolens.com/) (formerly Cryptolens), it can forward requests for everyone. If the whole network is offline, the server can check licenses from files you bring to the site.

We recommend using the configuration from the [Devolens dashboard](https://app.cryptolens.io/Extensions/LicenseServer). You can [run the server directly](#start-the-server), [install it as a Windows service](docs/deployment.md#running-the-license-server-as-a-service) or [run it in Docker](container/README.md).

![Client machines connecting to Devolens through a local License Server](example.png)

License Server requires a [separate subscription](https://devolens.com/capability-guides/devolens-license-server).

<a name="getting-started"></a>

## Quick start

<a name="supported-licensing-models"></a>
<a name="generate-the-configuration"></a>

### Choose a setup

Open [License Server](https://app.cryptolens.io/Extensions/LicenseServer) in your dashboard and choose the option that fits your customer's requirements.

| What you want to do | Choose in the dashboard |
| --- | --- |
| Check licenses online through one server | **Online reverse proxy** |
| Limit how many people can use the app at once | **Offline floating licenses** |
| Assign licenses to people or devices on the local server | **Offline named users or node-locked devices** |
| Combine modes, manage licenses online or check existing activations | **Advanced configuration** |

Choose the signing mode your app uses, then click **Generate Configuration**. If you have both RSA and [ML-DSA](docs/ml-dsa.md#requirements) clients, choose **RSA and ML-DSA**.

- On the server, set the [`cryptolens_configurationstring` environment variable](docs/deployment.md#using-environment-variables) to the value you get from **Copy configuration string**. You can also [download the same configuration as a file](docs/deployment.md#signed-configuration-file).
- In your app, use the **public key** shown beside the configuration to verify license responses.

Keep the configuration private. It can contain signing keys. Only the server administrator needs it.

<a name="using-the-pre-built-license-server"></a>
<a name="starting-the-server"></a>
<a name="using-environment-variables"></a>
<a name="docker"></a>
<a name="running-the-license-server-as-a-service"></a>
<a name="running-as-a-windows-service"></a>
<a name="running-on-linux-and-mac"></a>

### Start the server

For offline use, [choose how to load your licenses](#offline-setup). If you plan to upload them through **Licenses** (v2.14 or later), set `LICENSE_SERVER_ADMIN_PASSWORD` in the server, service or Compose environment before startup.

- **Run the server directly.** Extract the [.NET 10 package](https://github.com/Cryptolens/license-server/releases). [Set `cryptolens_configurationstring` in PowerShell or Bash](docs/deployment.md#using-environment-variables), then run `.\LicenseServer.exe` in elevated PowerShell or `./LicenseServer` on Linux or macOS.
- **Run as a Windows service.** [Configure and register the service](docs/deployment.md#running-the-license-server-as-a-service). A service won't inherit your PowerShell session's variables.
- **Run it in Docker.** Follow the [Docker Compose guide](container/README.md) to build the image or load it from an offline bundle, then run `docker compose up -d`.

Open [http://localhost:8080](http://localhost:8080) on the server to check that it's running. If you chose a different port in **Advanced settings**, use that port here and in your app.

### Connect to the server

Suppose the server's IP address is `192.168.0.2`. In the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet), set `LicenseServerUrl` to `http://192.168.0.2:8080` on your `Key.Activate` or `Key.GetKey` request. Use `localhost` only if the app runs on the server itself.

For a working C# example, expand **Configuration file and installation instructions** in the dashboard. Fill in your product ID, license key, server address, public key and any required token. Run the example and look for **Activation verified.**

<a name="common-use-cases"></a>

## Common scenarios

<a name="enable-caching-of-licenses"></a>

### Online reverse proxy

Only the server needs access to `api.cryptolens.io` over HTTPS on port 443. There's no activation file to download. Keep using your Devolens access token and publisher public key.

The proxy checks with Devolens first. If the connection drops, it can [reuse a recent response](docs/deployment.md#how-long-can-the-proxy-use-a-cached-response) for a license it has already checked.

<a name="customers-who-are-permanently-offline"></a>
<a name="import-and-remove-license-files"></a>

### Offline setup

In **Products**, open **Manage activations** next to each license. [Choose the file format for your signing mode](docs/offline.md#prepare-the-site), then click **Download file only**. You can load the signed `.skm` file in either of two ways.

- **Upload through the web interface (recommended for v2.14 and later).** Set `LICENSE_SERVER_ADMIN_PASSWORD` before startup. On the local server, open **Licenses → Import License File**, choose the file, enter the administrator password and click **Import**. [Uploads](docs/offline.md#import-and-remove-license-files) survive restarts.
- **Load from a folder.** For automated deployments or v2.13, place the files in the configured activation folder before startup. The default is `licensefiles/` in the server's working directory. With Docker Compose, use `site/licenses/` beside `compose.yaml`. To update a license loaded this way, replace the file there and restart the server.

Create any configured activation folder before startup. It can stay empty if you use uploads.

<a name="floating-licenses-offline"></a>
<a name="named-users-and-node-locked-devices-offline"></a>

Say a team of ten has three licenses. With [floating licenses](docs/offline.md#floating-licenses-offline), any three people can use the app at once. With [named licenses](docs/offline.md#named-users-and-node-locked-devices-offline), the same three people have access until you reassign the licenses.

Already activated the devices in Devolens? Choose **Advanced configuration**, **Offline** and **RSA**. Turn off both options under **Local licensing** to check only the devices listed in the imported files.

<a name="usage-based-licensing-offline"></a>
<a name="resetting-a-license-counter"></a>
<a name="recording-feature-events-offline"></a>
<a name="exporting-activity"></a>
<a name="retaining-local-logs"></a>

<a name="daily-build-limits"></a>

### Usage-based licensing and quotas

Use [counters](docs/usage.md) to track usage, deduct prepaid credits or set a quota, such as [five builds per day](docs/usage.md#resetting-a-license-counter). This works offline too.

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

## Advanced configuration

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

**Already using v2.13?** Keep your RSA configuration, client public key and [startup method](docs/deployment.md#existing-installations). **Copy configuration string** gives you the value previously called **Configuration Data**. You can still use `cryptolens_configurationstring`, `-config` or `ConfigurationFromCryptolens`.

Upgrade before enabling named assignments, offline feature events, log retention or ML-DSA. v2.13 can read an RSA configuration and silently ignore newer options.

### Upgrading from v2.13

1. Back up your configuration, activation files, cache and `usage` folder. [Keep the RSA response key](docs/deployment.md#keep-your-existing-rsa-response-key) trusted by your existing clients.
2. If you use floating licenses, stop v2.13 and let [outstanding leases expire](docs/offline.md#floating-licenses-offline) before starting v2.14. v2.13 kept leases in memory.
3. If you track usage, reconcile the old logs before switching. [SQLite counters](docs/usage.md) start from their opening values. The server doesn't import the old `usage` folder.
4. Give the server write access to its data directory and test an existing client. If you're also switching to ML-DSA only, [check how to move assignments](docs/ml-dsa.md#moving-existing-assignments-to-ml-dsa-only-online).
