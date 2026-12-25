# Upgrading from v2.13 to v2.14

Start v2.14 with your existing signed RSA configuration. Keep the public key your application already trusts and use the same startup method. Test an existing client before you [generate a new configuration](https://app.cryptolens.io/Extensions/LicenseServer?serverVersion=2.14) to enable new features.

This guide covers **v2.14 RC4**. If you're staying on v2.13, choose **2.13 Stable** in the dashboard. The old server can accept an RSA configuration and silently ignore newer settings.

## What's new in v2.14

- **Offline licensing.** You can [assign licenses to users or devices](offline.md#named-users-and-node-locked-devices-offline), offer floating licenses or combine the two. Floating leases now survive restarts. Choose **Offline verification only** to check existing activations without making new assignments.
- **License imports.** You can [upload a signed file on the Licenses page](offline.md#import-and-remove-license-files) while the server is running. The activation folder still works.
- **Online proxy.** RC4 can [reuse signed RSA and ML-DSA responses during outages](deployment.md#how-long-can-the-proxy-use-a-cached-response). The proxy saves each device's successful `Activate` response separately from `GetKey`.
- **Usage and reports.** You can set [local quotas and recurring allowances](usage.md#resetting-a-license-counter), collect offline feature events and export activity. You choose how long to keep the logs.
- **Deployment.** You can [run the server in Docker](../container/README.md) or pass a [signed configuration file](deployment.md#signed-configuration-file) to the executable. Existing installations can keep using the environment variable, `-config` or an embedded configuration.
- **Signing.** [ML-DSA](ml-dsa.md) is optional. Use the .NET 10 build if you're adding ML-DSA clients. Mixed mode lets existing RSA clients keep using their keys.

## Before you switch

1. Note the port, working directory, activation folder and **Cache File Folder** used by the running server. For a Windows service, check the service account and startup arguments too.
2. Stop v2.13. Back up the old program, signed configuration, activation files, `cache/` and `usage/` folders. Keep the configuration private.
3. If you use floating licenses, wait for the longest outstanding lease to expire before v2.14 grants new leases. v2.13 kept leases in memory, so the new server can't tell which ones are still in use.
4. If you bill for usage or enforce quotas, reconcile the old `usage/` records before accepting new requests. The server doesn't import them. [Local counters](usage.md#usage-based-licensing-offline) start from the signed or configured opening values. Check that these match the remaining balances.

## Start the new server

Extract the [v2.14 package](https://github.com/Cryptolens/license-server/releases) for your operating system and CPU. Keep the same working directory or update relative paths. For a [Windows service](deployment.md#existing-windows-services), make sure its executable path points to the new version.

In the 2.14 dashboard, **Cache File Folder** is now **Data folder**. Keep the existing path. If it was blank, the server uses its working directory. Give the server account write access there. The property `PathToCacheFolder` and environment variable `cryptolens_cachefolder` still work.

Start v2.14 with your [existing configuration](deployment.md#existing-installations). Open `http://localhost:8080` on the server host, using your configured port. Check the version and test a client that worked on v2.13.

| Your v2.13 setup | What to check |
| --- | --- |
| Offline RSA | Keep the activation files and old `cache/` in place. A current, matching cached response still works offline. For `Activate`, the device must already be listed. The old configuration can still contact Devolens if a response is missing or stale. |
| Online reverse proxy | While connected, run each client's usual `Activate` and `GetKey` requests. RC4 starts a new proxy cache because the old files don't identify the access token and original request. New activations and floating renewals still need a connection. |
| Local floating licenses | Confirm that a client can acquire a lease, verify the response with its existing RSA public key and release the lease. If you regenerate the configuration, [keep the same RSA response key](deployment.md#keep-your-existing-rsa-response-key). |

## When you generate a new configuration

Choose **2.14 RC** in the dashboard and check **Advanced settings** before replacing the old configuration.

- **Activation File Folder** starts blank. If you load files at startup, enter your existing folder, such as `licensefiles`. You can leave it blank if you only use [web uploads](offline.md#import-and-remove-license-files).
- A new **Offline** configuration keeps checks on the local server. [Import current signed licenses](offline.md#prepare-the-site) before switching. A missing license now returns a local error.
- **Log Retention (Days)** defaults to **90** for new configurations. Leave it blank or enter `0` to keep all history. The server deletes older key logs and feature events at startup and once an hour. [Export records you need](usage.md#exporting-activity) before shortening the period. Keeping your old configuration preserves its retention policy.
- If you're switching from RSA assignments to ML-DSA-only online licensing, [use a separate data folder](ml-dsa.md#moving-existing-assignments-to-ml-dsa-only-online).

## Backups and rollback

Keep the data folder. Its `license-service.sqlite` database holds uploaded licenses, assignments, floating leases, counter balances, logs and cached responses. Back up the whole folder with the server stopped. With Docker Compose, preserve the `license-data` volume. Keep a separate copy of the signed configuration and any activation files.

To roll back, stop v2.14, save its data and let outstanding leases expire. Reconcile any usage recorded since the upgrade. Restore the v2.13 program, configuration and folders from your backup, then test an existing client. v2.13 can't read assignments, uploads or balances from the new database.
