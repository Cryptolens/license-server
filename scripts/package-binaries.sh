#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 || ! $1 =~ ^[0-9][0-9A-Za-z.+-]*$ ]]; then
    echo "Usage: bash scripts/package-binaries.sh <server version without v> [output directory]" >&2
    exit 2
fi

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
project="$repo/LicenseServer/LicenseServerCore.csproj"
version=$1
output=${2:-"$repo/artifacts"}
output=$(cd "$output" && pwd)
legacy_folders=(net461 net5.0 net6.0)
linux_folders=()

for framework in net10.0 net6.0; do
    for architecture in x64 arm64; do
        name="license-server-v${version}-${framework}-linux-${architecture}"
        if [[ ! -x "$output/$name/LicenseServer" ]]; then
            echo "Missing Linux publish folder: $output/$name. Run scripts/package-linux.sh first." >&2
            exit 1
        fi
        linux_folders+=("$name")
    done
done

for entry in binaries.zip "${legacy_folders[@]}"; do
    if [[ -e "$output/$entry" ]]; then
        echo "Release output already exists: $output/$entry" >&2
        exit 1
    fi
done

for framework in "${legacy_folders[@]}"; do
    folder="$output/$framework"
    publish_options=()
    if [[ "$framework" != net461 ]]; then
        # Keep the Windows launcher without targeting a RID for the portable DLL.
        publish_options=(
            -p:UseAppHost=true -p:DefaultAppHostRuntimeIdentifier=win-x64
            -p:UseLegacySqliteBundle=true
        )
    fi
    dotnet publish "$project" --configuration Release --framework "$framework" \
        --self-contained false -p:TargetFrameworks="$framework" -p:GeneratePackageOnBuild=false \
        -p:LicenseServerReleaseVersion="$version" "${publish_options[@]}" --output "$folder"

    test -f "$folder/LicenseServer.exe"
    cp "$repo/LICENSE" "$folder/LICENSE"
done

(cd "$output" && zip -qr binaries.zip "${legacy_folders[@]}" "${linux_folders[@]}")
echo "Combined release archive: $output/binaries.zip"
