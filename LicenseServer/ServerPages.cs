using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Xml.Linq;

namespace LicenseServer
{
    internal static partial class ServerPages
    {
        private static readonly string Layout = Encoding.UTF8.GetString(ReadAsset("layout.html"));
        private static readonly byte[] Styles = ReadAsset("server.css");
        private static readonly byte[] LicenseActionsScript = ReadAsset("license-actions.js");
        private static readonly byte[] OpenSans = ReadAsset("OpenSans.ttf");
        private static readonly byte[] OpenSansLicense = ReadAsset("OpenSans-LICENSE.txt");
        private static readonly byte[] FullLogo = ReadAsset("DevolensFullLogo.svg");
        private static readonly byte[] CircleLogo = ReadAsset("DevolensCircleLogo.svg");
        private static readonly byte[] Favicon = ReadAsset("favicon.ico");

        public static bool TryServeAsset(HttpListenerContext context)
        {
            var response = context.Response;
            switch (context.Request.Url.LocalPath.ToLowerInvariant())
            {
                case "/assets/license-actions.js":
                    WriteResponse(response, "application/javascript; charset=utf-8", LicenseActionsScript);
                    return true;
                case "/assets/server.css":
                    WriteResponse(response, "text/css; charset=utf-8", Styles);
                    return true;
                case "/assets/opensans.ttf":
                    response.Headers[HttpResponseHeader.CacheControl] = "public, max-age=86400";
                    WriteResponse(response, "font/ttf", OpenSans);
                    return true;
                case "/assets/opensans-license.txt":
                    WriteResponse(response, "text/plain; charset=utf-8", OpenSansLicense);
                    return true;
                case "/assets/devolensfulllogo.svg":
                    WriteResponse(response, "image/svg+xml", FullLogo);
                    return true;
                case "/favicon.svg":
                    WriteResponse(response, "image/svg+xml", CircleLogo);
                    return true;
                case "/favicon.ico":
                    WriteResponse(response, "image/x-icon", Favicon);
                    return true;
                default:
                    return false;
            }
        }

        public static void Serve(HttpListenerContext context, string configurationSource, DateTimeOffset? signedExpiry, int? logRetentionDays = null)
        {
            var response = context.Response;
            var path = context.Request.Url.LocalPath;

            if (path.StartsWith("/stats", StringComparison.OrdinalIgnoreCase))
            {
                long licenses = 0;
                long machines = 0;
                if (Program.localFloatingServer)
                {
                    Program.FloatingLeases.GetActiveCounts(out licenses, out machines);
                }

                var counts = new XElement("dl", new XAttribute("class", "metrics"),
                    Field("Licenses in Cache", Program.licenseCache.Count),
                    Field("Offline Floating Licenses", licenses),
                    Field("Offline Floating Machines", machines));

                WritePage(response, "/stats", "Statistics", Panel(null, counts));
            }
            else if (path.StartsWith("/licenses", StringComparison.OrdinalIgnoreCase))
            {
                IEnumerable<LAResult> entries = Program.licenseCache.Values;
                if (Program.MlDsaOnlyOnline && Program.NamedAssignments != null)
                    entries = entries.Concat(Program.NamedAssignments.OnlineLicenses);

                var licenses = LicenseList(entries, Program.LicenseFileErrors, Program.NamedAssignments,
                    Program.LocalFiles, Program.localFloatingServer ? Program.FloatingLeases : null,
                    showOnlineLeases: Program.OnlineTrust != null);
                var change = context.Request.QueryString["change"];
                if (Program.NamedAssignments != null && (change == "assigned" || change == "released"))
                {
                    licenses.AddFirst(new XElement("p", new XAttribute("role", "status"),
                        change == "assigned" ? "Seat assigned." : "Assignment removed."));
                }
                if (Program.localFloatingServer && (change == "floating-released" || change == "floating-ended"))
                {
                    licenses.AddFirst(new XElement("p", new XAttribute("role", "status"),
                        change == "floating-released" ? "Floating seat released." : "This floating lease has already ended."));
                }
                if (change == "imported" || change == "removed")
                    licenses.AddFirst(new XElement("p", new XAttribute("role", "status"),
                        change == "imported" ? "License file imported." : "Uploaded license removed."));
                licenses.AddFirst(new XElement("div", new XAttribute("class", "license-toolbar"),
                    new XElement("p", new XAttribute("class", "license-list-description"),
                        Program.OnlineTrust != null && Program.localFloatingServer
                            ? "Loaded licenses and licenses with active local floating leases."
                            : "Licenses currently loaded on this server."),
                    string.IsNullOrWhiteSpace(AdminPassword) ? null : new XElement("div", new XAttribute("class", "license-toolbar-actions"),
                        Program.LocalFiles?.CanImport == true ? ImportLicenseControl() : null,
                        ExportControl(featureEvents: false), ExportControl(featureEvents: true))));
                licenses.Add(new XElement("script", new XAttribute("src", "/assets/license-actions.js"), new XAttribute("defer", "defer"), string.Empty));
                WritePage(response, "/licenses", "Licenses", licenses);
            }
            else if (path.StartsWith("/report/floatingusage", StringComparison.OrdinalIgnoreCase))
            {
                WritePage(response, null, "Floating Usage", FloatingUsage(context));
            }
            else
            {
                var floating = Program.localFloatingServer
                    ? Program.FloatingLeases.ActiveByExpiry(Program.OnlineTrust == null ? Program.licenseCache.Keys : null)
                    : null;
                WritePage(response, "/", "Overview", Overview(configurationSource, signedExpiry, Program.LicenseFileErrors.Count,
                    Program.NamedAssignments, floating, logRetentionDays));
            }
        }

