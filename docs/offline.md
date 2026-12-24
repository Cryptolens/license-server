# Offline licensing and local seats

[Quick start](../README.md#quick-start) · [ML-DSA](ml-dsa.md) · [Counters and reports](usage.md) · [Seat tests](../test-requests/README.md)

## Prepare the site

On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose **Offline floating licenses** to limit how many people can use the app at once. Choose **Offline named users or node-locked devices** to decide who can use it. Use **Advanced configuration** to enable both. For an RSA installation that only checks previously activated devices, select **Offline** there and leave both options under **Local licensing** off.

Under **Advanced settings**, set **Maximum license file age (days)** to at least one day. The server measures age from the signature date. A later import does not restart this period. Plan to replace each file before it reaches that age or the license expires. **Configuration expiry (days)** controls when you must renew the server configuration separately.

Select **Generate Configuration**. Transfer the [signed configuration string or file](deployment.md) privately to the server. Give applications the matching response public key for locally managed seats. If the server only returns the original publisher-signed license, use the publisher public key. If your application enforces signature freshness, ensure it accepts the file throughout the intended offline period.

On the [product page](https://app.cryptolens.io/Product), open **Manage activations** beside the key and choose **Download file only** after selecting the file format.

| Signing mode | File format | Who signs the response |
| --- | --- | --- |
| RSA | **RSA Other languages** | The local server for managed seats, otherwise the publisher |
| RSA and ML-DSA | **RSA Other languages** | The local server signs in the client's requested format for named, floating or both seat types |
| ML-DSA only | **ML-DSA-44** | The local server signs for named, floating or both seat types. The account owner must [authorize the import](ml-dsa.md#issuing-and-running-offline-ml-dsa-packages) |

For most installations, we recommend [uploading the signed `.skm` files through the web interface](#import-and-remove-license-files). Set `LICENSE_SERVER_ADMIN_PASSWORD` in the server or Compose environment before startup. You can leave **Activation File Folder** blank or create the configured folder and leave it empty.

For automated deployments or v2.13, put the files in the configured activation folder before startup. The default is `licensefiles/` in the working directory. With Docker Compose, use `site/licenses/` beside `compose.yaml`. Check **Licenses** after startup. Use one server to manage each license and preserve the data directory between restarts.

## Import and remove license files

Web uploads require v2.14 or later, a current signed configuration, a publisher public key and a positive maximum file age. If the server is already running, restart it after setting `LICENSE_SERVER_ADMIN_PASSWORD`. With Docker Compose, apply the environment change with `docker compose up -d`. Use HTTPS for remote administration.

On the local server, open **Licenses → Import License File**, choose a signed `.skm` file, enter the administrator password and click **Import**. The server verifies the signature, saves the original file in `license-service.sqlite` and loads it immediately. Import a more recently signed file for the same product and key to replace it. To delete the upload, expand the license and select **Remove Uploaded License**. Replacement and removal preserve local history and assignments. Previously issued client responses follow the application's signature freshness policy.

Files placed in the activation folder are read into memory at startup. SQLite records their product and key so an old response cache cannot restore a removed file. Replace or remove those files in their folder, then restart the server. If the same license exists in both locations, the folder takes priority and the dashboard identifies the unused upload. The signed server configuration still comes from your deployment settings.

## Floating licenses offline

On the local **Licenses** page, expand a license to see its active floating leases, with the user or device ID, optional friendly name and expiry. The server stores identified leases in `license-service.sqlite`, including leases on unlimited licenses. To display a person's name, the application can send it as `FriendlyName` when activating. Released and expired leases leave the active list.

In your application, request a lease with `Key.Activate` and renew it before expiry. The [dashboard example](https://app.cryptolens.io/Extensions/LicenseServer) under **Configuration file and installation instructions** verifies the signature and checks that the current machine has a seat. In the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet) 4.0.56 or later, the following example requests a 150-second lease. Replace the sample values and check the returned license before granting access. Use .NET 10 or later for ML-DSA.

```csharp
const string serverPublicKey = "YOUR_SERVER_PUBLIC_KEY";
var request = new ActivateModel
{
    ProductId = 3349,
    Key = "YOUR_LICENSE_KEY",
    MachineCode = Helpers.GetMachineCodePI(v: 2),
    FloatingTimeInterval = 150,
    LicenseServerUrl = "http://192.168.0.2:8080"
};

var activation = Key.Activate("", request, serverPublicKey);
```

Local leases stay on the local server, including when it has internet access. Verify locally signed `Activate` and `GetKey` responses with the matching server response public key. The [Unity guide](https://help.cryptolens.io/getting-started/unity) shows the older two-step calling pattern.

Call `GetKey` to list active leases for the same license.

```csharp
var current = Key.GetKey("", new KeyInfoModel
{
    ProductId = request.ProductId,
    Key = request.Key,
    LicenseServerUrl = request.LicenseServerUrl
}, serverPublicKey);
```

Loading a signed `.skm` file makes the license available. **Active Floating Leases** stays empty until a client requests a lease. Use a test license with a free seat to try the following steps.

1. Set `LICENSE_SERVER_ADMIN_PASSWORD` on the server and restart it. With Docker Compose, run `docker compose up -d` to apply the environment change. Floating seat release works with local node-locked assignments turned off.
2. From the repository root, run `bash test-requests/seats.sh floating` and enter the product ID and key from **Licenses**. The script uses Bash, curl and Python 3 and defaults to `http://localhost:8080`. Set `LICENSE_SERVER_URL` to the server's base URL if you use another host or port. [Seat test examples](../test-requests/README.md)
3. Refresh **Licenses** on that same server and expand the key. Under **Active Floating Leases**, **Alex (floating demo)** should have a 15-minute lease. Select **Release Floating Seat** beside Alex and confirm with the administrator password. The row disappears and the seat becomes available immediately. The same device can request another lease. This action works for both regular and overdraft seats.

An application can release its seat by calling `Deactivate` with `Floating = true`. Supply the same machine code and server address used to acquire the lease.

```csharp
var release = Key.Deactivate("", new DeactivateModel
{
    ProductId = request.ProductId,
    Key = request.Key,
    MachineCode = request.MachineCode,
    LicenseServerUrl = request.LicenseServerUrl,
    Floating = true
});
```

The server stores limited floating seats in the `floating_leases` table of `license-service.sqlite` under the configured cache folder, or its working directory by default. Restarts preserve the existing expiry. The server needs write access to that folder. When upgrading from an in-memory version, allow its outstanding leases to expire before issuing new seats.

## Named users and node-locked devices offline

The **Licenses** page shows each license's named-user assignments separately from its floating leases. An administrator can enter a friendly name when assigning a user or device. The ID and friendly name are stored together in SQLite. On **Overview**, **Active Floating Leases** shows the next five leases to expire, and **Recent Named-User Activations** shows the five most recently active assignments. Select a license key to open its full list.

Select **Offline named users or node-locked devices** or enable **Allow Local Node-Locked Activations** in **Advanced configuration**. Under **Advanced settings**, set **Reassignment delay (days)** to the number of days to wait after removing a user or device. Leave it blank or enter `0` to reassign the license immediately.

Set `LICENSE_SERVER_ADMIN_PASSWORD` before startup to manage assignments. If the server is already running, restart it or run `docker compose up -d` to apply the change.

1. [Upload the signed license](#import-and-remove-license-files) or load it from the activation folder. The first import copies its device assignments into `license-service.sqlite`. Replacing the file updates license terms and keeps local assignments. Keep the database when replacing the container.
2. Open **Licenses**, expand the license and enter the user or device ID your application sends as `MachineCode`. Use HTTPS when entering the password over the network.
3. Point the application at the local server and verify the response with the public key shown on the configuration page. If you call the Web API directly, send `Sign=true` and `SignMethod=1` for RSA or `LicenseFormat=MLDsaV1` for [ML-DSA](ml-dsa.md).

To remove a user or device, open its license, select **Remove Assignment** beside the ID, and enter the administrator password. The assignment ends immediately. The cooldown starts when the administrator removes the assignment, even if the user's last activation was weeks earlier. With a 30-day cooldown, the seat counts toward the limit for 30 days from removal. **Seats in Cooldown** shows when it becomes available again. Other free seats can be assigned during that time.

With **Allow Local Node-Locked Activations** enabled, the server handles `Activate`, `GetKey` and `Deactivate` locally, regardless of the general offline-mode setting. A regular `Activate` requires an assigned device or user ID. An unknown license or unassigned ID returns a local error. `GetKey` lists the current assignments and, when local floating licensing is enabled, active floating leases. Only the site administrator can release a named assignment. For a floating lease, the administrator can select **Release Floating Seat** on **Licenses**, or the application can call `Deactivate` with `Floating=true`.

With both modes enabled, a five-seat license allows five node-locked assignments and five concurrent floating leases. Releasing a node-locked seat stops new signed responses for that ID. Applications that cache responses can continue accepting an earlier signature until their configured freshness interval runs out. Choose a cooldown that covers that interval when overlap matters.

For extra floating seats, send `MaxOverdraft` with each floating `Activate`, including renewals. The default is zero. For example, `MaxOverdraft=2` on a five-seat license allows seven concurrent floating leases. The Licenses page shows the seat type. The signed machine ID starts with `floating:` for a regular seat or `floating-overdraft:` for an overdraft seat.
