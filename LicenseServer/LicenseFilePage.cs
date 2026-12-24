using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Web;
using System.Xml.Linq;

namespace LicenseServer
{
    internal static partial class ServerPages
    {
        internal const string ImportPath = "/licenses/import";
        internal const string RemovePath = "/licenses/remove";
        internal const string ExportPath = "/licenses/export-activity";
        internal const string FeatureExportPath = "/licenses/export-feature-events";

        private static XElement ExportControl(bool featureEvents) => LicenseAction(featureEvents ? "Export Feature Events" : "Export Activity", new XElement("form",
            new XAttribute("id", featureEvents ? "feature-events-export" : "activity-export"), new XAttribute("class", "license-form"),
            new XAttribute("method", "post"), new XAttribute("action", featureEvents ? FeatureExportPath : ExportPath),
            new XElement("p", featureEvents ? "Download feature events submitted by applications." : "Download activity and seat counts recorded by this license server."),
            new XElement("label", "File format",
                new XElement("select", new XAttribute("name", "format"),
                    new XElement("option", new XAttribute("value", "bson"), "BSON"),
                    new XElement("option", new XAttribute("value", "csv"), "CSV"),
                    new XElement("option", new XAttribute("value", "bson-zip"), "ZIP of BSON files (large reports)"))),
            AdminPasswordField(), ActionFooter("Download")));

        internal static bool BeginActivityExport(HttpListenerContext context, ActivityLog log)
        {
            var request = context.Request;
            var response = context.Response;
            bool featureEvents = request.Url.AbsolutePath == FeatureExportPath;
            response.Headers[HttpResponseHeader.CacheControl] = "no-store";
            bool Reject(int status, string message)
            {
                WriteExportMessage(response, featureEvents, status, message);
                return false;
            }

            if (request.HttpMethod != "POST")
            {
                response.Headers["Allow"] = "POST";
                return Reject(405, "Submit the export form on the Licenses page.");
            }
            if (string.IsNullOrWhiteSpace(AdminPassword) || !IsLocalPost(request))
                return Reject(403, "Activity export requires local administration.");
            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return Reject(415, "Submit the export form on the Licenses page.");
            if (request.ContentLength64 < 1 || request.ContentLength64 > 16384)
                return Reject(413, "The form has an invalid size.");
            string format;
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                var form = HttpUtility.ParseQueryString(reader.ReadToEnd(), Encoding.UTF8);
                if (!PasswordMatches(AdminPassword, form["password"]))
                    return Reject(403, "The administrator password is incorrect.");
                format = form["format"];
            }

            // Requests without a format retain the original CSV behavior.
            if (format != null && format != "csv" && format != "bson" && format != "bson-zip")
                return Reject(400, "Choose BSON, CSV, or a ZIP of BSON files.");

            // The download owns this response. The license request loop can serve the next activation immediately.
            return System.Threading.ThreadPool.QueueUserWorkItem(_ => SendActivityDownload(response, log, featureEvents, format));
        }

        private static void WriteExportMessage(HttpListenerResponse response, bool featureEvents, int status, string message)
        {
            response.StatusCode = status;
            WritePage(response, "/licenses", featureEvents ? "Export Feature Events" : "Export Activity", Panel(null, new XElement("div",
                new XElement("p", message), new XElement("a", new XAttribute("href", "/licenses"), "Back to Licenses"))));
        }

        private static void SendActivityDownload(HttpListenerResponse response, ActivityLog log, bool featureEvents, string format)
        {
            try
            {
                var filename = featureEvents ? "feature-events" : "license-activity";
                if (format == "bson-zip")
                {
                    try
                    {
                        var exported = log.ExportBsonArchive(() =>
                        {
                            response.ContentType = "application/zip";
                            response.Headers["Content-Disposition"] = "attachment; filename=\"" + filename + ".zip\"";
                            response.SendChunked = true;
                            return response.OutputStream;
                        }, featureEvents);

                        if (!exported)
                            WriteExportMessage(response, featureEvents, 404, featureEvents
                                ? "There are no feature events to export."
                                : "There is no license activity to export.");
                    }
                    catch (ActivityLog.OversizedBsonRecordException exception)
                    {
                        WriteExportMessage(response, featureEvents, 422, exception.Message);
                    }

                    response.Close();
                    return;
                }

                if (format == "bson")
                {
                    response.ContentType = "application/bson";
                    filename += ".bson";
                }
                else
                {
                    response.ContentType = "text/csv; charset=utf-8";
                    filename += ".csv";
                }

                response.Headers["Content-Disposition"] = "attachment; filename=\"" + filename + "\"";
                response.SendChunked = true;
                if (format == "bson")
                    log.ExportBson(response.OutputStream, featureEvents);
                else
                {
                    using (var writer = new StreamWriter(response.OutputStream, new UTF8Encoding(true), 8192, true))
                        log.ExportCsv(writer, featureEvents);
                }
                response.Close();
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                log.ReportFailure();
                response.Abort();
            }
            catch (IOException) { response.Abort(); }
            catch (HttpListenerException) { response.Abort(); }
            catch (ObjectDisposedException) { }
        }

        private static XElement AdminPasswordField() => new XElement("label", "Administrator Password",
            new XElement("input", new XAttribute("type", "password"), new XAttribute("name", "password"),
                new XAttribute("autocomplete", "current-password"), new XAttribute("required", "required")));

        private static XElement LicenseAction(string label, XElement form, string buttonStyle = "btn-default")
        {
            return new XElement("details", new XAttribute("class", "license-action"),
                new XElement("summary", new XAttribute("class", "btn " + buttonStyle), label), form);
        }

