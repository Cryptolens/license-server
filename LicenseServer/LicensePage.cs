using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SKM.V3;

namespace LicenseServer
{
    internal static partial class ServerPages
    {
        private const string LicenseFileErrorsId = "license-file-errors";

        internal static XElement LicenseList(IEnumerable<LAResult> entries, IDictionary<string, string> fileErrors,
            NodeLockedAssignments named = null, LocalLicenseFiles localFiles = null, FloatingLeaseStore floating = null,
            bool showOnlineLeases = false)
        {
            var content = new XElement("div", new XAttribute("class", "license-list"));
            var floatingByLicense = floating?.GetActiveByLicense();
            var listed = new HashSet<LAKeyGeneral>();
            // A license can be cached in both signing formats. Display its newest copy.
            var licenses = entries.GroupBy(entry => new { entry.LicenseKey.ProductId, entry.LicenseKey.Key })
                .OrderBy(group => group.Key.ProductId).ThenBy(group => group.Key.Key, StringComparer.Ordinal);

            foreach (var group in licenses)
            {
                var key = new LAKeyGeneral { ProductId = group.Key.ProductId, Key = group.Key.Key };
                listed.Add(key);
                var leases = floatingByLicense?[key].ToList();
                if (named != null && named.TryGetFile(key, out var managed))
                    content.Add(LicenseCard(managed, named, localFiles, leases));
                else
                    content.Add(LicenseCard(group.OrderByDescending(item => item.SignDate)
                        .ThenByDescending(item => item.ActivationFileName != null).First(), null, localFiles, leases));
            }

            if (showOnlineLeases && floatingByLicense != null)
            {
                // Hosted refresh snapshots are token-bound. A persisted lease can be shown without
                // reading another caller's snapshot or claiming that its license is currently loaded.
                foreach (var group in floatingByLicense.Where(group => !listed.Contains(group.Key))
                    .OrderBy(group => group.Key.ProductId).ThenBy(group => group.Key.Key, StringComparer.Ordinal))
                {
                    content.Add(FloatingLeaseCard(group.Key, group.ToList()));
                }
            }

            if (!content.HasElements)
            {
                var message = new XElement("p", "No licenses are loaded on this server.");
                if (localFiles?.CanImport == true && (!Program.attemptToRefresh || named != null || floating != null))
                {
                    if (string.IsNullOrWhiteSpace(AdminPassword))
                        message.Add(" To enable uploads, set ", new XElement("code", "LICENSE_SERVER_ADMIN_PASSWORD"),
                            " in the server environment and restart the server.");
                    else
                        message.Add(" Select ", new XElement("strong", "Import License File"),
                            " to upload a signed .skm file. You can also load files from a configured activation folder at startup.");
                }

                content.Add(Panel(null, message));
            }

            if (localFiles != null && localFiles.Unavailable.Count > 0)
            {
                var uploads = new XElement("div");
                foreach (var pair in localFiles.Unavailable)
                {
                    uploads.Add(new XElement("section", new XElement("h3", localFiles.StoredName(pair.Key)),
                        new XElement("p", $"Product {pair.Key.ProductId} / ", new XElement("code", pair.Key.Key)),
                        new XElement("p", pair.Value), RemoveLicenseControl(pair.Key)));
                }
                content.Add(Panel("Uploads Not in Use", uploads));
            }

            if (fileErrors.Count > 0)
            {
                var errorPanel = Panel("Files That Could Not Be Loaded", Table(new[] { "File or Folder", "Reason" },
                    fileErrors.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new XElement("tr",
                        new XElement("td", Path.GetFileName(pair.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                        new XElement("td", pair.Value)))));
                errorPanel.SetAttributeValue("id", LicenseFileErrorsId);
                content.Add(errorPanel);
            }
            return content;
        }

        private static XElement FloatingLeaseCard(LAKeyGeneral key, List<LocalSeat> leases)
        {
            return new XElement("details", new XAttribute("class", "license-card"),
                new XElement("summary",
                    new XElement("span", new XElement("span", new XAttribute("class", "summary-label"), "License Key"),
                        new XElement("code", key.Key),
                        new XElement("span", new XAttribute("class", "license-seat-counts"), leases.Count + " floating")),
                    new XElement("span", new XElement("span", new XAttribute("class", "summary-label"), "Product ID"), key.ProductId),
                    new XElement("span", new XAttribute("class", "license-toggle"), "Details")),
                new XElement("div", new XAttribute("class", "license-body"), FloatingSeats(leases, key)));
        }

        private static XElement LicenseCard(LAResult entry, NodeLockedAssignments named, LocalLicenseFiles localFiles, List<LocalSeat> leases)
        {
            var license = entry.LicenseKey;
            var key = new LAKeyGeneral { ProductId = license.ProductId, Key = license.Key };
            var uploaded = localFiles?.IsUploaded(key) == true;
            XElement SummaryField(string label, object value) => new XElement("span",
                new XElement("span", new XAttribute("class", "summary-label"), label), value);

            var reserved = named?.ReservedSeats(key);
            var assignments = reserved?.Where(seat => !seat.ReusableAtUnixSeconds.HasValue).ToList();
            var cooldown = reserved?.Where(seat => seat.ReusableAtUnixSeconds.HasValue).ToList();
            var keySummary = SummaryField("License Key", new XElement("code", license.Key));
            var counts = new List<string>();
            if (assignments != null) counts.Add(assignments.Count + " assigned");
            if (cooldown?.Count > 0) counts.Add(cooldown.Count + " in cooldown");
            if (leases != null) counts.Add(leases.Count + " floating");
            if (counts.Count > 0)
                keySummary.Add(new XElement("span", new XAttribute("class", "license-seat-counts"), string.Join(" · ", counts)));

            var summary = new XElement("summary", keySummary,
                SummaryField("Product ID", license.ProductId),
                SummaryField("Expires", LicenseDate(license.Expires)),
                SummaryField("Source", entry.ActivationFileName == null ? "Server cache" :
                    (uploaded ? "Local database / " : "Folder / ") + entry.ActivationFileName),
                new XElement("span", new XAttribute("class", "license-toggle"), "Details"));

            var properties = new XElement("dl", new XAttribute("class", "license-properties"),
                Field("License ID", license.ID),
                Field("Created", LicenseDate(license.Created)),
                Field("Last Signed (UTC)", LicenseDate(entry.SignDate, includeTime: true)),
                Field("License Period (days)", license.Period),
                Field("Machine Limit", license.MaxNoOfMachines == 0 ? "Unlimited" : license.MaxNoOfMachines.ToString(CultureInfo.InvariantCulture)),
                Field("Trial Activation", license.TrialActivation ? "Enabled" : "Disabled"),
                Field("Blocked", license.Block ? "Yes" : "No"));
            if (license.Customer != null) properties.Add(Field("Customer ID", license.Customer.Id));
            if (license.GlobalId > 0) properties.Add(Field("Global License ID", license.GlobalId));

            return new XElement("details", new XAttribute("class", "license-card"), summary,
                new XElement("div", new XAttribute("class", "license-body"),
                    assignments == null ? null : AssignedSeats(assignments, cooldown, named, key, license.MaxNoOfMachines),
                    leases == null ? null : FloatingSeats(leases, key),
                    new XElement("section", new XElement("h2", "License Details"), properties),
                    LicenseFeatures(license), assignments == null ? DeviceActivations(license.ActivatedMachines) : null,
                    uploaded ? RemoveLicenseControl(key) : null));
        }

        private static XElement LicenseFeatures(LicenseKey license)
        {
            var flags = new[] { license.F1, license.F2, license.F3, license.F4, license.F5, license.F6, license.F7, license.F8 };
            var section = new XElement("section", new XElement("h2", "Features"),
                new XElement("ul", new XAttribute("class", "feature-flags"), flags.Select((enabled, index) =>
                    new XElement("li", new XAttribute("class", enabled ? "enabled" : "disabled"),
                        new XElement("strong", "F" + (index + 1)), enabled ? " On" : " Off"))));

            var named = license.DataObjects?.FirstOrDefault(item => item?.Name == "cryptolens_features");
            if (named == null) return section;

            section.Add(new XElement("h3", "Named Features"));
            try
            {
                using (var reader = new JsonTextReader(new StringReader(named.StringValue ?? "")) { MaxDepth = 64, DateParseHandling = DateParseHandling.None })
                {
                    var features = NamedFeatureList(JArray.Load(reader));
                    section.Add(features.HasElements ? features : new XElement("p", "None listed."));
                }
            }
            catch (JsonException)
            {
                section.Add(new XElement("p", "The named feature list could not be read."));
            }
            return section;
        }

        private static XElement NamedFeatureList(JArray entries)
        {
            var list = new XElement("ul", new XAttribute("class", "named-features"));
            foreach (var entry in entries)
            {
                if (entry.Type == JTokenType.String)
                {
                    list.Add(new XElement("li", (string)entry));
                }
                else if (entry is JArray bundle && bundle.Count == 2 && bundle[0].Type == JTokenType.String && bundle[1] is JArray children)
                {
                    list.Add(new XElement("li", (string)bundle[0], NamedFeatureList(children)));
                }
                else
                {
                    throw new JsonSerializationException("Invalid named feature.");
                }
            }
            return list;
        }

        private static XElement DeviceActivations(IEnumerable<ActivationData> devices)
        {
            var activations = (devices ?? Enumerable.Empty<ActivationData>())
                .Where(device => device != null
                    && device.Mid?.StartsWith("floating:", StringComparison.Ordinal) != true
                    && device.Mid?.StartsWith("floating-overdraft:", StringComparison.Ordinal) != true)
                .OrderBy(device => string.IsNullOrWhiteSpace(device.Mid))
                .ThenBy(device => device.Mid, StringComparer.Ordinal).ToList();

            var section = new XElement("section", new XElement("h2", $"Device Activations ({activations.Count})"));
            if (activations.Count == 0)
            {
                section.Add(new XElement("p", "No device activations listed in this license."));
                return section;
            }

            section.Add(Table(new[] { "Device ID", "Device Name", "Activated (UTC)" }, activations.Select(device =>
            {
                object deviceId = string.IsNullOrWhiteSpace(device.Mid) ? (object)"Not provided" : new XElement("code", SeatText(device.Mid));
                return new XElement("tr", new XElement("td", deviceId),
                    new XElement("td", SeatText(device.FriendlyName)),
                    new XElement("td", LicenseDate(device.Time, includeTime: true)));
            })));
            return section;
        }

        private static XElement AssignedSeats(List<LocalSeat> seats, List<LocalSeat> held, NodeLockedAssignments named, LAKeyGeneral key, int limit)
        {
            var sectionId = SeatSectionId(key);
            var adminEnabled = !string.IsNullOrWhiteSpace(AdminPassword);
            var error = adminEnabled ? named.CheckLicense(key, out _) : null;
            var canManage = adminEnabled && error == null;
            Func<LocalSeat, XElement> remove = null;
            if (canManage)
                remove = seat => RemoveAssignmentControl(key, seat, named.CooldownDays);

            var used = seats.Count + held.Count;
            return new XElement("section", new XAttribute("id", sectionId),
                new XElement("div", new XAttribute("class", "seat-heading"),
                    new XElement("h2", $"Assigned Users and Devices ({seats.Count})"),
                    canManage ? AssignSeatControl(key, sectionId) : null),
                error == null ? null : new XElement("p", error),
                limit > 0 ? new XElement("p", new XAttribute("class", "seat-note"),
                    $"{used} of {limit} node-locked seats in use. {Math.Max(0, limit - used)} available.") : null,
                seats.Count == 0 ? new XElement("p", "No one has been assigned a seat on this license.")
                    : SeatTable(seats, floating: false, remove: remove),
                held.Count == 0 ? null : SeatsInCooldown(held));
        }

        private static XElement SeatsInCooldown(List<LocalSeat> held)
        {
            return new XElement("details", new XAttribute("class", "seat-cooldown"),
                new XElement("summary", $"Seats in Cooldown ({held.Count})"),
                Table(new[] { "User or Device ID", "Friendly Name", "Available Again (UTC)" }, held.Select(seat =>
                {
                    var timestamp = seat.ReusableAtUnixSeconds.Value;
                    var available = timestamp > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? "After year 9999"
                        : DateTimeOffset.FromUnixTimeSeconds(timestamp).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    return new XElement("tr", new XElement("td", SeatDeviceId(seat, floating: false)),
                        new XElement("td", SeatText(seat.Device.FriendlyName)), new XElement("td", available));
                })));
        }

        private static XElement FloatingSeats(List<LocalSeat> seats, LAKeyGeneral key)
        {
            Func<LocalSeat, XElement> release = null;
            if (!string.IsNullOrWhiteSpace(AdminPassword))
                release = seat => ReleaseFloatingSeatControl(key, seat);

            return new XElement("section", new XAttribute("id", SeatSectionId(key, floating: true)),
                new XElement("h2", $"Active Floating Leases ({seats.Count})"),
                seats.Count == 0 ? new XElement("p", "No users or devices currently hold a floating lease.")
                    : SeatTable(seats, floating: true, remove: release));
        }

        private static XElement SeatDeviceId(LocalSeat seat, bool floating)
        {
            return floating || NodeLockedAssignments.ValidId(seat.Device.Mid)
                ? new XElement("code", SeatText(seat.Device.Mid)) : new XElement("span", "Not provided");
        }

        private static XElement SeatTable(List<LocalSeat> seats, bool floating, Func<LocalSeat, XElement> remove = null)
        {
            var columns = new List<string> { "User or Device ID", "Friendly Name", "Last Active (UTC)", floating ? "Expires (UTC)" : "Assigned (UTC)" };
            if (floating) columns.Add("Seat Type");
            if (remove != null) columns.Add("Action");
            return Table(columns.ToArray(), seats.Select(seat =>
            {
                var device = seat.Device;
                return new XElement("tr", new XElement("td", SeatDeviceId(seat, floating)),
                    new XElement("td", SeatText(device.FriendlyName)),
                    new XElement("td", seat.LastActiveUtc.HasValue ? LicenseDate(seat.LastActiveUtc, includeTime: true) : "Not recorded"),
                    new XElement("td", LicenseDate(floating ? device.FloatingExpires : device.Time, includeTime: true)),
                    floating ? new XElement("td", device is FloatingDevice lease && lease.IsOverdraft ? "Overdraft" : "Regular") : null,
                    remove == null ? null : new XElement("td", remove(seat)));
            }));
        }

        private static string SeatText(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "Not provided";
            try { return System.Xml.XmlConvert.VerifyXmlChars(value); }
            catch (System.Xml.XmlException) { return "Invalid text"; }
        }

        private static string LicenseDate(DateTime? value, bool includeTime = false)
        {
            if (!value.HasValue || value.Value == DateTime.MinValue || value.Value == new DateTime(1970, 1, 1))
                return "Not provided";

            var date = value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : value.Value;
            return date.ToString(includeTime ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}
