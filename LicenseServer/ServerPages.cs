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

        public static void Serve(HttpListenerContext context, string configurationSource, DateTimeOffset? signedExpiry)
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
                    Field("Licenses in cache", Program.licenseCache.Count),
                    Field("Offline floating licenses", licenses),
                    Field("Offline floating machines", machines));

                WritePage(response, "/stats", "Statistics", Panel(null, counts));
            }
            else if (path.StartsWith("/licenses", StringComparison.OrdinalIgnoreCase))
            {
                var licenses = LicenseList(Program.licenseCache.Values, Program.LicenseFileErrors, Program.NamedAssignments);
                var change = context.Request.QueryString["change"];
                if (Program.NamedAssignments != null && (change == "assigned" || change == "released"))
                {
                    licenses.AddFirst(new XElement("p", new XAttribute("role", "status"),
                        change == "assigned" ? "Seat assigned." : "Seat released."));
                }
                licenses.AddFirst(new XElement("p", new XAttribute("class", "license-list-description"),
                    "This list shows the licenses currently loaded on this server."));
                WritePage(response, "/licenses", "Licenses", licenses);
            }
            else if (path.StartsWith("/report/floatingusage", StringComparison.OrdinalIgnoreCase))
            {
                WritePage(response, null, "Floating Usage", FloatingUsage(context));
            }
            else
            {
                WritePage(response, "/", "Overview", Overview(configurationSource, signedExpiry, Program.LicenseFileErrors.Count));
            }
        }

        internal static XElement Overview(string configurationSource, DateTimeOffset? signedExpiry, int licenseFileErrorCount)
        {
            var cacheLength = "Disabled";
            if (Program.cacheLength > 0)
            {
                cacheLength = Program.cacheLength == 1 ? "1 day" : Program.cacheLength + " days";
            }

            var settings = new XElement("dl", new XAttribute("class", "settings"),
                Field("Configuration source", configurationSource),
                Field("Offline mode", Program.attemptToRefresh ? "Disabled" : "Enabled"),
                Field("Local floating licensing", Program.localFloatingServer ? "Enabled" : "Disabled"),
                Field("Local node-locked assignments", Program.NamedAssignments == null ? "Disabled" : "Enabled"),
                Field("Cache length", cacheLength));

            if (signedExpiry.HasValue)
            {
                var expiryUtc = signedExpiry.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
                settings.Add(Field("Configuration expires", expiryUtc));
            }

            var server = new XElement("dl", new XAttribute("class", "settings"),
                Field("Version", Program.versionInfo),
                Field("Listening port", Program.port));

            var overview = new XElement("div", new XAttribute("class", "overview"),
                Panel("Configuration in Use", settings), Panel("Server", server));

            if (licenseFileErrorCount > 0)
            {
                var subject = licenseFileErrorCount == 1 ? "1 license file or folder" : $"{licenseFileErrorCount} license files or folders";
                overview.AddFirst(new XElement("p", new XAttribute("class", "startup-notice"),
                    $"{subject} could not be loaded at startup. ",
                    new XElement("a", new XAttribute("href", "/licenses#" + LicenseFileErrorsId), "View details")));
            }

            return overview;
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
                Field("Maximum machines", report.MaxNoOfMachines),
                Field("Available seats", report.MaxNoOfMachines - report.UsedFloatingLicenses));

            var events = report.Logs.Count == 0
                ? new XElement("p", "No floating license events in the last 24 hours.")
                : Table(new[] { "Time (UTC)", "Event", "Available seats", "Machine ID" }, report.Logs.Select(entry =>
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
