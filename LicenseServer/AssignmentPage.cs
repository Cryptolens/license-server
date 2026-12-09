using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Xml.Linq;

namespace LicenseServer
{
    internal static partial class ServerPages
    {
        internal const string AssignmentPath = "/licenses/assignments";
        private static string AdminPassword => Environment.GetEnvironmentVariable("LICENSE_SERVER_ADMIN_PASSWORD");

        private static string SeatSectionId(LAKeyGeneral key, bool floating = false)
        {
            // Return to the same license after a change without putting its key in the URL.
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key.Key));
                var prefix = floating ? "seats-floating" : "seats";
                return $"{prefix}-{key.ProductId}-{BitConverter.ToString(hash, 0, 12).Replace("-", "")}";
            }
        }

        private static XElement HiddenField(string name, object value) => new XElement("input",
            new XAttribute("type", "hidden"), new XAttribute("name", name), new XAttribute("value", value));

        private static XElement SeatForm(LAKeyGeneral key, string action, params XElement[] fields)
        {
            return new XElement("form", new XAttribute("class", "license-form"),
                new XAttribute("method", "post"), new XAttribute("action", AssignmentPath),
                HiddenField("productId", key.ProductId), HiddenField("key", key.Key), HiddenField("action", action),
                new XElement("p", new XAttribute("class", "action-license"), "License ", new XElement("code", key.Key),
                    " · Product ", key.ProductId), fields);
        }

        private static XElement AssignSeatControl(LAKeyGeneral key, string sectionId)
        {
            var hintId = sectionId + "-id-hint";
            return LicenseAction("Assign Seat", SeatForm(key, "assign",
                new XElement("div", new XElement("label", "User or Device ID",
                    new XElement("input", new XAttribute("name", "machineCode"), new XAttribute("type", "text"),
                        new XAttribute("maxlength", "2048"), new XAttribute("required", "required"), new XAttribute("aria-describedby", hintId))),
                    new XElement("small", new XAttribute("id", hintId), "Use the ID your application sends when this user or device activates.")),
                new XElement("label", "Friendly Name (optional)", new XElement("input", new XAttribute("name", "friendlyName"),
                    new XAttribute("type", "text"), new XAttribute("maxlength", "256"))),
                AdminPasswordField(),
                ActionFooter("Assign Seat")));
        }

        private static XElement RemoveAssignmentControl(LAKeyGeneral key, LocalSeat seat, int cooldownDays)
        {
            var id = seat.Device.Mid;
            var name = seat.Device.FriendlyName;
            var hasId = NodeLockedAssignments.ValidId(id);
            var question = hasId
                ? new XElement("p", "Remove the assignment for ", string.IsNullOrWhiteSpace(name) ? null : SeatText(name) + " ",
                    new XElement("code", SeatText(id)), "?")
                : new XElement("p", string.IsNullOrWhiteSpace(name) ? "Remove this assignment?" : $"Remove the assignment for {SeatText(name)}?");
            var reuse = cooldownDays == 0 ? "The seat is available again immediately."
                : $"The seat will still count toward the limit for {cooldownDays} {(cooldownDays == 1 ? "day" : "days")}.";
            return LicenseAction("Remove Assignment", SeatForm(key, "release", HiddenField("machineCode", id),
                question, new XElement("p", hasId ? "New activations for this ID will stop. " + reuse : reuse),
                AdminPasswordField(), ActionFooter("Remove Assignment", "btn-danger")), "btn-default btn-small");
        }

        private static XElement ReleaseFloatingSeatControl(LAKeyGeneral key, LocalSeat seat)
        {
            var device = seat.Device;
            var question = new XElement("p", "Release the floating seat held by ",
                string.IsNullOrWhiteSpace(device.FriendlyName) ? null : SeatText(device.FriendlyName) + " ",
                SeatDeviceId(seat, floating: true), "?");

            return LicenseAction("Release Floating Seat", SeatForm(key, "release-floating",
                HiddenField("leaseId", seat.FloatingLeaseId), question,
                new XElement("p", "The seat becomes available immediately. The device can request a new lease."),
                AdminPasswordField(), ActionFooter("Release Floating Seat", "btn-danger")), "btn-default btn-small");
        }

        internal static bool PasswordMatches(string expected, string supplied)
        {
            if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrEmpty(supplied)) return false;
            using (var sha = SHA256.Create())
            {
                var left = sha.ComputeHash(Encoding.UTF8.GetBytes(expected));
                var right = sha.ComputeHash(Encoding.UTF8.GetBytes(supplied));
                int difference = 0;
                for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
                return difference == 0;
            }
        }

        private static bool IsLocalPost(HttpListenerRequest request)
        {
            if (request.HttpMethod != "POST" || request.Headers["Sec-Fetch-Site"] == "cross-site") return false;
            var origin = request.Headers["Origin"];
            if (origin == null) return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var site) || (site.Scheme != "http" && site.Scheme != "https"))
                return false;

            // Host includes the browser-facing port. On Linux, HttpListenerRequest.Url can use the container port.
            var host = request.Headers["Host"];
            return string.Equals(site.Authority, host, StringComparison.OrdinalIgnoreCase)
                || (site.IsDefaultPort && string.Equals(site.Host + ":" + site.Port, host, StringComparison.OrdinalIgnoreCase));
        }

        internal static void ManageAssignment(HttpListenerContext context, NodeLockedAssignments named, FloatingLeaseStore floating)
        {
            var request = context.Request;
            var response = context.Response;
            string change = null;
            bool sentToStore = false;
            LAKeyGeneral key;
            string result;
            var dialogRequest = request.Headers["Accept"] == "text/plain";
            void Reject(int status, string message)
            {
                if (!sentToStore && request.HttpMethod == "POST")
                {
                    var action = change == "release" ? "RemoveAssignment" : change == "assign" ? "AssignSeat" : "ManageAssignments";
                    if (change == "release-floating") action = "ReleaseFloatingSeat";
                    Program.Activity?.TryRecord(new ActivityEvent(action, default(LAKeyGeneral)), KeyLogStates.Denied);
                }
                response.StatusCode = status;
                if (dialogRequest)
                    WriteResponse(response, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message));
                else
                {
                    var title = change == "assign" ? "Assign Seat" : change == "release" ? "Remove Assignment" : "License Seats";
                    if (change == "release-floating") title = "Release Floating Seat";
                    WritePage(response, "/licenses", title, Panel(null, new XElement("div",
                        new XElement("p", message), new XElement("a", new XAttribute("href", "/licenses"), "Back to Licenses"))));
                }
            }

            if (string.IsNullOrWhiteSpace(AdminPassword)) { Reject(403, "Local seat management is disabled."); return; }
            if (request.HttpMethod != "POST") { response.Headers["Allow"] = "POST"; Reject(405, "Submit the form on the Licenses page."); return; }
            if (!IsLocalPost(request))
            { Reject(403, "Submit the form from this server."); return; }
            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            { Reject(415, "Submit a URL-encoded form."); return; }
            if (request.ContentLength64 < 1 || request.ContentLength64 > 16384) { Reject(413, "The form has an invalid size."); return; }

            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                var form = HttpUtility.ParseQueryString(reader.ReadToEnd(), Encoding.UTF8);
                change = form["action"];
                if (!PasswordMatches(AdminPassword, form["password"])) { Reject(403, "The administrator password is incorrect."); return; }
                if (!int.TryParse(form["productId"], out var product) || string.IsNullOrEmpty(form["key"]))
                { Reject(400, "Choose a license."); return; }

                key = new LAKeyGeneral { ProductId = product, Key = form["key"] };
                if (change == "release-floating")
                {
                    if (floating == null) { Reject(403, "Local floating licensing is disabled."); return; }
                    if (!Guid.TryParseExact(form["leaseId"], "N", out var leaseId))
                    { Reject(400, "Choose a floating lease on the Licenses page."); return; }

                    sentToStore = true;
                    result = floating.ReleaseFromDashboard(key, leaseId) ? "floating-released" : "floating-ended";
                }
                else
                {
                    if (change != "assign" && change != "release") { Reject(400, "Choose a seat action."); return; }
                    if (named == null) { Reject(403, "Local assignment management is disabled."); return; }

                    sentToStore = true;
                    var error = named.Change(key, form["machineCode"], change == "release", form["friendlyName"]);
                    if (error != null) { Reject(409, error); return; }
                    result = change == "release" ? "released" : "assigned";
                }
            }

            response.StatusCode = dialogRequest ? 204 : 303;
            response.RedirectLocation = $"/licenses?change={result}#{SeatSectionId(key, floating: change == "release-floating")}";
            response.Close();
        }
    }
}
