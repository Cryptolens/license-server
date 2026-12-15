# Run the license server with Docker

Use Docker Compose to build the server locally and test your application's licensing integration. For an air-gapped deployment, you can [package the image on a connected build machine](#packaging-an-offline-bundle) and test the same archive you plan to distribute.

| Host | What to use |
| --- | --- |
| Windows PC | Docker Desktop in **Linux containers** mode. [Windows setup](https://docs.docker.com/desktop/setup/install/windows-install/) |
| macOS, Intel or Apple silicon | Docker Desktop. Building from source selects the Mac's architecture. [Mac setup](https://docs.docker.com/desktop/setup/install/mac-install/) |
| Linux, x86-64 or Arm64 | Docker Engine with the Compose plugin. [Linux setup](https://docs.docker.com/compose/install/linux/) |
| Windows Server | Use the standalone [Windows service](https://github.com/Cryptolens/license-server#running-the-license-server-as-a-service), or run the container in a Linux VM. |

## 1. Prepare the image

**For a source build**, open a terminal in the repository's `container/` directory and provide the issuer **public** PEM before continuing to step 2. Compose embeds this key when it builds the image. Use the Devolens public key for Devolens-issued configurations or a separate test key for a local issuer.

```sh
export LicenseServerMlDsaIssuerPublicKeyFile=/absolute/path/to/issuer-public.pem
export LICENSE_SERVER_ISSUER_PEM_SHA256="$(openssl dgst -sha256 -r "$LicenseServerMlDsaIssuerPublicKeyFile" | cut -d ' ' -f 1)"
```

**To test a packaged build**, verify its signature and checksum, then extract it into a fresh directory outside the source checkout. Run the following command from the extracted directory to load the image. [Verification and extraction commands](#verify-an-offline-bundle)

```sh
docker image load --input image.tar
```

The offline image is Linux x86-64. Docker Desktop can run it on an x64 Windows PC or Intel Mac. On Apple silicon, use the native source build or a Docker Desktop setup with AMD64 emulation. For offline Arm64 sites, use an x86-64 Docker host for the supplied bundle. [Docker Desktop emulation settings](https://docs.docker.com/desktop/settings-and-maintenance/settings/)

## 2. Set the configuration

Select **Generate Configuration** on the License Server page and copy **Configuration Data**. Set the deployment secret `cryptolens_configurationstring` to that value. The default port and activation folder work as generated. To test offline licensing, put the signed `.skm` files for the site in `site/licenses/` beside `compose.yaml` before starting. [License Server page](https://app.cryptolens.io/extensions/LicenseServer)

Set `LICENSE_SERVER_ADMIN_PASSWORD` in the Compose environment and run `docker compose up -d` to enable administrator actions on **Licenses**. With a current signed configuration, a publisher public key and a positive cache length, administrators can import, replace and remove signed license uploads. The data volume stores uploads and assignments. Manage files placed in `site/licenses/` from that folder.

For offline seat tests, choose **Offline** and set a positive **Cache Length** in the signed configuration. Select **Enable Local Floating License Server** to issue and release floating leases. Select **Allow Local Node-Locked Activations** if you also want to assign named users or devices. Each mode can be tested independently.

<details>
<summary>Paste the configuration in a terminal</summary>

**Windows PowerShell** prompts for the value with the input hidden.

```powershell
$secret = Read-Host 'Paste Configuration Data' -AsSecureString
$env:cryptolens_configurationstring = [System.Net.NetworkCredential]::new('', $secret).Password
```

**macOS Terminal or Linux Bash** also accepts a hidden paste. Run the following, paste the value when prompted, and press Enter.

```sh
printf 'Paste Configuration Data: ' && IFS= read -rs cryptolens_configurationstring && echo && export cryptolens_configurationstring
```

The variable belongs to this terminal session. Use a deployment secret for subsequent container recreations.

</details>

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

**Check a named-seat cooldown.** Use a signed configuration with **Allow Local Node-Locked Activations** enabled and **Local Seat Reassignment (Days)** set to `30`. On **Licenses**, assign a test user, then select **Remove Assignment** and confirm with the administrator password. **Seats in Cooldown** shows a reuse time 30 days after the administrator removed the assignment, even if the user's last activation was weeks earlier.

**Check a daily CI quota.** In the publisher dashboard, create `runs` on the license key with integer value `5`. On the same key, create `cryptolens_dobjreset` with string value `[{"Name":"runs","Freq":1,"Default":5}]`. Download a fresh signed `.skm` for that key. Replace its file in `site/licenses/` and run `docker compose up -d --force-recreate`, or import the new file through **Licenses** if you manage it as an upload.

Call `DecrementIntValueToKey` with the product ID, key, `Name=runs`, `IntValue=1`, `EnableBound=true` and `Bound=0`. Starting at five, the sixth call is denied. With this daily rule, the first counter read or change after midnight UTC restores the allowance. `Freq=30` schedules resets on days 30, 60, 90 and so on of the UTC year. Calendar-month resets are unsupported.

## Verify an offline bundle

Before extracting the archive, verify its signature with the public keyring for your release signing key. Distribute this keyring through a trusted channel. The examples below use `release-keys.gpg` and version `2.14.0-rc.2.2026-12-10`. Substitute the filename of the archive you built.

```sh
gpgv --keyring ./release-keys.gpg license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz.asc license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz
```

Then check the SHA-256 digest in the directory containing the download. Continue after both checks pass.

| Terminal | Checksum command |
| --- | --- |
| Windows PowerShell | `Get-FileHash .\license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz -Algorithm SHA256`. Compare the hash with the one in the `.sha256` file. |
| macOS Terminal | `shasum -a 256 -c license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz.sha256` |
| Linux | `sha256sum -c license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz.sha256` |

Extract the verified archive with your archive utility, or run the following for a first installation. The extracted folder contains `image.tar`, `compose.yaml`, this guide and an SPDX software inventory.

```sh
mkdir license-server
tar -xzf license-server-2.14.0-rc.2.2026-12-10-linux-amd64.tar.gz -C license-server
cd license-server
```

## Site settings and updates

- **Configuration file.** With the deployment variable unset or empty, Compose reads `site/license-server-config.txt`. Keep the file private and readable by container user ID `1654`. On Linux, `chmod 600 site/license-server-config.txt`, `setfacl -m u:1654:x site` and `setfacl -m u:1654:r site/license-server-config.txt` grant that access. For restricted license files, run `setfacl -R -m u:1654:rX site/licenses`.
- **Renewal and ports.** After updating a deployment secret, run `docker compose up -d`. After replacing a signed file, run `docker compose up -d --force-recreate`. An invalid or expired signed value stops the server. To change the host port, set `LICENSE_SERVER_PORT` before starting.
- **Offline floating licenses.** Choose **Offline**, turn on **Enable Local Floating License Server**, and set a positive **Cache Length**. Both the default `licensefiles` folder and `/licenses` read the site's mounted license files.
- **Updates and storage.** Run one instance per license pool. Stop it with `docker compose stop`, extract the next verified bundle into the same folder, load its image, and start again. The named volume keeps the cache and `license-service.sqlite`, including floating leases and their expiry, assigned seats, activity history and counter balances. Keep the volume during upgrades. Running `docker compose down -v` deletes it.
- **First upgrade from in-memory floating seats.** Stop the old server and allow its outstanding floating leases to expire before issuing seats from the upgraded server. The old server has no persisted leases to import.

## Packaging an offline bundle

On a connected Linux build machine with Docker Compose, Buildx, Syft and GnuPG installed, set `SIGNING_KEY_FINGERPRINT` to the full fingerprint of your OpenPGP signing key and `LicenseServerMlDsaIssuerPublicKeyFile` to the Devolens ML-DSA configuration issuer public PEM path. From the repository root, run the packaging script.

```sh
bash container/package.sh "$SIGNING_KEY_FINGERPRINT"
```

The script writes a versioned directory under `artifacts/` containing the Linux x86-64 archive, its detached signature and its SHA-256 checksum. The archive includes the image, Compose file and SPDX software inventory. For a test build, use a test signing key and pass `artifacts/test-only` as the second argument to choose a separate output directory.
