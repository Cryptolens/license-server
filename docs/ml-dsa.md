# ML-DSA license responses

[Quick start](../README.md#quick-start) · [Offline imports](offline.md) · [Custom test issuers](test-issuers.md)

## Requirements

Use the .NET 10 build of License Server 2.14 RC4 for ML-DSA-44. The [Linux container](../container/README.md) includes an ML-DSA-capable OpenSSL provider and the Devolens configuration issuer public key. For native installations, check [.NET provider support](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography#ml-dsa). Linux needs OpenSSL 3.5 or later with ML-DSA enabled. Windows uses CNG and needs an OS build with ML-DSA support. Use the Linux container on macOS.

On the [License Server page](https://app.cryptolens.io/Extensions/LicenseServer), choose **RSA and ML-DSA** for both client types or **ML-DSA only** to require ML-DSA for `Activate` and `GetKey`.

Under **Advanced settings**, set **Cache length (days)** to `0` if you want the online reverse proxy to contact Devolens for every check and stop when it can't connect. Use at least one day when the server manages licenses locally. Offline, **Maximum license file age (days)** must also be at least one day.

Select **Generate Configuration** and [start the server](../README.md#start-the-server) with the signed configuration string or file. The official build verifies ML-DSA-signed configurations with its built-in issuer public key. Give the configuration only to server administrators.

## Choose the client key

| Request | Key to use in the application |
| --- | --- |
| The server manages a floating lease or a named assignment | **ML-DSA response public key** from the configuration result |
| The server forwards the request to Devolens | **ML-DSA publisher public key** from the proxy configuration result or **Account Security → License Signing Keys** |

Leave **Generate New ML-DSA Response Key** off to keep an existing key. Existing RSA clients can [keep their RSA response key](deployment.md#keep-your-existing-rsa-response-key).

## Refreshing hosted ML-DSA licenses

**Online reverse proxy.** In RC4 the proxy checks with Devolens first, just as it does for RSA. If the connection fails or Devolens returns HTTP 502, 503 or 504, the proxy can return the original signed response to the same `GetKey` request or an `Activate` request for the same device. New activations and floating license renewals still need a connection.

The proxy keeps the latest response for each access token and license in `license-service.sqlite`. It stores `GetKey` separately from each device's `Activate` response. The URL and form data must match the original request. Before reusing a response, the proxy checks the publisher signature, product, key, license expiry, configuration expiry and age of the signature again.

A rejection or invalid signature clears the saved response for that request. A successful deactivation through the proxy clears that device's activation. If you remove a device in the dashboard, the proxy needs a fresh `GetKey` response with the machine limit and full device list to see the change. Set **Cache length (days)** to `0` to clear the publisher's saved proxy responses on startup and require a connection for every check.

If you're still running RC3, keep the cache length at one day or more. RC3 needs a connection for every forwarded ML-DSA check.

**Online with local licensing.** In **Advanced configuration**, choose **Online** and enable floating licenses, named assignments or both. For mixed clients, enable **Sign local responses with ML-DSA**. With **ML-DSA only**, the server already signs local responses with ML-DSA.

Before granting access, the server requests a fresh copy of the license from Devolens through `GetKey`. The client needs a token with **Get Key** permission that can read the key, machine limit and activated devices. Refreshing a snapshot does not activate a device in the hosted API.

### Outage recovery

A temporary connection failure or an upstream HTTP 502, 503 or 504 response can trigger fallback to a valid local snapshot for the same access token. A hosted rejection or invalid signature clears the snapshot for that token.

- **RSA and ML-DSA.** Imported activation files take priority for the licenses they cover. Online snapshots stay in memory while the snapshot and configuration are valid. After a restart, the server needs a fresh snapshot. RSA clients continue using the RSA path.
- **ML-DSA only.** Locally managed licenses use signed snapshots in `license-service.sqlite` in the cache folder. The server verifies the current publisher key and signature again before reuse, including after a restart. The snapshot, license and configuration must all be valid. This mode does not support local activation-file imports or the legacy RSA disk cache.

For named users and devices in ML-DSA-only mode, each token has its own verified snapshot. The signed claims must still match the latest verified state, excluding signing time. A newer permission change or signed block supersedes older snapshots.

<a name="moving-named-seats-to-ml-dsa-only-online"></a>

### Moving existing assignments to ML-DSA only online

Keep the existing RSA database for rollback. Its assignments use a different publisher identity. Choose a separate cache folder for ML-DSA-only online mode. The first refresh imports assignments from the hosted license. Recreate any assignments made only on the old server.

### Online configuration signatures

**Sign the configuration with ML-DSA** controls how the server verifies its configuration at startup. **Sign local responses with ML-DSA** controls what clients receive. The dashboard hides **Additional settings file** for ML-DSA-signed configurations.

- For mixed clients, enable **Sign the configuration with ML-DSA** and optionally set `LICENSE_SERVER_REQUIRE_ML_DSA_ONLINE_CONFIG=true` to enforce it. For an RSA-signed mixed configuration, leave the option off and the variable unset.
- **ML-DSA only** exports `MLDsaOnlyOnlineConfigV1`. To require this mode, set `LICENSE_SERVER_REQUIRE_ML_DSA_ONLY_ONLINE_CONFIG=true`. This rejects mixed, offline and legacy RSA configurations.

Leave `LICENSE_SERVER_REQUIRE_ML_DSA` disabled online. It requires strict offline mode. Client applications still connect to the server over HTTP.

## Issuing and running offline ML-DSA packages

1. Choose **Offline floating licenses** or **Offline named users or node-locked devices**. For both, choose **Advanced configuration**, select **Offline** and enable both options under **Local licensing**.
2. Select **ML-DSA only** and **Generate Configuration**. Transfer the signed configuration privately to the server.
3. As the account owner with License Server access, open **Manage activations** beside the key. Choose **ML-DSA-44** and **Download file only**. This creates an `MLDsaV1` file with signed authorization for offline import. Older `MLDsaOfflineLicenseV1` files remain supported.
4. Set `LICENSE_SERVER_ADMIN_PASSWORD`, [start the server](../README.md#start-the-server) and [upload the file](offline.md#import-and-remove-license-files) on **Licenses → Import License File**. For automatic loading, place the file in the configured activation folder before startup instead.

The signed configuration selects ML-DSA-only responses. Optionally set `LICENSE_SERVER_REQUIRE_ML_DSA=true` to require strict offline mode at startup.

For **RSA and ML-DSA** offline, choose **RSA Other languages** for the activation file. One RSA-signed file supports both client formats. Named assignments work on their own with floating licenses disabled.

## Response format and settings

| Environment setting | Default | Effect |
|---|---|---|
| `LICENSE_SERVER_ENABLE_RSA` | `true` | Allows the legacy `Activate` and `GetKey` response path, including forwarding to the upstream API. |
| `LICENSE_SERVER_ENABLE_ML_DSA` | The signed configuration's `EnableMlDsaResponses` setting | Overrides whether the server accepts `LicenseFormat=MLDsaV1` for local responses. Older configurations default to RSA. |

The server checks provider support and any required private signing key at startup. Requests for a disabled format return an error. If both formats are disabled, `Activate` and `GetKey` reject all requests.

The opt-in client sends a form POST to `/api/key/Activate` or `/api/key/GetKey` with `LicenseFormat=MLDsaV1` and the usual product, license and activation parameters. A successful response contains `result: 0`, `message`, `signedPayload` and `signature`. Both binary fields use standard padded Base64. The server uses pure ML-DSA-44 with an empty context to sign the exact decoded UTF-8 bytes of `signedPayload`. The client verifies those bytes before parsing the signed JSON fields.

- `format` is `MLDsaV1`.
- `algorithm` is `ML-DSA-44`.
- `keyId` is lowercase hexadecimal SHA-256 of the DER SubjectPublicKeyInfo of the pinned public key.
- `license` contains the platform-independent license claims. Check the requested `ProductId` and `Key`, then apply the application’s machine, lease and expiry rules.

Save the complete response to verify it offline. The algorithm used for a local response can differ from the one used to sign the activation file.
