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

        private static XElement AssignmentControls(NodeLockedAssignments named, LAKeyGeneral key)
        {
            if (string.IsNullOrWhiteSpace(AdminPassword)) return null;
            var error = named.CheckLicense(key, out _);
            if (error != null) return new XElement("p", error);

            XElement Input(string name, string type, string value) => new XElement("input",
                new XAttribute("name", name), new XAttribute("type", type),
                value == null ? new XAttribute("required", "required") : new XAttribute("value", value));
            var password = Input("password", "password", null);
            password.SetAttributeValue("autocomplete", "current-password");
            return new XElement("section", new XElement("h2", "Manage assignments"),
                new XElement("p", named.CooldownDays == null ? "Assignments are permanent under this configuration."
                    : named.CooldownDays == 0 ? "Released seats can be reassigned immediately."
                    : $"Released seats can be reassigned after {named.CooldownDays} days."),
                new XElement("form", new XAttribute("method", "post"), new XAttribute("action", AssignmentPath),
                    new XAttribute("class", "assignment-form"),
                    Input("productId", "hidden", key.ProductId.ToString()), Input("key", "hidden", key.Key),
                    new XElement("label", "Named-user or device ID", Input("machineCode", "text", null)),
                    new XElement("label", "Administrator password", password),
                    new XElement("div", new XElement("button", new XAttribute("name", "action"), new XAttribute("value", "assign"), "Assign seat"),
                        named.CooldownDays.HasValue ? new XElement("button", new XAttribute("name", "action"),
                            new XAttribute("value", "release"), "Release seat") : null)));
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

        internal static void ManageAssignment(HttpListenerContext context, NodeLockedAssignments named)
        {
            var request = context.Request;
            var response = context.Response;
            string change;
            void Reject(int status, string message)
            {
                response.StatusCode = status;
                WritePage(response, "/licenses", "Manage assignments", Panel(null, new XElement("div",
                    new XElement("p", message), new XElement("a", new XAttribute("href", "/licenses"), "Back to licenses"))));
            }

            if (named == null || string.IsNullOrWhiteSpace(AdminPassword)) { Reject(403, "Local assignment management is disabled."); return; }
            if (request.HttpMethod != "POST") { response.Headers["Allow"] = "POST"; Reject(405, "Submit the form on the Licenses page."); return; }
            var origin = request.Headers["Origin"];
            if (request.Headers["Sec-Fetch-Site"] == "cross-site" || (origin != null &&
                (!Uri.TryCreate(origin, UriKind.Absolute, out var site) || !string.Equals(site.Authority, request.Url.Authority, StringComparison.OrdinalIgnoreCase)
                    || (site.Scheme != "http" && site.Scheme != "https"))))
            { Reject(403, "Submit the form from this server."); return; }
            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            { Reject(415, "Submit a URL-encoded form."); return; }
            if (request.ContentLength64 < 1 || request.ContentLength64 > 16384) { Reject(413, "The form has an invalid size."); return; }

            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                var form = HttpUtility.ParseQueryString(reader.ReadToEnd(), Encoding.UTF8);
                if (!PasswordMatches(AdminPassword, form["password"])) { Reject(403, "The administrator password is incorrect."); return; }
                change = form["action"];
                if (!int.TryParse(form["productId"], out var product) || string.IsNullOrEmpty(form["key"])
                    || (change != "assign" && change != "release"))
                { Reject(400, "Choose a license and assignment action."); return; }

                var key = new LAKeyGeneral { ProductId = product, Key = form["key"] };
                var error = named.Change(key, form["machineCode"], change == "release");
                if (error != null) { Reject(409, error); return; }
            }
            response.StatusCode = 303;
            response.RedirectLocation = change == "release" ? "/licenses?change=released" : "/licenses?change=assigned";
            response.Close();
        }
    }
}