        internal static XElement Overview(string configurationSource, DateTimeOffset? signedExpiry, int licenseFileErrorCount,
            NodeLockedAssignments named = null, IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> floating = null, int? logRetentionDays = null)
        {
            var cacheLength = "Disabled";
            if (Program.cacheLength > 0)
            {
                cacheLength = Program.cacheLength == 1 ? "1 day" : Program.cacheLength + " days";
            }

            var retention = "No limit";
            if (logRetentionDays > 0)
                retention = logRetentionDays == 1 ? "1 day" : logRetentionDays.Value.ToString(CultureInfo.InvariantCulture) + " days";

            var settings = new XElement("dl", new XAttribute("class", "settings"),
                Field("Configuration Source", configurationSource),
                Field("Offline Mode", Program.attemptToRefresh ? "Disabled" : "Enabled"),
                Field("Offline Feature Events", !Program.attemptToRefresh && Program.OfflineFeatureEventsUntil > DateTimeOffset.UtcNow ? "Enabled" : "Disabled"),
                Field("Local Floating Licensing", floating == null ? "Disabled" : "Enabled"),
                Field("Local Node-Locked Assignments", named == null ? "Disabled" : "Enabled"),
                Field("Cache Length", cacheLength),
                Field("Log Retention", retention));

            if (signedExpiry.HasValue)
            {
                var expiryUtc = signedExpiry.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
                settings.Add(Field("Configuration Expires", expiryUtc));
            }

            var server = new XElement("dl", new XAttribute("class", "settings"),
                Field("Version", Program.DisplayVersion),
                Field("Listening Port", Program.port));

            var overview = new XElement("div", new XAttribute("class", "overview"),
                Panel("Configuration in Use", settings), Panel("Server", server));

            if (Program.Activity?.Warning != null)
                overview.AddFirst(new XElement("p", new XAttribute("class", "startup-notice"), Program.Activity.Warning));

            if (floating != null)
                overview.Add(OverviewSeats(floating, floating: true));
            if (named != null)
                overview.Add(OverviewSeats(named.LocallyActivatedSeats(), floating: false));

            if (licenseFileErrorCount > 0)
            {
                var subject = licenseFileErrorCount == 1 ? "1 license file or folder" : $"{licenseFileErrorCount} license files or folders";
                overview.AddFirst(new XElement("p", new XAttribute("class", "startup-notice"),
                    $"{subject} could not be loaded at startup. ",
                    new XElement("a", new XAttribute("href", "/licenses#" + LicenseFileErrorsId), "View Details")));
            }

            return overview;
        }

        private static XElement OverviewSeats(IEnumerable<KeyValuePair<LAKeyGeneral, LocalSeat>> seats, bool floating)
        {
            const int limit = 5;
            var sample = seats.Take(limit + 1).ToList();
            var title = floating ? "Active Floating Leases" : "Recent Named-User Activations";
            var panel = new XElement("section", new XAttribute("class", "panel seat-overview"), new XElement("h2", title));
            if (sample.Count == 0)
            {
                panel.Add(new XElement("p", floating ? "No active floating leases." : "No current named-user assignments have activated on this server."));
                return panel;
            }

            var headers = new[] { "User or Device ID", "Friendly Name", "Product ID", "License Key",
                floating ? "Expires (UTC)" : "Last Activation (UTC)" };
            panel.Add(Table(headers, sample.Take(limit).Select(pair =>
            {
                var seat = pair.Value;
                var link = new XElement("a", new XAttribute("href", "/licenses#" + SeatSectionId(pair.Key, floating)),
                    new XElement("code", SeatText(pair.Key.Key)));
                return new XElement("tr", new XElement("td", SeatDeviceId(seat, floating)),
                    new XElement("td", SeatText(seat.Device.FriendlyName)), new XElement("td", pair.Key.ProductId),
                    new XElement("td", link), new XElement("td", LicenseDate(floating ? seat.Device.FloatingExpires : seat.LastActiveUtc, includeTime: true)));
            })));
            if (sample.Count > limit)
                panel.Add(new XElement("p", new XAttribute("class", "overview-more"), floating
                    ? $"Showing the next {limit} leases to expire. " : $"Showing the {limit} most recent activations. ",
                    new XElement("a", new XAttribute("href", "/licenses"), "View All Licenses")));

            return panel;
        }

