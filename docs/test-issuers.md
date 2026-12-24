# Custom test issuers

For dashboard-signed deployments, follow the [ML-DSA guide](ml-dsa.md). The following commands are for isolated test environments.

The dashboard handles signing for Devolens customers. For an isolated test issuer, build with `-p:LicenseServerMlDsaIssuerPublicKeyFile=/absolute/path/to/test-issuer-public.pem` and use the matching test keys on the issuing machine. The official release always uses the public key in `LicenseServer/ConfigurationIssuer.pem`. A package signed by a test issuer will fail verification on the official build.

The issuer commands sign trusted JSON exports or policy inputs. Run them with the same authorization you use to issue the corresponding RSA configurations and entitlements. Transfer the signed configuration privately because it includes the server's response private keys.

~~~sh
dotnet LicenseServer.dll --sign-offline-config offline-config.json config-issuer-private.pem license-server-config.txt
dotnet LicenseServer.dll --sign-offline-license license-claims.json publisher-private.pem entitlement.skm
~~~

Both commands create new files. The configuration JSON uses the normal configuration field names, including the fields below.

| Field | Value |
|---|---|
| OfflineMode | Must be true. |
| Port, CacheLength, ValidUntil | A valid port, positive entitlement freshness in days, and the configuration expiry in ISO 8601 format. |
| LocalFloatingServer, AllowLocalNodeLockedActivations | Enable one or both local licensing modes. |
| ActivationFiles, PathToCacheFolder | Use paths on the destination server. An administrator can also import the signed `.skm` file through the local dashboard. |
| MlDsaPublisherKey | Publisher's ML-DSA-44 public key as a SubjectPublicKeyInfo PEM string. |
| MlDsaPublisherId | A stable publisher identifier chosen by the trusted issuer. Keep it across publisher key rotations. |
| EnableMlDsaResponses | Enables ML-DSA responses by default. Strict mode always enables them. |
| MlDsaServerPrivateKey | The local server's ML-DSA-44 response private key in PKCS#8 PEM format. |
| MlDsaServerPublicKey | The matching ML-DSA-44 public key as a SubjectPublicKeyInfo PEM string. |
| ServerKey, OfflineRsaServerPublicKey | The local RSA response key's private and public XML values when RSA responses are enabled. |
| RSAPublicKey | For migrating a legacy named-assignment database, retain the previous configuration's publisher RSA public XML exactly as issued. Entitlement verification uses MlDsaPublisherKey. |

Keep the issuer and publisher private keys on the issuing machines. The entitlement input is the platform-independent license claims JSON, with Unix-second timestamps and the authoritative ProductId, Key, SignDate, Expires, Block, MaxNoOfMachines and ActivatedMachines fields. If issuing from an existing StringSign response, use the license JSON inside the Base64 LicenseKey field from an authenticated publisher source. Preserve its SignDate when re-signing that same entitlement. Freshness is checked on import and use against the configuration's cache lifetime.

The dashboard wraps each signed configuration envelope in a single Base64 string. License Server also accepts raw JSON from older exports and the issuer commands. The offline envelope formats are `MLDsaOfflineConfigV1` and `MLDsaOfflineLicenseV1`. The signature covers the exact payload bytes and uses the UTF-8 format name as the ML-DSA signing context. Client responses use `MLDsaV1` with an empty context.
