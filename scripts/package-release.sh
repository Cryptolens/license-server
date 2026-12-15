#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 2 || $# -gt 3 || ! $1 =~ ^(linux|win|osx)$ || ! $2 =~ ^[0-9][0-9A-Za-z.+-]*$ ]]; then
    echo "Usage: bash scripts/package-release.sh <linux|win|osx> <server version without v> [output directory]" >&2
    exit 2
fi

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
project="$repo/LicenseServer/LicenseServerCore.csproj"
platform=$1
version=$2
: "${LicenseServerMlDsaIssuerPublicKeyFile:?Set LicenseServerMlDsaIssuerPublicKeyFile to the Devolens issuer public PEM path}"
output=${3:-"$repo/artifacts"}
mkdir -p "$output"
output=$(cd "$output" && pwd)

executable=LicenseServer
extension=tar.gz
if [[ "$platform" == win ]]; then
    executable=LicenseServer.exe
    extension=zip
fi

for framework in net10.0 net6.0; do
    for architecture in x64 arm64; do
        runtime="$platform-$architecture"
        name="license-server-v${version}-${framework}-${runtime}"
        folder="$output/$name"
        archive="$folder.$extension"

        if [[ -e "$folder" || -e "$archive" ]]; then
            echo "Release output already exists: $folder or $archive" >&2
            exit 1
        fi

        dotnet publish "$project" --configuration Release --framework "$framework" \
            --runtime "$runtime" --self-contained true \
            -p:TargetFrameworks="$framework" -p:GeneratePackageOnBuild=false -p:LicenseServerOfficialBuild=true \
            -p:LicenseServerReleaseVersion="$version" -p:UseAppHost=true --output "$folder"

        cp "$repo/LICENSE" "$folder/LICENSE"
        if [[ "$platform" == win ]]; then
            test -f "$folder/$executable"
            (cd "$output" && zip -qr "$archive" "$name")
        else
            chmod +x "$folder/$executable"
            tar -czf "$archive" -C "$output" "$name"
        fi
        echo "Release archive: $archive"
    done
done
