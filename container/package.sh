#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 || ! $1 =~ ^([[:xdigit:]]{40}|[[:xdigit:]]{64})$ ]]; then
    echo "Usage: bash container/package.sh <OpenPGP signing key fingerprint> [output directory]" >&2
    exit 2
fi
signer=$1
here=$(cd -- "$(dirname -- "$0")" && pwd)
repo=$(dirname -- "$here")
image=$(docker compose -f "$here/compose.yaml" config --images)
bundle=license-server-${image##*:}-linux-amd64
output_root=${2:-"$repo/artifacts"}
output="$output_root/$bundle"
if [[ -e "$output" ]]; then
    echo "The release directory already exists: $output" >&2
    exit 1
fi

mkdir -p "$output_root"
work=$(mktemp -d "$output_root/.package-XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/payload" "$work/release"

: "${LicenseServerMlDsaIssuerPublicKeyFile:?Set LicenseServerMlDsaIssuerPublicKeyFile to the Devolens issuer public PEM path}"
issuer_sha256=$(sha256sum -- "$LicenseServerMlDsaIssuerPublicKeyFile")
docker buildx build --platform linux/amd64 --pull --load --tag "$image" \
    --build-arg "LICENSE_SERVER_RELEASE_VERSION=${image##*:}" \
    --build-arg "LICENSE_SERVER_ISSUER_PEM_SHA256=${issuer_sha256%% *}" \
    --secret "id=license_server_issuer_pem,src=$LicenseServerMlDsaIssuerPublicKeyFile" "$repo"
docker image save --output "$work/payload/image.tar" "$image"
SYFT_CHECK_FOR_APP_UPDATE=false syft scan "docker-archive:$work/payload/image.tar" \
    -o "spdx-json=$work/payload/sbom.spdx.json"
cp "$here/compose.yaml" "$here/README.md" "$work/payload/"
cp "$here/README.md" "$work/release/README.md"

archive="$bundle.tar.gz"
tar -czf "$work/release/$archive" -C "$work/payload" image.tar sbom.spdx.json compose.yaml README.md
(
    cd "$work/release"
    sha256sum "$archive" > "$archive.sha256"
    gpg --batch --local-user "$signer" --armor --detach-sign --output "$archive.asc" "$archive"
)

mv -T -- "$work/release" "$output"
echo "Offline archive: $output/$archive"
