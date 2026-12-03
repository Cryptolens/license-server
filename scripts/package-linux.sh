#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 || ! $1 =~ ^[0-9][0-9A-Za-z.+-]*$ ]]; then
    echo "Usage: bash scripts/package-linux.sh <server version without v> [output directory]" >&2
    exit 2
fi

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
project="$repo/LicenseServer/LicenseServerCore.csproj"
version=$1
output=${2:-"$repo/artifacts"}
mkdir -p "$output"
output=$(cd "$output" && pwd)

for framework in net10.0 net6.0; do
    for runtime in linux-x64 linux-arm64; do
        name="license-server-v${version}-${framework}-${runtime}"
        folder="$output/$name"
        archive="$folder.tar.gz"

        if [[ -e "$folder" || -e "$archive" ]]; then
            echo "Release output already exists: $folder or $archive" >&2
            exit 1
        fi

        dotnet publish "$project" --configuration Release --framework "$framework" \
            --runtime "$runtime" --self-contained true \
            -p:TargetFrameworks="$framework" -p:GeneratePackageOnBuild=false \
            -p:LicenseServerReleaseVersion="$version" -p:UseAppHost=true --output "$folder"

        cp "$repo/LICENSE" "$folder/LICENSE"
        chmod +x "$folder/LicenseServer"
        tar -czf "$archive" -C "$output" "$name"
        echo "Native Linux archive: $archive"
    done
done
