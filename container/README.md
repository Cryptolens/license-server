# Run the license server with Docker

Use Docker Compose to build the server locally and test your application's licensing integration. For an air-gapped deployment, you can [package the image on a connected build machine](#packaging-an-offline-bundle) and test the same archive you plan to distribute.

| Host | What to use |
| --- | --- |
| Windows PC | Docker Desktop in **Linux containers** mode. [Windows setup](https://docs.docker.com/desktop/setup/install/windows-install/) |
| macOS, Intel or Apple silicon | Docker Desktop. Building from source selects the Mac's architecture. [Mac setup](https://docs.docker.com/desktop/setup/install/mac-install/) |
| Linux, x86-64 or Arm64 | Docker Engine with the Compose plugin. [Linux setup](https://docs.docker.com/compose/install/linux/) |
| Windows Server | Use the standalone [Windows service](https://github.com/Cryptolens/license-server#running-the-license-server-as-a-service), or run the container in a Linux VM. |

## 1. Prepare the image

**For a source build**, open a terminal in the repository's `container/` directory and continue to step 2. Docker embeds the Devolens issuer public key from `LicenseServer/ConfigurationIssuer.pem` when it builds the image.

**To test a packaged build**, verify its signature and checksum, then extract it into a fresh directory outside the source checkout. Run the following command from the extracted directory to load the image. [Verification and extraction commands](#verify-an-offline-bundle)

```sh
docker image load --input image.tar
```

The offline image is Linux x86-64. Docker Desktop can run it on an x64 Windows PC or Intel Mac. On Apple silicon, use the native source build or a Docker Desktop setup with AMD64 emulation. For offline Arm64 sites, use an x86-64 Docker host for the supplied bundle. [Docker Desktop emulation settings](https://docs.docker.com/desktop/settings-and-maintenance/settings/)

## 2. Set the configuration

On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose your setup and signing mode. Keep the server port at `8080` for the supplied Compose file.

For offline licensing, choose **Offline floating licenses** or **Offline named users or node-locked devices**. To use both, choose **Advanced configuration**, select **Offline** and turn on both options under **Local licensing**. Set **Maximum license file age (days)** to at least 1.

Select **Generate Configuration**. Create `site/licenses/` beside `compose.yaml` for the volume mount. It can stay empty. Choose **one** configuration source for the server.

- **Environment variable.** Select **Copy configuration string** and set `cryptolens_configurationstring` in the Compose environment to that value. You can use a deployment secret or the terminal commands below.
- **File.** Expand **Configuration file and installation instructions**, select **Download configuration file** and save it as `site/license-server-config.txt`. Leave `cryptolens_configurationstring` empty or unset so Compose uses the file. Check [file permissions](#site-settings-and-updates).

Both contain the same signed configuration. It may include private signing keys. Limit access to server administrators and keep the configuration out of source control.

<details>
<summary>Set the environment variable in a terminal</summary>

**Windows PowerShell** — Run the block, choose **Copy configuration string** in the dashboard when prompted and press Enter in PowerShell.

```powershell
& {
    Read-Host 'Copy the configuration string, then press Enter'
    $value = Get-Clipboard -Raw
    if ([string]::IsNullOrWhiteSpace($value)) { throw 'Copy the configuration string first.' }
    $env:cryptolens_configurationstring = $value.Trim()
}
```

**Linux or macOS** — Run this command in Bash. At the prompt, paste the configuration string and press Enter. The input stays hidden.

```bash
IFS= read -rs -n 131072 -p 'Paste the configuration string, then press Enter: ' cryptolens_configurationstring &&
    echo && [[ -n "$cryptolens_configurationstring" ]] &&
    export cryptolens_configurationstring
```

Start Compose from this same terminal. Use a deployment secret for subsequent container recreations.

</details>

### Load your licenses

Skip this step for the **Online reverse proxy**. For offline use, [download a signed `.skm` file](../docs/offline.md#prepare-the-site) for each license. Choose how you want to load it.

- **Upload through the web interface (recommended).** Set `LICENSE_SERVER_ADMIN_PASSWORD` in the Compose environment before starting the container. After startup, open **Licenses → Import License File**, choose the file, enter the administrator password and click **Import**. The `license-data` volume keeps uploads across restarts. To renew a license, upload a more recently signed file.
- **Load from a folder.** For automated deployments, keep the default activation folder and put the files in `site/licenses/` before startup. Replace these files on the host and restart the container to load changes. [Folder files take priority](../docs/offline.md#import-and-remove-license-files) over uploads for the same license.

Set `LICENSE_SERVER_ADMIN_PASSWORD` to manage named assignments even if you load licenses from a folder.

## 3. Start the server

```sh
docker compose up -d
```

Open `http://localhost:8080` on the host to check the server. Point clients to `http://<server-host>:8080`. For startup errors, run `docker compose logs --tail=50 license-server`.

## Test offline licensing

**Create and release a floating lease.** A loaded `.skm` file appears on **Licenses**. Its floating lease count stays at zero until a client requests a seat. From a Bash terminal on the Docker host, use a test license with one free seat. Substitute the product ID and license key shown on **Licenses**, and change port `8080` if you set `LICENSE_SERVER_PORT`.

```bash
curl 'http://localhost:8080/api/key/Activate' \
  --data-urlencode 'ProductId=YOUR_PRODUCT_ID' \
  --data-urlencode 'Key=YOUR_LICENSE_KEY' \
  --data-urlencode 'MachineCode=demo-floating-alex' \
  --data-urlencode 'FriendlyName=Alex (floating demo)' \
  --data 'SignMethod=1&FloatingTimeInterval=900'
```

Refresh **Licenses** on the same host and port, then expand the key. Under **Active Floating Leases**, **Alex (floating demo)** should have a 15-minute lease. Select **Release Floating Seat** and enter the administrator password. The row disappears, and the seat is immediately available for another request, including from Alex. The button works for both regular and overdraft leases. Applications can also release a lease with `Deactivate` and `Floating=true`.

**Check the reassignment delay.** Choose **Offline named users or node-locked devices** and set **Reassignment delay (days)** to `30` under **Advanced settings**. Start the server with the new configuration. On **Licenses**, assign a test user, then select **Remove Assignment** and confirm with the administrator password. **Seats in Cooldown** shows when you can reassign the license, 30 days after removal.

**Check a daily CI quota.** In the publisher dashboard, create `runs` on the license key with integer value `5`. On the same key, create `cryptolens_dobjreset` with string value `[{"Name":"runs","Freq":1,"Default":5}]`. Download a fresh signed `.skm` for that key and import it through **Licenses → Import License File**. If the license came from `site/licenses/`, replace the file there and run `docker compose up -d --force-recreate` instead.

Call `DecrementIntValueToKey` with the product ID, key, `Name=runs`, `IntValue=1`, `EnableBound=true` and `Bound=0`. Starting at five, the sixth call is denied. With this daily rule, the first counter read or change after midnight UTC restores the allowance. `Freq=30` schedules resets on days 30, 60, 90 and so on of the UTC year. Calendar-month resets are unsupported.

## Verify an offline bundle

Before extracting the archive, verify its signature with the public keyring for your release signing key. Distribute this keyring through a trusted channel. The examples below use `release-keys.gpg` and version `2.14.0-rc.4.2026-12-24`. Substitute the filename of the archive you built.

```sh
gpgv --keyring ./release-keys.gpg license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz.asc license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz
```

Then check the SHA-256 digest in the directory containing the download. Continue after both checks pass.

| Terminal | Checksum command |
| --- | --- |
| Windows PowerShell | `Get-FileHash .\license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz -Algorithm SHA256`. Compare the hash with the one in the `.sha256` file. |
| macOS Terminal | `shasum -a 256 -c license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz.sha256` |
| Linux | `sha256sum -c license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz.sha256` |

Extract the verified archive with your archive utility, or run the following for a first installation. The extracted folder contains `image.tar`, `compose.yaml`, this guide and an SPDX software inventory.

```sh
mkdir license-server
tar -xzf license-server-2.14.0-rc.4.2026-12-24-linux-amd64.tar.gz -C license-server
cd license-server
```

## Site settings and updates

- **Configuration file.** With the deployment variable unset or empty, Compose reads `site/license-server-config.txt`. Keep the file private and readable by container user ID `1654`. On Linux, `chmod 600 site/license-server-config.txt`, `setfacl -m u:1654:x site` and `setfacl -m u:1654:r site/license-server-config.txt` grant that access. For restricted license files, run `setfacl -R -m u:1654:rX site/licenses`.
- **Renewal and ports.** After updating a deployment secret, run `docker compose up -d`. After replacing a signed file, run `docker compose up -d --force-recreate`. An invalid or expired signed value stops the server. To change the host port, set `LICENSE_SERVER_PORT` before starting.
- **Activation folder.** Both the default `licensefiles` folder and `/licenses` read files mounted from `site/licenses/`. Web uploads stay in the database on the `license-data` volume.
- **Updates and storage.** Run one instance per license pool. Stop it with `docker compose stop`, extract the next verified bundle into the same folder, load its image, and start again. The named volume keeps the cache and `license-service.sqlite`, including floating leases and their expiry, assigned seats, activity history and counter balances. Keep the volume during upgrades. Running `docker compose down -v` deletes it.
- **First upgrade from in-memory floating seats.** Stop the old server and allow its outstanding floating leases to expire before issuing seats from the upgraded server. The old server has no persisted leases to import.

## Packaging an offline bundle

On a connected Linux build machine with Docker Compose, Buildx, Syft and GnuPG installed, set `SIGNING_KEY_FINGERPRINT` to the full fingerprint of your OpenPGP signing key. From the repository root, run the packaging script.

```sh
bash container/package.sh "$SIGNING_KEY_FINGERPRINT"
```

The script writes a versioned directory under `artifacts/` containing the Linux x86-64 archive, its detached signature and its SHA-256 checksum. The archive includes the image, Compose file and SPDX software inventory. For a test build, use a test signing key and pass `artifacts/test-only` as the second argument to choose a separate output directory.
