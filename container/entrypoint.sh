#!/bin/sh
set -eu

if [ "$#" -eq 0 ] && [ -z "${cryptolens_configurationstring:-}" ]; then
    config_file=${LICENSE_SERVER_CONFIG_FILE:-/run/secrets/license-server-config}
    if [ ! -r "$config_file" ]; then
        echo "Set cryptolens_configurationstring to the signed Configuration Data or provide a readable file at $config_file." >&2
        exit 1
    fi
    set -- -config-file "$config_file"
fi

exec dotnet /app/LicenseServer.dll "$@"
