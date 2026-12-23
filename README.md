# Devolens License Server for On-Premises and Air-Gapped Networks

[Devolens](https://devolens.com/) (formerly Cryptolens) lets your customers manage software licenses on their own network. Your application connects to a local License Server, so individual workstations do not need internet access.

**Online.** The server can forward activation requests to Devolens and [cache signed responses](#enable-caching-of-licenses) for temporary outages.

**Offline.** For an [air-gapped network](#customers-who-are-permanently-offline), transfer signed activation files to the server. It can manage licenses locally without connecting to Devolens.

## Supported licensing models

- Share [floating seats](#floating-licenses-offline) across a team or [assign licenses to users and devices](#named-users-and-node-locked-devices-offline).
- Use [local counters](#usage-based-licensing-offline) for prepaid credits and [reset allowances](#resetting-a-license-counter) on a schedule.
- [Record feature usage](#recording-feature-events-offline) on the customer’s network and export the events for analysis.

![Client machines connecting to Devolens through a local License Server](example.png)

License Server requires a [separate subscription](https://devolens.com/capability-guides/devolens-license-server).

[Getting started](#getting-started) | [Docker](#docker) | [Pre-built binaries](#using-the-pre-built-license-server) | [Connect a client](#connect-to-the-server) | [Common use cases](#common-use-cases)

## Getting started

For **v2.14 RC3**, start with the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer) in the Devolens dashboard.

1. Choose **Online** or **Offline**. Keep **RSA** for existing RSA clients, choose **RSA and ML-DSA** for both client types, or choose **ML-DSA only** for post-quantum signatures. See [ML-DSA setup](#ml-dsa-license-responses) for the license file and public key to use.
2. Select **Generate Configuration**, then **Download configuration**. Save `license-server-config.txt` where only the server and its administrators can read it. The file can contain private signing keys. Keep it out of source control.
3. Start the server with [Docker](#docker) or the [pre-built binaries](#using-the-pre-built-license-server). Open `http://localhost:8080` on the host if you kept the default port.
4. [Connect a client](#connect-to-the-server) using the server address as seen from the workstation. For an offline site, [import a signed license](#import-and-remove-license-files) before testing activation.

### Docker

We recommend the Linux container for ML-DSA. It includes .NET 10, an ML-DSA-capable OpenSSL provider and the Devolens configuration issuer public key.

In a source checkout, create `container/site/licenses/` and put the downloaded file at `container/site/license-server-config.txt`. Leave `cryptolens_configurationstring` unset so Compose uses the file. For offline use, put activation files in `container/site/licenses/`. Check the [file permissions](container/README.md#site-settings-and-updates), then run these commands from the repository root.

```sh
cd container
docker compose up -d
```

To distribute the server to an air-gapped site, build and sign the offline bundle on a connected machine using the [packaging script](container/package.sh). The [Docker guide](container/README.md) covers local setup, packaging, and testing the bundle before delivery.

### Keep your existing RSA response key

When generating an **RSA** or **RSA and ML-DSA** configuration, the dashboard may show **Import Existing RSA Response Key**. Paste the public RSA XML from a client that already verifies this License Server's responses. Leave **Generate New RSA Public Key** off and select **Generate Configuration** again. If the keys match, the dashboard keeps the existing response key so clients can continue verifying responses with the same public key. If verification fails or you cannot find the client key, keep using the current configuration and contact Devolens support.

### Using the pre-built license server

Download the [release package](https://github.com/Cryptolens/license-server/releases) for your operating system and CPU. For ML-DSA, choose the .NET 10 package and check [native provider support](#ml-dsa-license-responses). Extract the entire archive and pass the path to `license-server-config.txt`.

On Windows, run from an elevated PowerShell.

```powershell
.\LicenseServer.exe -config-file "C:\Devolens\license-server-config.txt"
```

On Linux or macOS, run from the extracted directory.

```sh
./LicenseServer -config-file /path/to/license-server-config.txt
```

You can also supply **Configuration Data** through [a deployment secret](#using-environment-variables).

### Packaging self-contained builds

On every push to `master`, GitHub Actions reads the first entry in [release-versions.json](release-versions.json), runs the tests, and uploads the Linux, Windows, and macOS archives to the workflow run. To set a new release version, insert a new entry at the top with a three-part version and a short description. For a dated release candidate, append `-rc.N.YYYY-MM-DD` to the version. If the version stays the same, CI builds another set for that commit and stores it with that workflow run.

The packages bundle .NET 10 or .NET 6 for x64 and ARM64. The platform appears in the filename as `linux`, `win`, or `osx`. Windows packages use `.zip`. Linux and macOS packages use `.tar.gz` to preserve the executable permissions. Prefer .NET 10 for new deployments. Microsoft no longer services .NET 6.

On a build machine with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Bash, `tar`, and `zip`, run the command for the platform you want to package.

On Windows, build the release archives in WSL using the .NET 10 SDK installed inside WSL. Keep both the checkout and the build output on the WSL Linux filesystem, for example `~/src/license-server` and its `artifacts/` directory. Paths under `/mnt/c` use the Windows filesystem. Packaging from the Linux filesystem preserves the executable permissions needed by the Linux and macOS launchers, including the Linux launchers in `binaries.zip`.

```bash
bash scripts/package-release.sh linux 2.14.0-rc.3.2026-12-16
bash scripts/package-release.sh win 2.14.0-rc.3.2026-12-16
bash scripts/package-release.sh osx 2.14.0-rc.3.2026-12-16
```

Use the actual server release version as the argument. Publish folders and archives go under `artifacts/`. The `scripts/package-linux.sh` command is also available for building Linux packages.

Copy the appropriate archive to the offline host and extract it. Keep the entire folder together. Each package includes its .NET runtime and requires a compatible host operating system. Linux builds require a glibc-based distribution with the [.NET native system dependencies](https://learn.microsoft.com/dotnet/core/install/linux).

On Linux or macOS, run `./LicenseServer -config-file /path/to/signed-configuration` from the extracted folder. On Windows, run `.\LicenseServer.exe -config-file C:\path\to\signed-configuration` from an elevated PowerShell.

Use the existing [offline license setup](#customers-who-are-permanently-offline) with these packages. The [Docker packaging and startup instructions](container/README.md) apply when deploying the container image.


### Building the combined binaries.zip

CI also creates `binaries.zip`. It includes the legacy `net461/`, `net5.0/`, and `net6.0/` folders, plus the four self-contained Linux publish folders for the selected version. Linux users can run `dotnet LicenseServer.dll` from either legacy .NET folder if the matching runtime is installed. To use a bundled runtime, run `./LicenseServer` from the appropriate self-contained folder.

To build the ZIP locally, generate the Linux packages first and then run:

```bash
bash scripts/package-linux.sh 2.14.0-rc.3.2026-12-16
bash scripts/package-binaries.sh 2.14.0-rc.3.2026-12-16
```

### Building the server yourself

You can build the server once and supply a different signed configuration at each site.

#### Install .NET

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) for your operating system and CPU architecture to build and run the current checkout.

#### Configuring the server

Download the signed configuration from the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer). Keep the file outside the source tree and pass its path when you start the server.

#### Building and running the server

From the repository root, build the .NET 10 target and launch the DLL from the output directory.

```sh
dotnet build LicenseServer/LicenseServerCore.csproj --configuration Release -p:TargetFrameworks=net10.0 -p:GeneratePackageOnBuild=false
cd LicenseServer/bin/Release/net10.0
dotnet LicenseServer.dll -config-file /path/to/license-server-config.txt
```

## Starting the server

Set **Port** on the dashboard before generating the configuration. The default is `8080`. Start the [pre-built server](#using-the-pre-built-license-server) or [your own build](#building-and-running-the-server) with the signed configuration. Allow client machines on your network to reach the configured port.

### Running as a Windows service

Follow the [Windows service instructions](#running-the-license-server-as-a-service) to register the server and check its status.

### Running on Linux and Mac

The [self-contained packages](#packaging-self-contained-builds) include the .NET runtime. For a framework-dependent build on Linux or macOS, install the matching runtime and launch the DLL with your signed configuration.

```
dotnet LicenseServer.dll -config-file /path/to/license-server-config.txt
```

On Linux, the default port `8080` does not require `sudo`.

## Allowing ports (Windows only)

If Windows Firewall blocks connections from client computers, allow inbound TCP traffic on the port in your signed configuration. The default is `8080`.

1. Open `wf.msc` on the server and choose **Inbound Rules** → **New Rule**.
2. Select **Port**, then **TCP** and **Specific local ports**. Enter the configured port.
3. Choose **Allow the connection** and select the network profiles used by your clients.
4. Name the rule and finish the wizard. In the rule’s **Scope** settings, restrict remote addresses to the client networks that need access.

## Connect to the server

Set the server URL in the client SDK. Use a host name or IP address that the workstation can reach. `localhost` works only when the application and server run on the same machine.

In the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet), pass the URL to `Key.Activate` as `LicenseServerUrl`. See the [floating license example](#floating-licenses-offline) below. For locally signed responses, use the server’s response public key. For responses signed by Devolens, use your publisher public key.

## Common use cases

- **Shared workstations.** A customer installs your application on ten workstations and buys three floating seats. Each running copy renews its seat. A fourth workstation can start licensed work when another copy releases a seat or its lease expires.
- **Daily build limits.** Give a team [five CI runs per day](#resetting-a-license-counter). Deduct a credit before each run and [record a completion event](#recording-feature-events-offline) when it finishes.
- **Dedicated devices.** [Assign a license](#named-users-and-node-locked-devices-offline) to a workstation that needs a permanent seat.

## Additional features

> Version 1.x forwards requests. The following sections describe version 2.x. For new installations, use the [signed configuration](#getting-started) from the dashboard. The positional command-line examples below are for older deployments.

### Enable caching of licenses

Set **Cache Length** to the number of days the server should keep `Key.Activate` responses. If a client sets `signatureExpirationInterval` in `HasValidSignature`, keep the cache lifetime at or below that interval. Otherwise the client can reject a cached signature as too old.

For a ten-day cache on an older server, use the following command.

```
C:\> LicenseServer.exe 8080 10
```

For current versions, start with the [ten-day cache configuration](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=False&LocalFloatingServer=False&CacheLength=10&Port=8080) and download the signed file.

#### Customers who are permanently offline

Choose **Offline** when the server cannot reach Devolens. Transfer the signed configuration and activation files to the site. [Import the files](#import-and-remove-license-files) or put them in the configured activation folder before starting the server. For ML-DSA-only deployments, follow the [offline package instructions](#issuing-and-running-offline-ml-dsa-packages).

For older deployments, use the [offline configuration](https://app.cryptolens.io/extensions/LicenseServer?OfflineMode=True&LocalFloatingServer=False&CacheLength=10&Port=8080) or start the server with `work-offline`.

```
C:\> LicenseServer.exe 8080 10 work-offline
```

To load `.skm` files from the Downloads folder on startup, pass the folder path as the next argument.

```
C:\> LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads"
```

Separate multiple paths with a semicolon.

```
C:\> LicenseServer.exe 8080 10 work-offline "C:\Users\User Name\Downloads";"C:\temp\file.skm"
```

##### Floating licenses offline

On the local **Licenses** page, expand a license to see its active floating leases, with the user or device ID, optional friendly name and expiry. The server stores identified leases in `license-service.sqlite`, including leases on unlimited licenses. To display a person's name, the application can send it as `FriendlyName` when activating. Released and expired leases leave the active list.

To set up [floating licenses](https://help.cryptolens.io/licensing-models/floating) offline with RSA, follow these steps.

1. On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose **Offline** and **RSA**. Turn on **Enable Local Floating License Server**, set a positive **Cache Length** and select **Generate Configuration**.
2. Select **Download configuration**. Copy the **RSA Public Key** from this page into clients that verify local responses.
3. On the [product page](https://app.cryptolens.io/Product), download an RSA activation file for the license. Place the `.skm` file in the server's configured activation folder.
4. Start the server with [the signed configuration file](#using-the-pre-built-license-server).

In .NET, request a seat with `Key.Activate` and verify the response with `LicenseKey.FromResponse`. Replace the sample address, key, machine code and product ID. The interval below is 150 seconds. Renew the lease before it expires. See the [Unity integration guide](https://help.cryptolens.io/getting-started/unity) for the same calling pattern.

```cs
// call to activate
var result = Key.Activate(token: auth, productId: 3349, key: "GEBNC-WZZJD-VJIHG-GCMVD", machineCode: "foo", floatingTimeInterval: 150, LicenseServerUrl: "http://192.168.0.2:8080");

// obtaining the license key (and verifying the signature automatically).
var license = LicenseKey.FromResponse("RSAPubKey", result);
```

> The local server manages these seats even when it can reach Devolens. Floating seat assignments stay on the local server. Verify both `Activate` and `GetKey` responses with the **RSA Public Key** from the [configuration page](https://app.cryptolens.io/extensions/LicenseServer).

Loading a signed `.skm` file makes the license available. **Active Floating Leases** stays empty until a client requests a lease. Use a test license with a free seat to try the following steps.

1. Set `LICENSE_SERVER_ADMIN_PASSWORD` on the server and restart it. With Docker Compose, run `docker compose up -d` to apply the environment change. Floating seat release works with local node-locked assignments turned off.
2. From the repository root, run `bash test-requests/seats.sh floating` and enter the product ID and key from **Licenses**. The script uses Bash, curl and Python 3 and defaults to `http://localhost:8080`. Set `LICENSE_SERVER_URL` to the server's base URL if you use another host or port. [Seat test examples](test-requests/README.md)
3. Refresh **Licenses** on that same server and expand the key. Under **Active Floating Leases**, **Alex (floating demo)** should have a 15-minute lease. Select **Release Floating Seat** beside Alex and confirm with the administrator password. The row disappears and the seat becomes available immediately. The same device can request another lease. This action works for both regular and overdraft seats.

An application can release its seat by calling `Deactivate` with `Floating=true`.

```cs
var result = Key.Deactivate("", new DeactivateModel { ProductId = 3349, Key = "key", MachineCode = "machine", LicenseServerUrl = "http://192.168.0.2:8080", Floating = true });
```

The server stores limited floating seats in the `floating_leases` table of `license-service.sqlite` under the configured cache folder, or its working directory by default. Restarts preserve the existing expiry. The server needs write access to that folder. When upgrading from an in-memory version, allow its outstanding leases to expire before issuing new seats.

Call `GetKey` to list the devices with active floating leases.

```cs
var result = Key.GetKey(token: "", productId: 3349, key: "", LicenseServerUrl: "http://192.168.0.2:8080");

// obtaining the license key (and verifying the signature automatically).
var license = LicenseKey.FromResponse("RSAPubKey", result);
```

##### Import and Remove License Files

With a current signed configuration, a publisher public key and a positive cache length, set `LICENSE_SERVER_ADMIN_PASSWORD` and restart the server to enable file management. With Docker Compose, apply the environment change with `docker compose up -d`. Use HTTPS for remote administration.

On **Licenses**, open **Import License File**, select a signed `.skm` file and enter the administrator password. The server verifies the signature, saves the original file in `license-service.sqlite`, and loads it immediately. Import a more recently signed file for the same product and key to replace it. To delete the upload, expand the license and select **Remove Uploaded License**. Replacement and removal preserve local seat history and assignments. Previously issued client responses follow the application's signature freshness policy.

Files placed in the activation folder are read into memory at startup. SQLite records their product and key so an old response cache cannot restore a removed file. Replace or remove those files in their folder, then restart the server. If the same license exists in both locations, the folder takes priority and the dashboard identifies the unused upload. The signed server configuration still comes from your deployment settings.

##### Named Users and Node-Locked Devices Offline

The **Licenses** page shows each license's named-user assignments separately from its floating leases. An administrator can enter a friendly name when assigning a user or device. The ID and friendly name are stored together in SQLite. On **Overview**, **Active Floating Leases** shows the next five leases to expire, and **Recent Named-User Activations** shows the five most recently active assignments. Select a license key to open its full list.

Enable **Allow Local Node-Locked Activations** when generating the signed server configuration. Set a positive cache length. Leave the reassignment cooldown blank or enter `0` to reuse a seat immediately after removal. Enter a positive number to hold the seat for that many days.

1. Put the publisher-signed license file in the activation folder. The first import copies its device assignments into `license-service.sqlite`. Replacing the file updates license terms and keeps local assignments. Keep the database when replacing the container.
2. To manage seats, set `LICENSE_SERVER_ADMIN_PASSWORD` in the server environment and restart the process. With Docker Compose, run `docker compose up -d` from the Compose directory to apply the new environment. Open **Licenses**, expand the license, and enter the user or device ID your application sends as `MachineCode`. Use HTTPS when entering the password over the network.
3. Point the application at the local server and verify the response with the public key shown on the configuration page. If you call the Web API directly, send `Sign=true` and `SignMethod=1` for RSA or `LicenseFormat=MLDsaV1` for [ML-DSA](#ml-dsa-license-responses).

To remove a user or device, open its license, select **Remove Assignment** beside the ID, and enter the administrator password. The assignment ends immediately. The cooldown starts when the administrator removes the assignment, even if the user's last activation was weeks earlier. With a 30-day cooldown, the seat counts toward the limit for 30 days from removal. **Seats in Cooldown** shows when it becomes available again. Other free seats can be assigned during that time.

With **Allow Local Node-Locked Activations** enabled, the server handles `Activate`, `GetKey` and `Deactivate` locally, regardless of the general offline-mode setting. A regular `Activate` requires an assigned device or user ID. An unknown license or unassigned ID returns a local error. `GetKey` lists the current assignments and, when local floating licensing is enabled, active floating leases. Only the site administrator can release a named assignment. For a floating lease, the administrator can select **Release Floating Seat** on **Licenses**, or the application can call `Deactivate` with `Floating=true`.

With both modes enabled, a five-seat license allows five node-locked assignments and five concurrent floating leases. Releasing a node-locked seat stops new signed responses for that ID. Applications that cache responses can continue accepting an earlier signature until their configured freshness interval runs out. Choose a cooldown that covers that interval when overlap matters.

For extra floating seats, send `MaxOverdraft` with each floating `Activate`, including renewals. The default is zero. For example, `MaxOverdraft=2` on a five-seat license allows seven concurrent floating leases. The Licenses page shows the seat type. The signed machine ID starts with `floating:` for a regular seat or `floating-overdraft:` for an overdraft seat.

##### Usage-based licensing offline

Use a license counter when the whole team shares a balance. Use a machine counter when each assigned device has its own allowance.

Enable offline mode, configure the publisher public key and a positive cache length, and load a current signed license. Applications can use the following Data API methods on the local server.

| Operation | Shared license counter | Counter on an assigned machine |
| --- | --- | --- |
| Create | `AddDataObjectToKey` | `AddDataObjectToMachineCode` |
| Read current values | `ListDataObjectsToKey` | `ListDataObjectsToMachineCode` |
| Increase | `IncrementIntValueToKey` | `IncrementIntValueToMachineCode` |
| Decrease | `DecrementIntValueToKey` | `DecrementIntValueToMachineCode` |

Pass `ProductId` and `Key` for both scopes, and `MachineCode` for machine counters. Add returns the object ID. Increment and Decrement accept the ID or name and an `IntValue` amount. With `EnableBound=true`, the resulting value must be at or below `Bound` for an increment, or at or above it for a decrement. If the request is denied, the balance stays at its previous value.

The server initializes each license counter from its signed value and each new local counter from the application's opening value. SQLite preserves balances across restarts and license reimports. Installations upgrading from the encrypted `usage` folder start with these opening balances.

##### Resetting a license counter

For five CI runs per day, create the following two data objects on the **same license key** in the publisher dashboard.

| Data object | Value to set |
| --- | --- |
| `runs` | Integer value `5` |
| `cryptolens_dobjreset` | String value `[{"Name":"runs","Freq":1,"Default":5}]` |

Download a fresh signed activation file for that key. Import it on **Licenses**, or replace the copy in the activation folder and restart the server. The offline server reads the reset rules included in the signed file. To disable resets for this key, set the rule's string value to `[]` and load a newly signed file.

For each run, call `DecrementIntValueToKey` with `Name=runs`, `IntValue=1`, `EnableBound=true` and `Bound=0`. Start the run only if the debit succeeds. On a fresh five-run allowance, five calls succeed and the sixth is denied. With `Freq=1`, the first counter read or change after midnight UTC restores the allowance once, including after downtime.

`Freq` accepts values from 1 through 366. A reset is due on UTC days of the year divisible by that number. For example, `Freq=30` selects days 30, 60, 90 and so on. The server has no calendar-month schedule for resetting on the first of every month. The schedule applies to matching license-key counters. Machine counters keep their own balances.

Importing a newer signed file updates the allowance for the current period by the quota difference. If three of five runs have been used, raising the quota to ten leaves seven. Reimporting the same file preserves those seven. A frequency change takes effect after the current period ends. **Export Activity** includes `CounterReset` and `CounterQuotaChanged` events for the affected data objects.

##### Recording feature events offline

To measure which features customers use, have the application report each event explicitly. Recording an event does not deduct a credit. The [license activity export](#exporting-activity) covers requests and seat changes separately.

On the License Server configuration page, choose **Offline**, enable **Allow Offline Feature Events**, generate the signed Configuration Data, and restart the server with it. Applications can then post to `/api/ai/RegisterEvent` or `/api/ai/RegisterEvents` without a loaded license. Supply `ProductId` if you include a license key. Online servers forward these requests to Devolens.

After a build finishes, the application can send `curl -d "FeatureName=Build&EventName=Finished" http://localhost:8080/api/ai/RegisterEvent` from the server host. Use the server’s network address when reporting from another machine.

To download events from SQLite, open **Licenses**, select **Export Feature Events** and enter the administrator password. If you disable collection, existing events remain available until the [retention period](#retaining-local-logs) ends.

##### Exporting activity

Set `LICENSE_SERVER_ADMIN_PASSWORD`, open **Licenses**, and select **Export Activity**. Enter the administrator password and select **Download**. BSON is the default format for importing into Devolens. Select CSV for a text export. Both formats contain the same events in recorded order. For reports over the 20 MiB dashboard file limit, select **ZIP of BSON files (large reports)** and upload it in Devolens. The dashboard imports the BSON files in order. You can also extract the ZIP and upload the individual files. Each BSON file has its own header and record count, and each individual record must fit within the limit. The export page reports when there are no records or when a particular record is too large to fit in a ZIP part.

Each row has a stable `Id`, UTC `Time`, `Event` and numeric `State`. The server uses Devolens key-log codes where available. For example, `2014` is a regular floating activation, `2015` is an overdraft activation and `2024` is a floating capacity denial. A renewal keeps the same state as a grant and appears as `Renew`.

For results without a hosted code, including `GetKey` and license imports, the server uses four local states. `-1` means success, `-2` means denied, `-3` means a server error and `-4` means the result is unknown.

`Product`, `LicenseKey` and `MachineCode` identify the license and device where known. Seat snapshots show the signed limit (`MaxNoOfMachines`), assigned node-locked seats (`NodeMachines`) and active floating leases including overdraft (`FloatingMachines`) at the time of the request. `FloatingExpires` gives the recorded lease expiry in UTC. A blank cell means no value was recorded. A zero count means the server observed zero seats. Data-object operations can include `DOId` and `DOIntValue` for the object and integer amount involved.

The CSV prefixes formula-like identifiers and identifiers starting with an apostrophe with one extra apostrophe so spreadsheets display them as text. SQLite and the BSON export keep the original identifiers. BSON is a binary format without built-in encryption.

Each BSON export is a stream of BSON documents. The first document contains the report type in format and the schema version in version. Each following event uses the same field names as the CSV. Version 2 adds NodeCooldown to activity records and a persistent EventId to feature records, including rows saved by an earlier release. Timestamps use BSON UTC datetimes and event identifiers retain the same text or integer representation as the CSV. The last document contains recordCount so Devolens can detect an incomplete transfer.

##### Retaining local logs

Set **Log Retention** in the signed Configuration Data and restart the License Server. A positive number of days applies to both license activity and feature events. The server deletes rows older than that many 24-hour days using each event's UTC occurrence time. Cleanup runs at startup and once an hour. An unset or zero value keeps logs indefinitely.


### Loading settings from a config file

> For a new deployment, use the [signed configuration file](#using-the-pre-built-license-server) from the dashboard. The legacy `config.json` below has a different format.

For older deployments that use `config.json`, put the file in the server directory. The following example sets the port, cache length and activation files.

```json
{
    "Port": 8080,
    "CacheLength": 365,
    "OfflineMode": true,
    "ActivationFiles": ["C:\\Devolens\\licensefiles"]
}
```

`ActivationFiles` accepts a file or a directory. For a directory, the server loads all files with the `.skm` extension.


### Running the license server as a service

Use absolute paths for the server, its signed configuration and the activation folder. Give the service account read access to the configuration file. In an elevated PowerShell, register and start the service.

```powershell
sc.exe create license-server binPath= "C:\Devolens\LicenseServer.exe -config-file C:\Devolens\license-server-config.txt" start= auto
sc.exe start license-server
```

Check the service status with `sc.exe queryex license-server`. Use `sc.exe stop license-server` to stop it and `sc.exe delete license-server` to remove it.

Check the Windows Event Log for the listening address and startup errors. For help, contact [support@cryptolens.io](mailto:support@cryptolens.io).

### Alternative ways to configure the server

#### Using environment variables

Set `cryptolens_configurationstring` to the complete **Configuration Data** before startup. With the pre-built binaries, `-config-file` takes precedence over this variable, and the variable takes precedence over `-config`. In Docker Compose the entrypoint uses the mounted file only when the variable is empty or unset.

For legacy configurations that allow individual overrides, set **Path To Config File** to `USE_ENVIRONMENT_VARIABLES` when generating the configuration.

| Name   | Description      |
|----------|-------------|
| `cryptolens_offlinemode` | Specifies if the license server should contact the central server (if set to false) or rely on the cached version if such exists (if set to true). When set to true, the license server will at first try the cache before attempting to contact the license server. |
| `cryptolens_port` | The port to use. |
| `cryptolens_activationfilefolder` | The path to the folder with activation files. Please set it to an absolute path when running the license server as a service. |
| `cryptolens_cachelength` | The amount of days until a new license file should be obtained. |
| `cryptolens_pathtoconfigfile` | The path to the configuration file. This can be useful if you anticipate that your clients might need to change certain properties more often, and then it may be easier to change the file rather than restarting the machine (which is often required for the environment variables to take effect). For now, you can set the port and the folder to the activation files. If you plan to run the server as a service, please set this to absolute path.|
| `cryptolens_cachefolder` | Path to the cache folder. If you plan to run the server as a service, please set this to absolute path. |
| `cryptolens_configurationstring` | Signed **Configuration Data** from the dashboard. |

> Windows services require absolute paths for all files and folders.

#### Providing the configuration string as command line argument

The `-config` option accepts the complete configuration string. Prefer `-config-file` so private key material stays out of command history and process listings.

## ML-DSA license responses
Use the .NET 10 build for ML-DSA-44. We recommend [Docker](#docker) because the Linux container includes a compatible OpenSSL provider. For native installations, [Microsoft lists ML-DSA support](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography#ml-dsa) on Linux with OpenSSL 3.5 or later and on the latest Windows 11 Insider builds. Native macOS builds lack ML-DSA support.
The .NET 10 License Server can issue ML-DSA-44 responses for locally managed floating and named assignments. It requires a signed License Server configuration, a positive license cache lifetime, and a host cryptographic provider with ML-DSA enabled. The Resolute container uses OpenSSL 3.5. On Windows, the runtime uses CNG.

| Environment setting | Default | Effect |
|---|---|---|
| `LICENSE_SERVER_ENABLE_RSA` | `true` | Allows the legacy `Activate` and `GetKey` response path, including forwarding to the upstream API. |
| `LICENSE_SERVER_ENABLE_ML_DSA` | The signed configuration's `EnableMlDsaResponses` setting | Overrides whether the server accepts `LicenseFormat=MLDsaV1` for local responses. Older configurations default to RSA. |

On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose **RSA and ML-DSA** to support both client types. Set a positive **Cache Length**.

- **Online** — Enable local floating or node-locked licensing and select **Sign local responses with ML-DSA** to sign locally. You can also relay publisher-signed responses.
- **Offline** — Enable local floating licensing and import **RSA-signed activation files**. The server can return RSA or ML-DSA responses from those files. For ML-DSA activation files, use **Offline** with **ML-DSA only**.

Select **Generate Configuration** and **Download configuration**. For locally signed ML-DSA responses, copy the **ML-DSA Response Public Key** from the same page into your application. Leave **Generate New ML-DSA Response Key** off to keep an existing key. For responses relayed from Devolens, use the **ML-DSA Publisher Public Key** from **Account Security > License Signing Keys**.

Existing RSA clients can keep their [RSA response key](#keep-your-existing-rsa-response-key).

The signed configuration contains the server's private signing keys. Give it only to the server's administrators. The server checks its provider and embedded private key at startup when ML-DSA is enabled. Requests for a disabled format return an error. If both formats are disabled, `Activate` and `GetKey` reject all requests.

The opt-in client sends a form POST to `/api/key/Activate` or `/api/key/GetKey` with `LicenseFormat=MLDsaV1` and the usual product, license and activation parameters. A successful response contains `result: 0`, `message`, `signedPayload` and `signature`. Both binary fields use standard padded Base64. The server uses pure ML-DSA-44 with an empty context to sign the exact decoded UTF-8 bytes of `signedPayload`. The client verifies those bytes before parsing the signed JSON fields:

- `format` is `MLDsaV1`.
- `algorithm` is `ML-DSA-44`.
- `keyId` is lowercase hexadecimal SHA-256 of the DER SubjectPublicKeyInfo of the pinned public key.
- `license` contains the platform-independent license claims. Check the requested `ProductId` and `Key`, then apply the application’s machine, lease and expiry rules.

Save the complete response to verify it offline. The algorithm used for a local response can differ from the one used to sign the activation file.

## Refreshing hosted ML-DSA licenses

Choose **Online** and **RSA and ML-DSA** on the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer). For an ML-DSA-signed configuration, select **Sign the configuration with ML-DSA**, set a positive **Cache Length** and leave **Path To Config File** empty. Select **Generate Configuration** and **Download configuration**, then pass the file to the server with `-config-file`. The official .NET 10 build verifies the configuration against its built-in Devolens issuer public key. No separate issuer key is needed.

Set `LICENSE_SERVER_REQUIRE_ML_DSA_ONLINE_CONFIG=true` if you want startup to require an ML-DSA-signed online configuration. For an RSA-signed mixed configuration with hosted ML-DSA refresh, leave **Sign the configuration with ML-DSA** off and the variable unset. **Sign local responses with ML-DSA** controls the signatures that local clients receive.

For an online installation that accepts only ML-DSA license responses, choose **Online**, then **ML-DSA only**. This exports `MLDsaOnlyOnlineConfigV1`. Load the export with `-config-file` on the official .NET 10 License Server, which includes the Devolens issuer public key. The verified configuration selects ML-DSA-only online mode. Optionally set `LICENSE_SERVER_REQUIRE_ML_DSA_ONLY_ONLINE_CONFIG=true` to require this mode at startup. The setting rejects mixed online, offline, and legacy RSA exports. Leave `LICENSE_SERVER_REQUIRE_ML_DSA` disabled because it requires strict offline mode. Clients send `LicenseFormat=MLDsaV1`. Enable local floating licensing, local node-locked assignments, or both to have the License Server manage seats and sign responses with its own key. Otherwise it relays publisher-signed responses. For local node-locked licenses, each access token has its own verified snapshot. During an outage, an older snapshot remains usable within its lifetime if its signed license claims still match the latest verified state, excluding the signing time. A newer permission change or signed block supersedes older snapshots. The server still listens on HTTP.

Locally managed licenses in ML-DSA-only online mode are stored as signed snapshots in `license-service.sqlite` in the configured cache folder. After a temporary connection failure or an upstream HTTP 502, 503, or 504 response, the server can reuse a snapshot for the same access token, including after a restart, while the snapshot, license, and configuration remain valid. Each access token has its own snapshot for a license. The server checks the current publisher key and signature again before use. A hosted rejection or invalid signature invalidates the snapshot for the requesting access token. Local activation-file imports and the legacy RSA disk cache are unavailable in this mode. Use a separate cache folder when switching from an RSA named-assignment installation. The existing RSA assignment database records a different publisher identity. Keep it for rollback. The first refresh into the new folder imports assignments from the hosted license. Recreate any assignments made only on the old server.

- For an online `MLDsaV1` request for a locally managed license, the License Server refreshes the publisher snapshot through hosted `GetKey` before granting a local seat. Give the access token the **Get Key** permission and allow it to read the license key, machine limit and activated devices. Refresh does not activate a device in the hosted API.
- For a forwarded `MLDsaV1` request, the server verifies the hosted signature and license identity before returning the original hosted response. Clients pin the publisher key for forwarded responses and the License Server key for locally signed responses.
- Imported files stay authoritative for the licenses they cover. In mixed mode, online snapshots stay in memory and can cover a temporary connection failure or an upstream HTTP 502, 503, or 504 response until the snapshot or configuration expires. A hosted rejection or invalid signature clears the snapshot for the requesting access token. After restart, mixed mode needs a fresh snapshot.
- Existing RSA requests continue using the established paths. Omitting the online ML-DSA option preserves the previous behavior, and strict offline configurations continue to prohibit upstream requests.

## Issuing and running offline ML-DSA packages

1. On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose **Offline** and **ML-DSA only**. Set a positive **Cache Length** and enable the local licensing options you need.
2. Select **Generate Configuration** and **Download configuration**. Transfer `license-server-config.txt` privately to the server. The official .NET 10 build includes the Devolens issuer public key and verifies the configuration before using its keys.
3. As the account owner with License Server access, open the license's **Activation File** dialog. Select **ML-DSA-44** and **Download file only**. This creates an `MLDsaV1` file with signed authorization for offline import. Put it in the configured activation folder. Older `MLDsaOfflineLicenseV1` files remain supported.
4. Start the server with the downloaded configuration.

```sh
dotnet LicenseServer.dll -config-file license-server-config.txt
```

The signed configuration selects ML-DSA-only responses. Optionally set `LICENSE_SERVER_REQUIRE_ML_DSA=true` to require this mode at startup. For a mix of RSA and ML-DSA clients, choose **RSA and ML-DSA** and use [RSA-signed activation files](#ml-dsa-license-responses) instead.

### Custom Test Issuers

The dashboard handles signing for Devolens customers. For an isolated test issuer, build with `-p:LicenseServerMlDsaIssuerPublicKeyFile=/absolute/path/to/test-issuer-public.pem` and use the matching test keys on the issuing machine. The official release always uses the public key in `LicenseServer/ConfigurationIssuer.pem`. A package signed by a test issuer will fail verification on the official build.

The issuer commands sign trusted JSON exports or policy inputs. Run them with the same authorization you use to issue the corresponding RSA configurations and entitlements. Transfer the signed configuration privately because it includes the server's response private keys.

~~~sh
dotnet LicenseServer.dll --sign-offline-config offline-config.json config-issuer-private.pem license-server-config.txt
dotnet LicenseServer.dll --sign-offline-license license-claims.json publisher-private.pem entitlement.skm
~~~

Both commands create new files. The configuration JSON uses the normal configuration field names, including:

| Field | Value |
|---|---|
| OfflineMode | Must be true. |
| Port, CacheLength, ValidUntil | A valid port, positive entitlement freshness in days, and the configuration expiry in ISO 8601 format. |
| LocalFloatingServer, AllowLocalNodeLockedActivations | Enable one or both local licensing modes. |
| ActivationFiles, PathToCacheFolder | Use paths on the destination server. An administrator can also import the signed .skm file through the local dashboard. |
| MlDsaPublisherKey | Publisher's ML-DSA-44 public key as a SubjectPublicKeyInfo PEM string. |
| MlDsaPublisherId | A stable publisher identifier chosen by the trusted issuer. Keep it across publisher key rotations. |
| EnableMlDsaResponses | Enables ML-DSA responses by default. Strict mode always enables them. |
| MlDsaServerPrivateKey | The local server's ML-DSA-44 response private key in PKCS#8 PEM format. |
| MlDsaServerPublicKey | The matching ML-DSA-44 public key as a SubjectPublicKeyInfo PEM string. |
| ServerKey, OfflineRsaServerPublicKey | The local RSA response key's private and public XML values when RSA responses are enabled. |
| RSAPublicKey | For migrating a legacy named-assignment database, retain the previous configuration's publisher RSA public XML exactly as issued. Entitlement verification uses MlDsaPublisherKey. |

Keep the issuer and publisher private keys on the issuing machines. The entitlement input is the platform-independent license claims JSON, with Unix-second timestamps and the authoritative ProductId, Key, SignDate, Expires, Block, MaxNoOfMachines and ActivatedMachines fields. If issuing from an existing StringSign response, use the license JSON inside the Base64 LicenseKey field from an authenticated publisher source. Preserve its SignDate when re-signing that same entitlement. Freshness is checked on import and use against the configuration's cache lifetime.

The dashboard wraps each signed configuration envelope in a single Base64 string. License Server also accepts raw JSON from older exports and the issuer commands. The offline envelope formats are `MLDsaOfflineConfigV1` and `MLDsaOfflineLicenseV1`. The signature covers the exact payload bytes and uses the UTF-8 format name as the ML-DSA signing context. Client responses use `MLDsaV1` with an empty context.
