# Run the license server with Docker

From a source checkout, Docker Compose builds the image and starts the server. The `.tar.gz` is for customers who need to take a prebuilt image to another machine, including an offline site.

| Host | What to use |
| --- | --- |
| Windows PC | Docker Desktop in **Linux containers** mode. [Windows setup](https://docs.docker.com/desktop/setup/install/windows-install/) |
| macOS, Intel or Apple silicon | Docker Desktop. Building from source selects the Mac's architecture. [Mac setup](https://docs.docker.com/desktop/setup/install/mac-install/) |
| Linux, x86-64 or Arm64 | Docker Engine with the Compose plugin. [Linux setup](https://docs.docker.com/compose/install/linux/) |
| Windows Server | Use the standalone [Windows service](https://github.com/Cryptolens/license-server#running-the-license-server-as-a-service), or run the container in a Linux VM. |

## 1. Get the server

**If you have the source checkout**, open a terminal in its `container/` directory and continue to step 2.

**If you received the offline bundle**, look for `license-server-2.13-container.3-linux-amd64.tar.gz` and its `.asc` and `.sha256` files. Your software vendor supplies them. The local preview is under `artifacts/test-only/` in the repository. Verify the bundle, extract it into a dedicated installation folder, and open a terminal there. Load the enclosed Docker image once per version. [Verification and extraction commands](#verify-an-offline-bundle)

```sh
docker image load --input image.tar
```

The offline image is Linux x86-64. Docker Desktop can run it on an x64 Windows PC or Intel Mac. On Apple silicon, use the native source build or a Docker Desktop setup with AMD64 emulation. For offline Arm64 sites, use an x86-64 Docker host for the supplied bundle. [Docker Desktop emulation settings](https://docs.docker.com/desktop/settings-and-maintenance/settings/)

## 2. Set the configuration

Select **Generate Configuration** on the License Server page and copy **Configuration Data**. Set the deployment secret `cryptolens_configurationstring` to that value. The default port and activation folder work as generated. If the site uses offline licenses, put the vendor-supplied `.skm` files in `site/licenses/` beside `compose.yaml` before starting. [License Server page](https://app.cryptolens.io/extensions/LicenseServer)

Set `LICENSE_SERVER_ADMIN_PASSWORD` in the Compose environment and run `docker compose up -d` to enable administrator actions on **Licenses**. With a current signed configuration, a publisher public key and a positive cache length, administrators can import, replace and remove signed license uploads. They can also manage seats if the publisher enabled local node-locked assignments. The existing data volume stores uploads and assignments. Continue managing files placed in `site/licenses/` from that folder.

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

## Verify an offline bundle

Before extracting the archive, verify its signature with the publisher's public keyring obtained through a trusted channel. This example uses a keyring saved locally as `release-keys.gpg`. For a local test, use the preview's `test-release-keys.gpg` in its place.

```sh
gpgv --keyring ./release-keys.gpg license-server-2.13-container.3-linux-amd64.tar.gz.asc license-server-2.13-container.3-linux-amd64.tar.gz
```

Then check the SHA-256 digest in the directory containing the download. Continue after both checks pass.

| Terminal | Checksum command |
| --- | --- |
| Windows PowerShell | `Get-FileHash .\license-server-2.13-container.3-linux-amd64.tar.gz -Algorithm SHA256`. Compare the hash with the one in the `.sha256` file. |
| macOS Terminal | `shasum -a 256 -c license-server-2.13-container.3-linux-amd64.tar.gz.sha256` |
| Linux | `sha256sum -c license-server-2.13-container.3-linux-amd64.tar.gz.sha256` |

Extract the verified archive with your archive utility, or run the following for a first installation. The extracted folder contains `image.tar`, `compose.yaml`, this guide and an SPDX software inventory.

```sh
mkdir license-server
tar -xzf license-server-2.13-container.3-linux-amd64.tar.gz -C license-server
cd license-server
```

## Site settings and updates

- **Configuration file.** With the deployment variable unset or empty, Compose reads `site/license-server-config.txt`. Keep the file private and readable by container user ID `1654`. On Linux, `chmod 600 site/license-server-config.txt`, `setfacl -m u:1654:x site` and `setfacl -m u:1654:r site/license-server-config.txt` grant that access. For restricted license files, run `setfacl -R -m u:1654:rX site/licenses`.
- **Renewal and ports.** After updating a deployment secret, run `docker compose up -d`. After replacing a signed file, run `docker compose up -d --force-recreate`. An invalid or expired signed value stops the server. To change the host port, set `LICENSE_SERVER_PORT` before starting.
- **Offline floating licenses.** Enable **Offline Mode** and **Enable Local Floating License Server** with a positive cache length. Both the default `licensefiles` folder and `/licenses` read the site's mounted license files.
- **Updates and storage.** Run one instance per license pool. Stop it with `docker compose stop`, extract the next verified bundle into the same folder, load its image, and start again. The named volume keeps the cache, usage records already written to disk, and the server database (`license-service.sqlite`). Active floating seats keep their expiry across restarts. Other pending in-memory changes reset on restart. Keep the volume during upgrades. Running `docker compose down -v` deletes it.
- **First upgrade from in-memory floating seats.** Stop the old server and allow its outstanding floating leases to expire before issuing seats from the upgraded server. The old server has no persisted leases to import.
