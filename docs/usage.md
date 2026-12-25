# Offline usage, feature events and reports

[Quick start](../README.md#quick-start) · [Offline imports and assignments](offline.md) · [Docker tests](../container/README.md#test-offline-licensing)

## Usage-based licensing offline

Every offline template supports usage-based licensing, including **Offline verification only**. Use a license counter when the whole team shares a balance. Use a machine counter when each assigned device has its own allowance.

[Prepare an offline installation](offline.md#prepare-the-site) and load a current signed license. Applications can use the following Data API methods on the local server.

| Operation | Shared license counter | Counter on an assigned machine |
| --- | --- | --- |
| Create | `AddDataObjectToKey` | `AddDataObjectToMachineCode` |
| Read current values | `ListDataObjectsToKey` | `ListDataObjectsToMachineCode` |
| Increase | `IncrementIntValueToKey` | `IncrementIntValueToMachineCode` |
| Decrease | `DecrementIntValueToKey` | `DecrementIntValueToMachineCode` |

Pass `ProductId` and `Key` for both scopes, and `MachineCode` for machine counters. Add returns the object ID. Increment and Decrement accept the ID or name and an `IntValue` amount. With `EnableBound=true`, the resulting value must be at or below `Bound` for an increment, or at or above it for a decrement. If the request is denied, the balance stays at its previous value.

The server initializes each license counter from its signed value and each new local counter from the application's opening value. SQLite preserves balances across restarts and license reimports.

For example, to give a customer 1,000 prepaid credits, create a data object named `credits` on the license key in Devolens. Set its integer value to `1000`, then download and import the signed license file. Before each operation, call `DecrementIntValueToKey` on the local server with the product ID, license key, `Name=credits`, `IntValue=1`, `EnableBound=true` and `Bound=0`. Proceed only if the server returns `Result=0`.

## Resetting a license counter

For five CI runs per day, create the following two data objects on the **same license key** in the publisher dashboard.

| Data object | Value to set |
| --- | --- |
| `runs` | Integer value `5` |
| `cryptolens_dobjreset` | String value `[{"Name":"runs","Freq":1,"Default":5}]` |

Download a fresh signed activation file for that key. Import it on **Licenses**, or replace the copy in the activation folder and restart the server. The offline server reads the reset rules included in the signed file. To disable resets for this key, set the rule's string value to `[]` and load a newly signed file.

For each run, call `DecrementIntValueToKey` with `Name=runs`, `IntValue=1`, `EnableBound=true` and `Bound=0`. Start the run only if the debit succeeds. On a fresh five-run allowance, five calls succeed and the sixth is denied. With `Freq=1`, the first counter read or change after midnight UTC restores the allowance once, including after downtime.

`Freq` accepts values from 1 through 366. A reset is due on UTC days of the year divisible by that number. For example, `Freq=30` selects days 30, 60, 90 and so on. The server has no calendar-month schedule for resetting on the first of every month. The schedule applies to matching license-key counters. Machine counters keep their own balances.

Importing a newer signed file updates the allowance for the current period by the quota difference. If three of five runs have been used, raising the quota to ten leaves seven. Reimporting the same file preserves those seven. A frequency change takes effect after the current period ends. **Export Activity** includes `CounterReset` and `CounterQuotaChanged` events for the affected data objects.

## Recording feature events offline

To measure which features customers use, have the application report each event explicitly. Recording an event does not deduct a credit. The [license activity export](#exporting-activity) covers license requests and assignment changes separately.

On the License Server configuration page, choose an offline setup. Under **Advanced settings**, enable **Allow Offline Feature Events**. Generate the configuration and restart the server with it. Applications can then post to `/api/ai/RegisterEvent` or `/api/ai/RegisterEvents` without a loaded license. Supply `ProductId` if you include a license key. Online servers forward these requests to Devolens.

After a build finishes, the application can send `curl -d "FeatureName=Build&EventName=Finished" http://localhost:8080/api/ai/RegisterEvent` from the server host. Use the server’s network address when reporting from another machine.

To download events from SQLite, open **Licenses**, select **Export Feature Events** and enter the administrator password. If you disable collection, existing events remain available until the [retention period](#retaining-local-logs) ends.

## Exporting activity

Set `LICENSE_SERVER_ADMIN_PASSWORD` before starting the server. Open **Licenses**, select **Export Activity**, enter the administrator password and select **Download**. Choose CSV for a spreadsheet or keep the default BSON format. Both formats contain the same events in recorded order.

For larger reports, select **ZIP of BSON files (large reports)**. Each file in the archive holds up to 20 MiB. If your Devolens dashboard includes **Offline Reports**, you can import these files there. The export page reports when there are no records or when a single record exceeds the limit.

Each row has a stable `Id`, UTC `Time`, `Event` and numeric `State`. The server uses Devolens key-log codes where available. For example, `2014` is a regular floating activation, `2015` is an overdraft activation and `2024` is a floating capacity denial. A renewal keeps the same state as a grant and appears as `Renew`.

For results without a hosted code, including `GetKey` and license imports, the server uses four local states. `-1` means success, `-2` means denied, `-3` means a server error and `-4` means the result is unknown.

`Product`, `LicenseKey` and `MachineCode` identify the license and device when available. Each record can include the signed limit (`MaxNoOfMachines`), the number of assigned users or devices (`NodeMachines`) and the number of active floating leases, including overdrafts (`FloatingMachines`). These values reflect the time of the request. `FloatingExpires` gives the lease expiry in UTC. A blank cell means the server recorded no value. A zero means it recorded a count of zero. For data object operations, `DOId` identifies the object and `DOIntValue` gives the integer amount.

The CSV prefixes formula-like identifiers and identifiers starting with an apostrophe with one extra apostrophe so spreadsheets display them as text. SQLite and the BSON export keep the original identifiers. BSON is a binary format without built-in encryption.

Each BSON export is a stream of BSON documents. The first document contains the report type in `format` and the schema version in `version`. Each following event uses the same field names as the CSV. Version 2 adds `NodeCooldown` to activity records and a persistent `EventId` to feature records, including rows saved by an earlier release. Timestamps use BSON UTC datetimes and event identifiers retain the same text or integer representation as the CSV. The last document contains `recordCount` so Devolens can detect an incomplete transfer.

## Retaining local logs

In the [2.14 dashboard](https://app.cryptolens.io/Extensions/LicenseServer?serverVersion=2.14), open **Advanced settings** and set **Log Retention (Days)**. New configurations default to **90 days** for both key logs and feature events. Leave the field blank or enter `0` to keep all history. Existing configurations keep their retention settings.

[Export any records you need](#exporting-activity) before applying a shorter limit. Generate a new configuration and restart the server. At startup and once an hour, the server deletes records older than the limit, measured from each event's UTC occurrence time. This includes records already in the database. The setting leaves license files, assignments, counter balances and the [proxy cache](deployment.md#how-long-can-the-proxy-use-a-cached-response) alone.
