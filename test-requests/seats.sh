#!/usr/bin/env bash
set -euo pipefail

mode=${1:-}
action=${2:-activate}
case "$mode/$action" in
    floating/activate|floating/release) setting="Local Floating Licensing" ;;
    node-locked/activate|node-locked/release) setting="Local Node-Locked Assignments" ;;
    *) echo "Usage: bash seats.sh {floating|node-locked} [activate|release]" >&2; exit 2 ;;
esac

command -v python3 >/dev/null || { echo "Install Python 3 to read the license server's JSON responses." >&2; exit 1; }
base=${LICENSE_SERVER_URL:-http://localhost:8080}
base=${base%/}
case "${LICENSE_FORMAT:-RSA}" in
    RSA) signing='Sign=true&SignMethod=1' ;;
    MLDsaV1) signing='LicenseFormat=MLDsaV1' ;;
    *) echo "Use LICENSE_FORMAT=RSA or LICENSE_FORMAT=MLDsaV1." >&2; exit 2 ;;
esac
http=(curl --silent --show-error --connect-timeout 5 --max-time 30)
overview=$("${http[@]}" --fail "$base/")
if [[ $overview != *"<dt>$setting</dt><dd>Enabled</dd>"* ]]; then
    echo "Enable '$setting' in the signed configuration for $base before running this demo." >&2
    exit 1
fi

[[ -n ${PRODUCT_ID:-} ]] || read -r -p "Product ID from the Licenses page: " PRODUCT_ID
[[ -n ${LICENSE_KEY:-} ]] || read -r -p "License key: " LICENSE_KEY
license=(--data-urlencode "ProductId=$PRODUCT_ID" --data-urlencode "Key=$LICENSE_KEY")

key_request() {
    local method=$1 reply
    shift
    local format=()
    if [[ $method == Activate ]]; then format=(--data "$signing"); fi
    reply=$("${http[@]}" --fail "${license[@]}" "${format[@]}" "$@" "$base/api/key/$method")
    # Licensing errors can also have HTTP status 200.
    python3 -c 'import json, sys
reply = json.load(sys.stdin)
if reply.get("Result", reply.get("result")) != 0:
    sys.exit(reply.get("Message") or reply.get("message") or "License request failed.")' <<< "$reply"
}

if [[ $mode == floating ]]; then
    device=(--data-urlencode 'MachineCode=demo-floating-alex')
    if [[ $action == release ]]; then
        key_request Deactivate "${device[@]}" --data 'Floating=true'
        echo "Released Alex's demo floating lease."
    else
        key_request Activate "${device[@]}" --data-urlencode 'FriendlyName=Alex (floating demo)' --data 'FloatingTimeInterval=900'
        echo "Alex has a floating lease for 15 minutes."
    fi
else
    admin=${LICENSE_SERVER_ADMIN_PASSWORD:-}
    if [[ -z $admin ]]; then
        read -r -s -p 'Local administrator password: ' admin
        printf '\n' >&2
    fi
    assignment=assign
    if [[ $action == release ]]; then assignment=release; fi
    status=$(printf '%s' "$admin" | "${http[@]}" --output /dev/null --write-out '%{http_code}' \
        --data-urlencode 'password@-' --data-urlencode "productId=$PRODUCT_ID" --data-urlencode "key=$LICENSE_KEY" \
        --data-urlencode 'machineCode=demo-node-sam' --data-urlencode 'friendlyName=Sam (node-locked demo)' \
        --data "action=$assignment" "$base/licenses/assignments")
    case "$status" in
        303) ;;
        403) echo "Assignment denied. Check the administrator password and server settings." >&2; exit 1 ;;
        409) echo "Assignment declined. Check the license limit and reassignment delay on $base/licenses." >&2; exit 1 ;;
        *) echo "Unexpected HTTP status $status from the assignment form." >&2; exit 1 ;;
    esac
    if [[ $action == release ]]; then
        echo "Released Sam's demo assignment."
    else
        key_request Activate --data-urlencode 'MachineCode=demo-node-sam'
        echo "Sam is assigned and the node-locked activation succeeded."
    fi
fi
echo "View the license at $base/licenses"