        private static XElement ActionFooter(string label, string buttonStyle = "btn-primary")
        {
            return new XElement("div", new XAttribute("class", "action-footer"),
                new XElement("p", new XAttribute("class", "action-feedback"), new XAttribute("role", "status"), string.Empty),
                new XElement("div", new XAttribute("class", "action-buttons"),
                    new XElement("button", new XAttribute("type", "submit"), new XAttribute("class", "btn " + buttonStyle), label)));
        }

        private static XElement ImportLicenseControl()
        {
            var form = new XElement("form", new XAttribute("class", "license-form"), new XAttribute("id", "license-import"),
                new XAttribute("method", "post"), new XAttribute("action", ImportPath),
                new XElement("div", new XElement("label", "License File", new XElement("input", new XAttribute("type", "file"),
                    new XAttribute("accept", ".skm"), new XAttribute("name", "file"), new XAttribute("required", "required"),
                    new XAttribute("aria-describedby", "license-file-hint"))),
                    new XElement("small", new XAttribute("id", "license-file-hint"), "Choose a signed .skm file, up to 8 MiB.")),
                AdminPasswordField(),
                new XElement("p", "Uploads are saved in the local database and survive restarts. A newer file for the same product and license key replaces the previous import."),
                ActionFooter("Import"));

            var action = LicenseAction("Import License File", form, "btn-primary");
            action.SetAttributeValue("hidden", "hidden");
            return new XElement("div", action, new XElement("noscript", "Enable JavaScript to import a license file."));
        }

        private static XElement RemoveLicenseControl(LAKeyGeneral key)
        {
            if (string.IsNullOrWhiteSpace(AdminPassword)) return null;
            return LicenseAction("Remove Uploaded License",
                new XElement("form", new XAttribute("class", "license-form"), new XAttribute("method", "post"), new XAttribute("action", RemovePath),
                    new XElement("p", "Remove ", new XElement("code", key.Key), " from this server? Clients may still have previously signed responses."),
                    new XElement("input", new XAttribute("type", "hidden"), new XAttribute("name", "productId"), new XAttribute("value", key.ProductId)),
                    new XElement("input", new XAttribute("type", "hidden"), new XAttribute("name", "key"), new XAttribute("value", key.Key)),
                    AdminPasswordField(), ActionFooter("Remove License", "btn-danger")));
        }

        internal static void ManageLicenseFile(HttpListenerContext context, LocalLicenseFiles files)
        {
            var request = context.Request;
            var response = context.Response;
            var importing = request.Url.AbsolutePath == ImportPath;
            bool sentToStore = false;
            void Reject(int status, string message)
            {
                if (!sentToStore && request.HttpMethod == "POST")
                    Program.Activity?.TryRecord(new ActivityEvent(importing ? "ImportLicense" : "RemoveLicense", default(LAKeyGeneral)), KeyLogStates.Denied);
                response.StatusCode = status;
                if (importing || request.Headers["Accept"] == "text/plain")
                    WriteResponse(response, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message));
                else
                    WritePage(response, "/licenses", "Remove Uploaded License", Panel(null, new XElement("div",
                        new XElement("p", message), new XElement("a", new XAttribute("href", "/licenses"), "Back to Licenses"))));
            }

            if (files == null || string.IsNullOrWhiteSpace(AdminPassword) || (importing && !files.CanImport))
            {
                Reject(403, "License file management is unavailable.");
                return;
            }
            if (request.HttpMethod != "POST")
            {
                response.Headers["Allow"] = "POST";
                Reject(405, "Submit the form on the Licenses page.");
                return;
            }
            if (!IsLocalPost(request))
            {
                Reject(403, "Submit the form from this server.");
                return;
            }
            var mediaType = importing ? "application/octet-stream" : "application/x-www-form-urlencoded";
            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), mediaType, StringComparison.OrdinalIgnoreCase))
            {
                Reject(415, "Submit a license file or removal form from the Licenses page.");
                return;
            }
            if (request.ContentLength64 < 1 || request.ContentLength64 > (importing ? LocalLicenseFiles.MaxFileBytes : 16384))
            {
                Reject(413, importing ? "Choose a nonempty .skm file of up to 8 MiB." : "The form has an invalid size.");
                return;
            }

            string error;
            if (importing)
            {
                if (!PasswordMatches(AdminPassword, Uri.UnescapeDataString(request.Headers["X-Admin-Password"] ?? "")))
                {
                    Reject(403, "The administrator password is incorrect.");
                    return;
                }
                var filename = Uri.UnescapeDataString(request.Headers["X-License-Filename"] ?? "");
                using (var reader = new BinaryReader(request.InputStream))
                {
                    var bytes = reader.ReadBytes((int)request.ContentLength64);
                    if (bytes.Length != request.ContentLength64) { Reject(400, "The file was incomplete."); return; }
                    sentToStore = true;
                    error = files.Import(filename, bytes);
                }
            }
            else
            {
                using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                {
                    var form = HttpUtility.ParseQueryString(reader.ReadToEnd(), Encoding.UTF8);
                    if (!PasswordMatches(AdminPassword, form["password"]))
                    {
                        Reject(403, "The administrator password is incorrect.");
                        return;
                    }
                    if (!int.TryParse(form["productId"], NumberStyles.None, CultureInfo.InvariantCulture, out var product)
                        || string.IsNullOrWhiteSpace(form["key"]))
                    {
                        Reject(400, "Select the uploaded license to remove.");
                        return;
                    }
                    sentToStore = true;
                    error = files.Remove(new LAKeyGeneral { ProductId = product, Key = form["key"] });
                }
            }
            if (error != null)
            {
                Reject(409, error);
                return;
            }
            response.StatusCode = importing || request.Headers["Accept"] == "text/plain" ? 204 : 303;
            if (!importing) response.RedirectLocation = "/licenses?change=removed";
            response.Close();
        }
    }
}
