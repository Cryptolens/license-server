<a name="offline-licensing-and-local-seats"></a>

# Offline licensing and local assignments

[Quick start](../README.md#quick-start) · [ML-DSA](ml-dsa.md) · [Counters and reports](usage.md) · [Licensing tests](../test-requests/README.md)

## Prepare the site

On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer?serverVersion=2.14), select **2.14 RC**. Choose a template based on how you want to manage access.

- **Offline floating licenses.** Limit the number of concurrent users.
- **Offline named users or node-locked devices.** Assign licenses to individual users or devices.
- **Offline floating licenses, named users and node-locked devices.** Offer floating licenses alongside individual assignments.
- **Offline verification only.** Check existing activations against a signed license file. Choose **RSA** or **ML-DSA only** to match the file. ML-DSA verification requires the .NET 10 build of v2.14 RC4 or later.

A new RC4 offline configuration keeps every check on the local server. In verification-only mode, `Activate` requires a `MachineCode` listed in the file and rejects blocked or expired licenses. `GetKey` returns the signed license so your application can check its status, including whether it has expired or been blocked. Both requests require a current configuration and a file within the maximum age.

To add or remove a device in this mode, update the activation in Devolens and import the new file. The local server cannot process `Deactivate` in verification-only mode.

Under **Advanced settings**, set **Maximum license file age (days)** to at least one day. The server measures age from the signature date. A later import does not restart this period. Plan to replace each file before it reaches that age or the license expires. **Configuration expiry (days)** controls when you must renew the server configuration separately.

Leave **Activation File Folder** blank for web uploads. To load files at startup, enter a folder under **Advanced settings**. For a Windows service, use an absolute path. For Docker Compose, enter `licensefiles`.

Select **Generate Configuration** and transfer the [signed configuration string or file](deployment.md) privately to the server. For **Offline verification only**, configure your application to verify responses with the publisher's public key. For floating licenses or local assignments, use the local server's response public key. If your application limits the age of a signature, check that it will accept the file for the planned offline period.

