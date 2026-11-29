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
            NodeLockedAssignments named = null)
        {
            var content = new XElement("div", new XAttribute("class", "license-list"));
            // A license can be cached in both signing formats. Display its newest copy.
            var licenses = entries.GroupBy(entry => new { entry.LicenseKey.ProductId, entry.LicenseKey.Key })
                .OrderBy(group => group.Key.ProductId).ThenBy(group => group.Key.Key, StringComparer.Ordinal);

            foreach (var group in licenses)
            {
                var key = new LAKeyGeneral { ProductId = group.Key.ProductId, Key = group.Key.Key };
                if (named != null && named.TryGetFile(key, out var managed))
                    content.Add(LicenseCard(managed, named));
                else
                    content.Add(LicenseCard(group.OrderByDescending(item => item.SignDate)
                        .ThenByDescending(item => item.ActivationFileName != null).First(), null));
            }

            if (!content.HasElements)
            {
                content.Add(Panel(null, new XElement("p", "No licenses are loaded on this server.")));
            }

            if (fileErrors.Count > 0)
            {
                var errorPanel = Panel("Files that could not be loaded", Table(new[] { "File or folder", "Reason" },
                    fileErrors.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new XElement("tr",
                        new XElement("td", Path.GetFileName(pair.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                        new XElement("td", pair.Value)))));
                errorPanel.SetAttributeValue("id", LicenseFileErrorsId);
                content.Add(errorPanel);
            }
            return content;
        }

        private static XElement LicenseCard(LAResult entry, NodeLockedAssignments named)
        {
            var license = entry.LicenseKey;
            var key = new LAKeyGeneral { ProductId = license.ProductId, Key = license.Key };
            XElement SummaryField(string label, object value) => new XElement("span",
                new XElement("span", new XAttribute("class", "summary-label"), label), value);

            var summary = new XElement("summary",
                SummaryField("License key", new XElement("code", license.Key)),
                SummaryField("Product ID", license.ProductId),
                SummaryField("Expires", LicenseDate(license.Expires)),
                SummaryField("Source", entry.ActivationFileName ?? "Server cache"),
                new XElement("span", new XAttribute("class", "license-toggle"), "Details"));

            var properties = new XElement("dl", new XAttribute("class", "license-properties"),
                Field("License ID", license.ID),
                Field("Created", LicenseDate(license.Created)),
                Field("Last signed (UTC)", LicenseDate(entry.SignDate, includeTime: true)),
                Field("License period (days)", license.Period),
                Field("Machine limit", license.MaxNoOfMachines == 0 ? "Unlimited" : license.MaxNoOfMachines.ToString(CultureInfo.InvariantCulture)),
                Field("Trial activation", license.TrialActivation ? "Enabled" : "Disabled"),
                Field("Blocked", license.Block ? "Yes" : "No"));
            if (license.Customer != null) properties.Add(Field("Customer ID", license.Customer.Id));
            if (license.GlobalId > 0) properties.Add(Field("Global license ID", license.GlobalId));

            return new XElement("details", new XAttribute("class", "license-card"), summary,
                new XElement("div", new XAttribute("class", "license-body"),
                    new XElement("section", new XElement("h2", "License details"), properties),
                    LicenseFeatures(license), DeviceActivations(named == null ? license.ActivatedMachines : named.Active(key), named != null),
                    named == null ? null : AssignmentControls(named, key)));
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

            section.Add(new XElement("h3", "Named features"));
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

        private static XElement DeviceActivations(IEnumerable<ActivationData> devices, bool managed)
        {
            var activations = (devices ?? Enumerable.Empty<ActivationData>())
                .Where(device => device != null
                    && device.Mid?.StartsWith("floating:", StringComparison.Ordinal) != true
                    && device.Mid?.StartsWith("floating-overdraft:", StringComparison.Ordinal) != true)
                .OrderBy(device => string.IsNullOrWhiteSpace(device.Mid))
                .ThenBy(device => device.Mid, StringComparer.Ordinal).ToList();

            var section = new XElement("section", new XElement("h2", (managed ? "Local assignments (" : "Device activations (") + activations.Count + ")"));
            if (activations.Count == 0)
            {
                section.Add(new XElement("p", managed ? "No users or devices are assigned." : "No device activations listed in this license."));
                return section;
            }

            section.Add(Table(new[] { "Device ID", "Device name", "Activated (UTC)" }, activations.Select(device =>
            {
                object deviceId = string.IsNullOrWhiteSpace(device.Mid) ? (object)"Not provided" : new XElement("code", device.Mid);
                if (managed && !NodeLockedAssignments.ValidId(device.Mid))
                {
                    deviceId = new XElement("span", "ID not provided. Seat reference ", new XElement("code", device.Mid));
                }
                return new XElement("tr", new XElement("td", deviceId),
                    new XElement("td", string.IsNullOrWhiteSpace(device.FriendlyName) ? "Not provided" : device.FriendlyName),
                    new XElement("td", LicenseDate(device.Time, includeTime: true)));
            })));
            return section;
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
