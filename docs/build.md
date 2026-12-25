# Build and package the License Server

[Quick start](../README.md#quick-start) · [Release downloads](https://github.com/Cryptolens/license-server/releases) · [Docker builds](../container/README.md)

Run these commands from the repository root. You can build the server once and supply a different signed configuration at each site.

## Building the server yourself

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). [Set the configuration](../README.md#start-the-server) in the server process environment as `cryptolens_configurationstring`. Build the .NET 10 target, then launch the DLL from the output directory.

```sh
dotnet build LicenseServer/LicenseServerCore.csproj --configuration Release -p:TargetFrameworks=net10.0 -p:GeneratePackageOnBuild=false
cd LicenseServer/bin/Release/net10.0
dotnet LicenseServer.dll
```

If you use a [signed configuration file](deployment.md#signed-configuration-file), keep it outside the checkout and pass its path to the DLL.

```sh
dotnet LicenseServer.dll -config-file /path/to/license-server-config.txt
```

Relative paths for activation files and the data folder start at the working directory. For offline testing, set `LICENSE_SERVER_ADMIN_PASSWORD` before launch and [upload the signed files](offline.md#import-and-remove-license-files) on **Licenses**. If you configure an activation folder, create it before launch. You can also place the files there for automatic loading.

## Packaging self-contained builds

On every push to `master`, GitHub Actions reads the first entry in [release-versions.json](../release-versions.json), runs the tests, and uploads the Linux, Windows, and macOS archives to the workflow run. To set a new release version, insert a new entry at the top with a three-part version and a short description. For a dated release candidate, append `-rc.N.YYYY-MM-DD` to the version. If the version stays the same, CI builds another set for that commit and stores it with that workflow run.

The packages bundle .NET 10 or .NET 6 for x64 and ARM64. The platform appears in the filename as `linux`, `win`, or `osx`. Windows packages use `.zip`. Linux and macOS packages use `.tar.gz` to preserve the executable permissions. Prefer .NET 10 for new deployments. Microsoft no longer services .NET 6.

On a build machine with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Bash, `tar`, and `zip`, run the command for the platform you want to package.

On Windows, build the release archives in WSL using the .NET 10 SDK installed inside WSL. Keep both the checkout and the build output on the WSL Linux filesystem, for example `~/src/license-server` and its `artifacts/` directory. Paths under `/mnt/c` use the Windows filesystem. Packaging from the Linux filesystem preserves the executable permissions needed by the Linux and macOS launchers, including the Linux launchers in `binaries.zip`.

```bash
bash scripts/package-release.sh linux 2.14.0-rc.4.2026-12-24
bash scripts/package-release.sh win 2.14.0-rc.4.2026-12-24
bash scripts/package-release.sh osx 2.14.0-rc.4.2026-12-24
```

Use the actual server release version as the argument. Publish folders and archives go under `artifacts/`. The `scripts/package-linux.sh` command is also available for building Linux packages.

Copy the appropriate archive to the offline host and extract it. Keep the entire folder together. Each package includes its .NET runtime and requires a compatible host operating system. Linux builds require a glibc-based distribution with the [.NET native system dependencies](https://learn.microsoft.com/dotnet/core/install/linux).

Follow the [native startup instructions](../README.md#start-the-server) on the destination machine. For offline use, [transfer the activation files](offline.md). For a container image, follow the [Docker packaging and startup instructions](../container/README.md).

## Building the combined binaries.zip

CI also creates `binaries.zip`. It includes the legacy `net461/`, `net5.0/`, and `net6.0/` folders, plus the four self-contained Linux publish folders for the selected version. Linux users can run `dotnet LicenseServer.dll` from either legacy .NET folder if the matching runtime is installed. To use a bundled runtime, run `./LicenseServer` from the appropriate self-contained folder.

To build the ZIP locally, generate the Linux packages first and then run the archive script.

```bash
bash scripts/package-linux.sh 2.14.0-rc.4.2026-12-24
bash scripts/package-binaries.sh 2.14.0-rc.4.2026-12-24
```