On the [product page](https://app.cryptolens.io/Product), open **Manage activations** beside the key and choose **Download file only** after selecting the file format.

| Signing mode | File format | Who signs the response |
| --- | --- | --- |
| RSA | **RSA Other languages** | The publisher for verification only, otherwise the local server |
| RSA and ML-DSA | **RSA Other languages** | The local server signs in the client's requested format. Requires floating licenses or assignments |
| ML-DSA only | **ML-DSA-44** | The publisher for verification only. For floating licenses or assignments, the local server signs responses and the [account owner downloads the file](ml-dsa.md#issuing-and-running-offline-ml-dsa-packages) |

To [upload signed `.skm` files through the web interface](#import-and-remove-license-files), set `LICENSE_SERVER_ADMIN_PASSWORD` in the server or Compose environment before startup.

If you specified an activation folder, create it before startup even if you plan to upload files. To load files automatically, put them in that folder. With Docker Compose, use `site/licenses/` beside `compose.yaml`. Existing configurations keep their folder setting, including the v2.13 offline default of `licensefiles/`.

Check **Licenses** after startup. Use one server to manage each license and keep the data folder between restarts.

## Import and remove license files

Web uploads require v2.14 or later, a current signed configuration, a publisher public key and a positive maximum file age. Online **ML-DSA only** configurations retrieve licenses directly from Devolens and do not accept uploads. If the server is already running, restart it after setting `LICENSE_SERVER_ADMIN_PASSWORD`. With Docker Compose, apply the environment change with `docker compose up -d`. Use HTTPS for remote administration.

On the local server, open **Licenses → Import License File**, choose a signed `.skm` file, enter the administrator password and click **Import**. The server verifies the signature, saves the original file in `license-service.sqlite` and loads it immediately. Import a more recently signed file for the same product and key to replace it. To delete the upload, expand the license and select **Remove Uploaded License**. Replacement and removal preserve local history and assignments. Previously issued client responses follow the application's signature freshness policy.

Files placed in the activation folder are read into memory at startup. SQLite records their product and key so an old response cache cannot restore a removed file. Replace or remove those files in their folder, then restart the server. If the same license exists in both locations, the folder takes priority and the dashboard identifies the unused upload. The signed server configuration still comes from your deployment settings.

## Floating licenses offline

On the local **Licenses** page, expand a license to see its active floating leases, with the user or device ID, optional friendly name and expiry. The server stores identified leases in `license-service.sqlite`, including leases on unlimited licenses. To display a person's name, the application can send it as `FriendlyName` when activating. Released and expired leases leave the active list.

In your application, request a lease with `Key.Activate` and renew it before expiry. The [dashboard example](https://app.cryptolens.io/Extensions/LicenseServer?serverVersion=2.14) under **Configuration file and installation instructions** verifies the signature and checks that the lease covers the current device. In the [.NET SDK](https://github.com/Cryptolens/cryptolens-dotnet) 4.0.56 or later, the following example requests a 150-second lease. Replace the sample values and check the returned license before granting access. Use .NET 10 or later for ML-DSA.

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
if (activation.Result != ResultType.Success || activation.LicenseKey == null)
{
    System.Console.WriteLine(activation.Message);
    return;
}

var license = activation.LicenseKey;
if (license.Block || license.Expires <= System.DateTime.UtcNow ||
    (license.MaxNoOfMachines > 0 &&
     !Helpers.IsOnRightMachine(license, request.MachineCode, isFloatingLicense: true)))
{
    System.Console.WriteLine("The license is not valid for this device.");
    return;
}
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

Loading a signed `.skm` file makes the license available. **Active Floating Leases** stays empty until a client requests a lease. For this test, choose a license with capacity for one more user.

1. Set `LICENSE_SERVER_ADMIN_PASSWORD` on the server and restart it. With Docker Compose, run `docker compose up -d` to apply the environment change. You can release a floating lease even if local assignments are disabled.
2. For **ML-DSA only**, run `export LICENSE_FORMAT=MLDsaV1` in Bash first. From the repository root, run `bash test-requests/seats.sh floating` and enter the product ID and key from **Licenses**. The script uses Bash, curl and Python 3 and defaults to `http://localhost:8080`. Set `LICENSE_SERVER_URL` to the server's base URL if you use another host or port. [Licensing test examples](../test-requests/README.md)
3. Refresh **Licenses** on that same server and expand the key. Under **Active Floating Leases**, **Alex (floating demo)** should have a 15-minute lease. Select **Release Floating Seat** beside Alex and confirm with the administrator password. The lease ends immediately. Any device, including Alex's, can request a new lease. You can release both regular and overdraft leases.

An application can release its lease by calling `Deactivate` with `Floating = true`. Supply the same machine code and server address used to acquire the lease.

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

The server saves floating leases in the `floating_leases` table of `license-service.sqlite`. A restart preserves each lease's original expiry. Give the server write access to the [data folder](deployment.md#data-folder), which defaults to the working directory.

## Named users and node-locked devices offline

The **Licenses** page shows each license's named-user assignments separately from its floating leases. An administrator can enter a friendly name when assigning a user or device. The ID and friendly name are stored together in SQLite. On **Overview**, **Active Floating Leases** shows the next five leases to expire, and **Recent Named-User Activations** shows the five most recently active assignments. Select a license key to open its full list.

Choose **Offline named users or node-locked devices** or turn on **Allow Local Node-Locked Activations** under **Advanced settings**. Set **Reassignment delay (days)** to the number of days to wait after removing a user or device. Leave it blank or enter `0` to reassign the license immediately.

Set `LICENSE_SERVER_ADMIN_PASSWORD` before startup to manage assignments. If the server is already running, restart it or run `docker compose up -d` to apply the change.

1. [Upload the signed license](#import-and-remove-license-files) or load it from the activation folder. The first import copies its device assignments into `license-service.sqlite`. Replacing the file updates license terms and keeps local assignments. Keep the database when replacing the container.
2. Open **Licenses**, expand the license and enter the user or device ID your application sends as `MachineCode`. Use HTTPS when entering the password over the network.
3. Configure the application to use the local server and verify the response with the public key shown on the configuration page. If you call the Web API directly, send `Sign=true` and `SignMethod=1` for RSA or `LicenseFormat=MLDsaV1` for [ML-DSA](ml-dsa.md).

To remove an assignment, select **Remove Assignment** beside the ID and enter the administrator password. The assignment ends immediately. The reassignment delay starts when you remove the assignment, regardless of when the user last activated the software. With a 30-day delay, the assignment counts toward the limit for another 30 days. **Seats in Cooldown** shows when you can use that capacity again. You can still assign any unused licenses.

With **Allow Local Node-Locked Activations** enabled, the server handles `Activate`, `GetKey` and `Deactivate` locally, regardless of the general offline-mode setting. A regular `Activate` requires an assigned device or user ID. An unknown license or unassigned ID returns a local error. `GetKey` lists the current assignments and, when local floating licensing is enabled, active floating leases. Only the site administrator can release a named assignment. For a floating lease, the administrator can select **Release Floating Seat** on **Licenses**, or the application can call `Deactivate` with `Floating=true`.

The server counts floating licenses and assignments separately. A limit of five allows five concurrent floating users and five assigned users or devices. Removing an assignment stops the server from issuing new signed responses for that ID. A client may still accept a previously signed response until it reaches the client's age limit. To avoid overlapping access, set the reassignment delay to cover that period.

To allow temporary use above the license limit, send `MaxOverdraft` with every floating `Activate` request, including renewals. The default is `0`. For example, `MaxOverdraft=2` raises the concurrent limit from five to seven. The **Licenses** page distinguishes regular and overdraft leases. The signed machine ID starts with `floating:` for a regular lease or `floating-overdraft:` for an overdraft lease.
