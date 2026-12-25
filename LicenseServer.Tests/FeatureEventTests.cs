using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        private static string FeatureCsv(ActivityLog log)
        {
            using var output = new StringWriter();
            log.ExportCsv(output, featureEvents: true);
            return output.ToString();
        }

        private static int Register(ActivityLog log, string form, bool batch = false)
        {
            var fields = HttpUtility.ParseQueryString(form);
            var method = batch ? APIMethod.RegisterEvents : APIMethod.RegisterEvent;
            var entry = ActivityEvent.Request(method, fields);
            var response = FeatureEvents.Register(log, entry, fields, batch, DateTimeOffset.UtcNow.AddDays(1));
            return (int)JObject.Parse(response)["Result"];
        }

        [Fact]
        public async Task ConcurrentRetriesStoreOneEventAndAnonymousSubmissionsRemainDistinct()
        {
            var log = new ActivityLog(DatabasePath);
            var id = Guid.NewGuid();
            string form = $"ProductId=7&Key=unloaded&MachineCode=runner&FeatureName=Build&EventName=Finished&Value=2&Currency=USD&Metadata=%3Dcell&ClientEventId={id}";
            var calls = Enumerable.Range(0, 6).Select(_ => Task.Run(() => Register(new ActivityLog(DatabasePath), form)));
            Assert.All(await Task.WhenAll(calls), result => Assert.Equal(0, result));
            var stored = Assert.Single(ReadCsv(FeatureCsv(log)));
            Assert.Equal(id.ToString(), stored["ClientEventId"]);
            Assert.Equal("unloaded", stored["LicenseKey"]);
            Assert.Equal("runner", stored["MachineCode"]);
            Assert.Equal("'=cell", stored["Metadata"]);
            Assert.Equal("2", stored["Value"]);
            Assert.Equal(stored["Time"], stored["ReceivedUtc"]);

            var reopened = new ActivityLog(DatabasePath);
            reopened.Initialize();
            Assert.Equal(0, Register(reopened, form));
            Assert.Equal(1, Register(reopened, form.Replace("unloaded", "different")));
            Assert.Equal(1, Register(reopened, form.Replace("Finished", "finished")));
            Assert.Equal(stored["Id"], Assert.Single(ReadCsv(FeatureCsv(reopened)))["Id"]);

            Assert.Equal(0, Register(log, "EventName=Started"));
            Assert.Equal(0, Register(log, "EventName=Started"));
            Assert.Equal(3, ReadCsv(FeatureCsv(log)).Count);
        }

        [Fact]
        public void BatchConflictsAndInvalidItemsRollBackTheEntireSubmission()
        {
            var log = new ActivityLog(DatabasePath);
            string id = Guid.NewGuid().ToString();
            var first = new JObject { ["ClientEventId"] = id, ["Time"] = 1700000000, ["FeatureName"] = "Compile" };
            var second = new JObject { ["EventName"] = "Finish", ["ClientEventId"] = Guid.NewGuid().ToString() };
            int Batch(params JObject[] items) => Register(log, "Events=" + HttpUtility.UrlEncode(new JArray(items).ToString()), true);

            Assert.Equal(0, Batch(first, first));
            Assert.Equal(0, Batch(first));
            var saved = Assert.Single(ReadCsv(FeatureCsv(log)));
            Assert.Equal("2023-11-14T22:13:20Z", saved["Time"]);
            Assert.NotEqual(saved["Time"], saved["ReceivedUtc"]);
            first["Time"] = 1700000001;
            Assert.Equal(1, Batch(second, first));
            Assert.Equal(1, Batch(second, new JObject { ["Time"] = long.MaxValue }));
            Assert.Equal(1, Batch(second, new JObject { ["EventName"] = new string('e', 101) }));
            Assert.Single(ReadCsv(FeatureCsv(log)));
            Assert.Equal(0, Batch(second));
            Assert.Equal(2, ReadCsv(FeatureCsv(log)).Count);
        }

        [Theory]
        [InlineData("Key=sample")]
        [InlineData("ProductId=other&Key=sample")]
        [InlineData("ClientEventId=00000000-0000-0000-0000-000000000000")]
        [InlineData("ClientEventId=invalid")]
        [InlineData("Value=2147483648")]
        public void RejectsInvalidFeatureEventFields(string form)
        {
            var log = new ActivityLog(DatabasePath);
            Assert.Equal(1, Register(log, form));
            Assert.Empty(ReadCsv(FeatureCsv(log)));
        }

        private static HttpListener StartFeatureListener(out Uri address)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            address = new Uri($"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/");
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add(address.AbsoluteUri);
            listener.Start();
            return listener;
        }

        [Fact]
        public async Task OfflineAndOnlineEventRoutesUseTheirOwnStoresAndAuditEveryRequestOnce()
        {
            var log = new ActivityLog(DatabasePath);
            using var local = StartFeatureListener(out var localUri);
            using var upstream = StartFeatureListener(out var origin);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = localUri };
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var logSetting = typeof(Program).GetProperty(nameof(Program.Activity), flags);
            var policySetting = typeof(Program).GetProperty(nameof(Program.OfflineFeatureEventsUntil), flags);
            var oldLog = Program.Activity;
            var oldExpiry = Program.OfflineFeatureEventsUntil;
            var oldRefresh = Program.attemptToRefresh;
            const string single = "/api/ai/RegisterEvent";
            const string batch = "/api/ai/RegisterEvents";
            const string json = "{\"ProductId\":8,\"Key\":\"unloaded\",\"FeatureName\":\"Build\",\"token\":\"private-test-token\"}";
            const string form = "Events=%5B%7B%22EventName%22%3A%22Started%22%7D%5D";

            async Task<int> Call(string path, string content, string contentType, HttpStatusCode status = HttpStatusCode.OK)
            {
                var accepting = local.GetContextAsync();
                using var body = new StringContent(content, Encoding.UTF8, contentType);
                var sending = client.PostAsync(path, body);
                var context = await accepting.WaitAsync(TimeSpan.FromSeconds(10));
                ActivityEvent activity = null;
                try { Program.ServeApiRequest(context, origin, ref activity); }
                finally { context.Response.Close(); }
                using var response = await sending;
                Assert.Equal(status, response.StatusCode);
                var result = JObject.Parse(await response.Content.ReadAsStringAsync());
                return (int)result["Result"];
            }

            var seen = new List<(string Path, string Body)>();
            using var stopping = new CancellationTokenSource();
            async Task ServeUpstream()
            {
                while (!stopping.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await upstream.GetContextAsync(); }
                    catch (HttpListenerException) when (stopping.IsCancellationRequested) { break; }
                    catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { break; }
                    using var reader = new StreamReader(context.Request.InputStream);
                    var route = context.Request.Url.PathAndQuery;
                    seen.Add((route, await reader.ReadToEndAsync()));
                    if (route == single)
                    {
                        context.Response.StatusCode = 307;
                        context.Response.RedirectLocation = "/event-receipt";
                    }
                    else if (route == single + "?redirect=other")
                    {
                        context.Response.StatusCode = 307;
                        context.Response.RedirectLocation = new Uri(localUri, "/event-receipt").AbsoluteUri;
                    }
                    else
                    {
                        var reply = Encoding.UTF8.GetBytes("{\"Result\":0,\"Message\":\"\"}");
                        context.Response.ContentLength64 = reply.Length;
                        await context.Response.OutputStream.WriteAsync(reply);
                    }
                    context.Response.Close();
                }
            }

            var serving = ServeUpstream();
            try
            {
                logSetting.SetValue(null, log);
                Program.attemptToRefresh = false;
                policySetting.SetValue(null, null);
                Assert.Equal(1, await Call(single, json, "application/json"));
                policySetting.SetValue(null, DateTimeOffset.UtcNow.AddMinutes(-1));
                Assert.Equal(1, await Call(batch, form, "application/x-www-form-urlencoded"));
                policySetting.SetValue(null, policy.ValidUntil);
                Assert.Equal(0, await Call(single, json, "application/json"));
                Assert.Equal(0, await Call(batch, form, "application/x-www-form-urlencoded"));
                Assert.Equal(1, await Call(single, "{", "application/json"));
                Assert.Equal(1, await Call(batch, "Events={}", "application/x-www-form-urlencoded"));
                Assert.Empty(seen);

                Program.attemptToRefresh = true;
                policySetting.SetValue(null, null);
                Assert.Equal(0, await Call(single, json, "application/json"));
                Assert.Equal(0, await Call(batch, form, "application/x-www-form-urlencoded"));
                Assert.Equal(1, await Call(single + "?redirect=other", json, "application/json", HttpStatusCode.BadGateway));
                Assert.Equal(new[] { (single, json), ("/event-receipt", json), (batch, form), (single + "?redirect=other", json) }, seen);

                var events = ReadCsv(FeatureCsv(log));
                Assert.Equal(2, events.Count);
                Assert.Equal("unloaded", events[0]["LicenseKey"]);
                Assert.Equal("Started", events[1]["EventName"]);
                var audit = Export(log);
                Assert.Equal(new[] { "-2", "-2", "-1", "-1", "-2", "-2", "-1", "-1", "-3" }, audit.Select(row => row["State"]));
                Assert.DoesNotContain("private-test-token", FeatureCsv(log) + ExportCsv(log));
            }
            finally
            {
                Program.attemptToRefresh = oldRefresh;
                policySetting.SetValue(null, oldExpiry);
                logSetting.SetValue(null, oldLog);
                // Stop can abort a pending accept before IsListening changes on Windows.
                stopping.Cancel();
                upstream.Stop();
                await serving.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }
}