        private static XElement FloatingUsage(HttpListenerContext context)
        {
            var query = context.Request.QueryString;
            var license = query["license"];
            if (!int.TryParse(query["productId"], out var productId) || productId <= 0 || string.IsNullOrWhiteSpace(license))
            {
                return Panel(null, new XElement("p", "This report requires the ", new XElement("code", "productId"),
                    " and ", new XElement("code", "license"), " query parameters."));
            }

            if (!Program.attemptToRefresh)
            {
                return Panel(null, new XElement("p", "Floating usage history comes from the online audit log. Offline mode is enabled."));
            }

            var cacheKey = new LAKey { ProductId = productId, Key = license, SignMethod = 1 };
            if (!Program.licenseCache.TryGetValue(cacheKey, out var cached))
            {
                cacheKey.SignMethod = 0;
                Program.licenseCache.TryGetValue(cacheKey, out cached);
            }

            var maxMachines = cached?.LicenseKey?.MaxNoOfMachines ?? 0;
            AuditLog report;
            try
            {
                report = AnalyticsMethods.GetAuditLog(productId, license, "", 24, maxMachines);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Floating usage audit log unavailable (" + ex.GetType().Name + ").");
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                return Panel(null, new XElement("p", "The server could not retrieve the online audit log."));
            }

            return FloatingUsageSummary(report);
        }

        internal static XElement FloatingUsageSummary(AuditLog report)
        {
            var capacity = new XElement("dl", new XAttribute("class", "metrics"),
                Field("Maximum Machines", report.MaxNoOfMachines),
                Field("Available Seats", report.MaxNoOfMachines - report.UsedFloatingLicenses));

            var events = report.Logs.Count == 0
                ? new XElement("p", "No floating license events in the last 24 hours.")
                : Table(new[] { "Time (UTC)", "Event", "Available Seats", "Machine ID" }, report.Logs.Select(entry =>
                    new XElement("tr",
                        new XElement("td", entry.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                        new XElement("td", entry.Action),
                        new XElement("td", entry.FreeSeatsRemaining),
                        new XElement("td", new XElement("code", entry.MachineId)))));

            return new XElement("div", Panel("Capacity", capacity), Panel("Events in the Last 24 Hours", events));
        }

        private static XElement Panel(string title, XElement content)
        {
            return new XElement(title == null ? "div" : "section", new XAttribute("class", "panel"),
                title == null ? null : new XElement("h2", title), content);
        }

        private static XElement Field(string label, object value)
        {
            return new XElement("div", new XElement("dt", label), new XElement("dd", value));
        }

        private static XElement Table(string[] headers, IEnumerable<XElement> rows)
        {
            return new XElement("div", new XAttribute("class", "scroll"),
                new XElement("table",
                    new XElement("thead", new XElement("tr", headers.Select(label =>
                        new XElement("th", new XAttribute("scope", "col"), label)))),
                    new XElement("tbody", rows)));
        }

        private static void WritePage(HttpListenerResponse response, string activePath, string title, XElement content)
        {
            WriteHtmlPage(response, title, content.ToString(SaveOptions.DisableFormatting), activePath);
        }

        internal static void WriteHtmlPage(HttpListenerResponse response, string title, string bodyHtml, string activePath = null)
        {
            XElement Link(string path, string label)
            {
                return new XElement("a", new XAttribute("href", path),
                    activePath == path ? new XAttribute("aria-current", "page") : null, label);
            }

            var navigation = new[] { Link("/", "Overview"), Link("/stats", "Statistics"), Link("/licenses", "Licenses") };
            var html = string.Format(CultureInfo.InvariantCulture, Layout, WebUtility.HtmlEncode(title),
                string.Concat(navigation.Select(link => link.ToString(SaveOptions.DisableFormatting))), bodyHtml);

            response.Headers[HttpResponseHeader.CacheControl] = "no-store";
            response.Headers["X-Frame-Options"] = "DENY";
            WriteResponse(response, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
        }

        private static byte[] ReadAsset(string name)
        {
            using (var stream = typeof(ServerPages).Assembly.GetManifestResourceStream("LicenseServer.Web." + name))
            using (var buffer = new MemoryStream())
            {
                if (stream == null)
                {
                    throw new InvalidOperationException("Missing license server asset: " + name);
                }

                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        private static void WriteResponse(HttpListenerResponse response, string contentType, byte[] body)
        {
            response.ContentType = contentType;
            response.ContentLength64 = body.Length;
            response.KeepAlive = false;
            response.OutputStream.Write(body, 0, body.Length);
        }
    }
}
