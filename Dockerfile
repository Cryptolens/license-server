FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS build
WORKDIR /src
COPY LicenseServer/LicenseServerCore.csproj LicenseServer/
RUN dotnet restore LicenseServer/LicenseServerCore.csproj -p:TargetFrameworks=net10.0
COPY LicenseServer/*.cs LicenseServer/ConfigurationIssuer.pem LicenseServer/
COPY LicenseServer/Web/ LicenseServer/Web/
ARG LICENSE_SERVER_RELEASE_VERSION
RUN dotnet publish LicenseServer/LicenseServerCore.csproj -c Release -f net10.0 --no-restore \
    -p:LicenseServerReleaseVersion="$LICENSE_SERVER_RELEASE_VERSION" \
    -p:LicenseServerOfficialBuild=true \
    -p:TargetFrameworks=net10.0 -p:GeneratePackageOnBuild=false -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0-resolute
RUN install -d -o app -g app /var/lib/license-server /var/lib/license-server/licensefiles \
    && ln -s /var/lib/license-server/licensefiles /licenses
WORKDIR /var/lib/license-server
COPY --from=build /out/ /app/
COPY LICENSE /app/LICENSE
COPY --chmod=755 container/entrypoint.sh /app/entrypoint.sh
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["/app/entrypoint.sh"]
