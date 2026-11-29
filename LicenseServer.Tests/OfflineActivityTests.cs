using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        private JObject Export(ActivityLog log)
        {
            using var output = new StringWriter();
            log.Export(output);
            return JObject.Parse(output.ToString());
        }

        private static JObject StoredEvent(ActivityLog log, JToken exported)
        {
            using var connection = log.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM activity_events WHERE event_id=$id";
            command.Parameters.AddWithValue("$id", (string)exported["Id"]);

            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            var row = new JObject();
            for (int i = 0; i < reader.FieldCount; i++)
                if (!reader.IsDBNull(i)) row[reader.GetName(i)] = JToken.FromObject(reader.GetValue(i));

            return row;
        }

        [Fact]
        public void ActivationHistoryPreservesIndependentLimitsOverdraftAndCooldown()
        {
            var file = FileWith(5, Now - 60, "one", "two", "three", "four", "five");
            var named = Open(file);
            var leases = floating;
            var log = new ActivityLog(DatabasePath);
            string Grant(string device, int allowance)
            {
                return leases.TryGrant(key.ProductId, key.Key, device, null, "private-endpoint", 300,
                    file.LicenseKey.MaxNoOfMachines, d => Helpers.FloatingResponseDevice(d).Mid, allowance,
                    new ActivityEvent("Activate", key, device) { File = file, LocalNodes = true });
            }
            for (int i = 1; i <= 5; i++) Assert.Equal("floating:f" + i, Grant("f" + i, 0));
            Assert.Equal("floating-overdraft:f6", Grant("f6", 2));
            Assert.Equal("floating-overdraft:f7", Grant("f7", 2));
            Assert.Null(Grant("f8", 2));
            Assert.Null(Grant("f6", 0));
            Assert.Equal("floating:f1", Grant("f1", 2));
            Assert.Equal("floating-overdraft:f7", Grant("f7", 2));

            leases = new FloatingLeaseStore(DatabasePath);
            named = Open(file);
            var machines = Verified(named.SignedResponse(key, true, null, leases))["ActivatedMachines"];
            Assert.Equal(12, machines.Count());
            Assert.Equal(2, machines.Count(m => ((string)m["Mid"]).StartsWith("floating-overdraft:")));
            Assert.Contains("Overdraft", ServerPages.LicenseList(new[] { file }, errors, named, floating: leases).ToString());
            var initial = Export(log);
            var seventh = initial["events"].First(e => (string)e["MachineCode"] == "f7");
            Assert.Equal(2015, (int)seventh["State"]);
            Assert.All(initial["events"].Where(e => (string)e["MachineCode"] == "f1"),
                e => Assert.Equal(2014, (int)e["State"]));
            Assert.Equal(5, (int)seventh["MaxNoOfMachines"]);
            Assert.Equal(5, (int)seventh["NodeMachines"]);
            Assert.Equal(7, (int)seventh["FloatingMachines"]);
            var storedGrant = StoredEvent(log, seventh);
            Assert.Equal(2, (int)storedGrant["max_overdraft"]);
            Assert.Equal(1, (int)storedGrant["is_overdraft"]);
            Assert.Equal(new[] { "Id", "Time", "Event", "Outcome", "State", "Product", "LicenseKey", "MachineCode",
                "FloatingExpires", "MaxNoOfMachines", "NodeMachines", "FloatingMachines" },
                ((JObject)seventh).Properties().Select(p => p.Name));
            Assert.Equal(new[] { "Activate", "Renew" }, initial["events"]
                .Where(e => (string)e["MachineCode"] == "f1").Select(e => (string)e["Event"]));
            Assert.NotNull((DateTime?)seventh["FloatingExpires"]);
            var denied = initial["events"].Single(e => (string)e["MachineCode"] == "f8");
            Assert.Equal("denied", (string)denied["Outcome"]);
            Assert.Equal(2024, (int)denied["State"]);
            Assert.Equal(7, (int)denied["FloatingMachines"]);
            Assert.DoesNotContain("private-endpoint", initial.ToString());

            policy.ReassignmentCooldownDays = 2;
            Assert.Null(named.Change(key, "one", true));
            Assert.True(leases.Release(key.ProductId, key.Key, "f1", new ActivityEvent("Deactivate", key, "f1")
                { File = file, LocalNodes = true }));
            using (var connection = log.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE floating_leases SET expires_at=1 WHERE machine_code='f2'";
                command.ExecuteNonQuery();
            }
            Assert.Equal("floating:f6", Grant("f6", 2));
            file = FileWith(8, Now - 5, "one");
            named = Open(file);
            Verified(named.SignedResponse(key, false, "two", leases));
            var final = Export(log);
            Assert.True(JToken.DeepEquals(seventh, final["events"].Single(e => (string)e["Id"] == (string)seventh["Id"])));
            var latest = final["events"].Last();
            Assert.Equal(2011, (int)latest["State"]);
            var release = final["events"].Single(e => (string)e["Event"] == "Deactivate");
            Assert.Equal(6011, (int)release["State"]);
            Assert.Equal(5, (int)release["MaxNoOfMachines"]);
            Assert.Equal(4, (int)release["NodeMachines"]);
            Assert.Equal(6, (int)release["FloatingMachines"]);
            Assert.All(final["events"].Where(e => (string)e["Event"] == "GetKey" || (string)e["Event"] == "AssignSeat"),
                e => Assert.Null(e["State"]));
            Assert.Equal(8, (int)latest["MaxNoOfMachines"]);
            Assert.Equal(4, (int)latest["NodeMachines"]);
            Assert.Equal(1, (int)StoredEvent(log, latest)["node_cooldown"]);
            Assert.Equal(5, (int)latest["FloatingMachines"]);
            Assert.Equal(final["events"].Count(), final["events"].Select(e => (string)e["Id"]).Distinct().Count());
            Assert.True(JToken.DeepEquals(final, Export(log)));
        }

        [Fact]
        public async Task ScopedCountersHonorBoundsAcrossConcurrentRequestsAndReimports()
        {
            var signedAt = Now - 60;
            var file = FileWithCounter(5, signedAt, 10, "alice", "bob");
            var named = Open(file);
            var cache = new Dictionary<LAKey, LAResult>();
            var files = FileStore(cache, named);
            Assert.Null(files.Import("sample.skm", Encoding.UTF8.GetBytes(file.Response)));
            var log = new ActivityLog(DatabasePath);
            JObject Call(string method, string arguments, string device = null)
            {
                var form = HttpUtility.ParseQueryString(arguments);
                string name = method + (device == null ? "ToKey" : "ToMachineCode");
                var route = Helpers.GetAPIMethod("/api/data/" + name);
                Assert.Equal(name, route.ToString());
                var activity = new ActivityEvent(name, key, device);
                return JObject.Parse(UsageCounters.Execute(log, activity, form, file, named, files, 30, policy.ValidUntil));
            }
            Assert.Equal(10, (int)Call("ListDataObjects", "")["DataObjects"].Single()["IntValue"]);
            var machine = Call("AddDataObject", "Name=runs&IntValue=2&CheckForDuplicates=true", "alice");
            long machineId = (long)machine["Id"];
            Assert.Equal(1, (int)Call("AddDataObject", "Name=runs&CheckForDuplicates=true", "alice")["Result"]);
            Assert.Equal(1, (int)Call("AddDataObject", "Name=runs", "unassigned")["Result"]);
            Assert.Empty(Call("ListDataObjects", "", "bob")["DataObjects"]);
            Assert.Equal(0, (int)Call("IncrementIntValue", "Name=runs&IntValue=3&EnableBound=true&Bound=5", "alice")["Result"]);
            Assert.Equal(1, (int)Call("DecrementIntValue", $"Id={machineId}&IntValue=4&EnableBound=true&Bound=2", "alice")["Result"]);
            Assert.Equal(0, (int)Call("DecrementIntValue", $"Id={machineId}&IntValue=3&EnableBound=true&Bound=2", "alice")["Result"]);
            Assert.Equal(1, (int)Call("IncrementIntValue", $"Id={machineId}&IntValue=1")["Result"]);
            var added = Call("AddDataObject", "Name=jobs&IntValue=-2&StringValue=private-payload");
            Assert.True((long)added["Id"] > 0);
            var requests = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
                (int)Call("IncrementIntValue", "Id=19&IntValue=2&EnableBound=true&Bound=20")["Result"])).ToArray();
            Assert.Equal(5, (await Task.WhenAll(requests)).Count(r => r == 0));
            file = FileWithCounter(5, signedAt + 15, 200, "alice");
            Assert.Null(files.Import("new.skm", Encoding.UTF8.GetBytes(file.Response)));
            files = FileStore(new Dictionary<LAKey, LAResult>(), Open());
            Assert.Equal(20, (int)Call("ListDataObjects", "Contains=runs")["DataObjects"].Single()["IntValue"]);
            Assert.Equal(2, (int)Call("ListDataObjects", "", "alice")["DataObjects"].Single()["IntValue"]);
            var export = Export(log);
            var decrement = export["events"].Single(e => (string)e["Event"] == "DecrementIntValueToMachineCode" && (string)e["Outcome"] == "success");
            Assert.Equal(8015, (int)decrement["State"]);
            Assert.Contains(export["events"], e => (string)e["Event"] == "DecrementIntValueToMachineCode" && (int?)e["State"] == 8025);
            Assert.Contains(export["events"], e => (string)e["Event"] == "IncrementIntValueToKey" && (int?)e["State"] == 8014);
            Assert.Contains(export["events"], e => (string)e["Event"] == "IncrementIntValueToKey" && (int?)e["State"] == 8024);
            Assert.Contains(export["events"], e => (string)e["Event"] == "AddDataObjectToKey" && (int?)e["State"] == 8011);
            Assert.Contains(export["events"], e => (string)e["Event"] == "ListDataObjectsToMachineCode" && (int?)e["State"] == 8013);
            var addDenials = export["events"].Where(e => (string)e["Event"] == "AddDataObjectToMachineCode" && (string)e["Outcome"] == "denied");
            Assert.Equal(8021, (int)addDenials.Single(e => (string)e["MachineCode"] == "alice")["State"]);
            Assert.Null((int?)addDenials.Single(e => (string)e["MachineCode"] == "unassigned")["State"]);
            Assert.Equal(machineId, (long)decrement["DOId"]);
            Assert.Equal(3, (int)decrement["DOIntValue"]);
            var storedDecrement = StoredEvent(log, decrement);
            Assert.Equal(5, (int)storedDecrement["value_before"]);
            Assert.Equal(2, (int)storedDecrement["value_after"]);
            Assert.Equal(-3, (int)storedDecrement["amount"]);
            var machineAdd = export["events"].Single(e => (int?)e["State"] == 8011 && (string)e["MachineCode"] == "alice");
            Assert.Equal(machineId, (long)machineAdd["DOId"]);
            Assert.Equal(2, (int)machineAdd["DOIntValue"]);
            var licenseAdd = export["events"].Single(e => (long?)e["DOId"] == (long)added["Id"]);
            Assert.Equal(-2, (int)licenseAdd["DOIntValue"]);
            Assert.Null(export["counters"]);
            Assert.DoesNotContain("private-payload", export.ToString());
            Assert.Null(files.Remove(key));
            Assert.Equal(1, (int)Call("IncrementIntValue", "Id=19&IntValue=1")["Result"]);
        }

        [Fact]
        public void AuditWriteFailureRollsBackMutationsButAllowsReadOnlyChecks()
        {
            var file = FileWithCounter(2, Now - 10, 3, "alice");
            var log = new ActivityLog(DatabasePath);
            var named = new NodeLockedAssignments(DatabasePath, policy, new[] { file }, errors, log);
            var files = FileStore(new Dictionary<LAKey, LAResult> { [new LAKey { ProductId = 7, Key = "sample", SignMethod = 1 }] = file }, named);
            using (var connection = log.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TRIGGER reject_event BEFORE INSERT ON activity_events BEGIN SELECT RAISE(ABORT,'test failure'); END";
                command.ExecuteNonQuery();
            }
            Assert.Throws<SqliteException>(() => named.Change(key, "bob", false));
            Assert.Throws<SqliteException>(() => floating.TryGrant(7, "sample", "extra", null, null, 120, 2, _ => "ok"));
            Assert.Empty(floating.GetActive(7, "sample"));
            Assert.Single(named.Active(key));
            Verified(named.SignedResponse(key, true, null, floating));
            Assert.NotNull(log.Warning);
            Assert.Throws<SqliteException>(() => UsageCounters.Execute(log, new ActivityEvent("IncrementIntValueToKey", key),
                HttpUtility.ParseQueryString("Id=19&IntValue=1"), file, named, files, 30, policy.ValidUntil));
            var result = UsageCounters.Execute(log, new ActivityEvent("ListDataObjectsToKey", key),
                new NameValueCollection(), file, named, files, 30, policy.ValidUntil);
            Assert.Equal(3, (int)JObject.Parse(result)["DataObjects"].Single()["IntValue"]);
        }

        [Fact]
        public async Task ActivityDownloadRequiresTheAdministratorAndReturnsStableJson()
        {
            var log = new ActivityLog(DatabasePath);
            log.TryRecord(new ActivityEvent("GetKey", key), "success");
            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);
            var password = Guid.NewGuid().ToString("N");
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://localhost:{port}/") };

            async Task<HttpResponseMessage> Download(string supplied, bool crossSite = false)
            {
                var accepted = listener.GetContextAsync();
                using var request = new HttpRequestMessage(HttpMethod.Post, ServerPages.ExportPath);
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = supplied });
                if (crossSite) request.Headers.TryAddWithoutValidation("Origin", "https://other.example");
                var sending = client.SendAsync(request);
                var context = await accepted.WaitAsync(TimeSpan.FromSeconds(10));
                if (!ServerPages.BeginActivityExport(context, log)) context.Response.Close();
                return await sending;
            }
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                using var disabled = await Download(password);
                Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
                Environment.SetEnvironmentVariable(variable, password);
                using var denied = await Download("incorrect");
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                using var crossSite = await Download(password, true);
                Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
                using var download = await Download(password);
                Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                Assert.Equal("attachment", download.Content.Headers.ContentDisposition.DispositionType);
                Assert.True(download.Headers.CacheControl.NoStore);
                var text = await download.Content.ReadAsStringAsync();
                Assert.DoesNotContain(password, text);
                Assert.Contains("\n  \"events\": [", text);
                var audit = JObject.Parse(text);
                Assert.Equal(new[] { "schemaVersion", "events" }, audit.Properties().Select(p => p.Name));
                Assert.Equal(2, (int)audit["schemaVersion"]);
                var check = (JObject)audit["events"].Single();
                Assert.Equal(new[] { "Id", "Time", "Event", "Outcome", "Product", "LicenseKey" },
                    check.Properties().Select(p => p.Name));
                Assert.True(Guid.TryParse((string)check["Id"], out _));
                using var second = await Download(password);
                Assert.True(JToken.DeepEquals(JObject.Parse(text), JObject.Parse(await second.Content.ReadAsStringAsync())));
            }
            finally { Environment.SetEnvironmentVariable(variable, previous); }
        }

        [Fact]
        public async Task OfflineDataApiUsesTheSignedLicenseAndRecordsTheRequests()
        {
            var file = FileWithCounter(3, Now - 15, 4, "desk");
            var cache = new Dictionary<LAKey, LAResult> { [new LAKey { ProductId = 7, Key = "sample", SignMethod = 1 }] = file };
            var files = FileStore(cache);
            var log = new ActivityLog(DatabasePath);
            var oldCache = Program.licenseCache;
            var oldRefresh = Program.attemptToRefresh;
            var oldDays = Program.cacheLength;
            var previousLog = Program.Activity;
            var previousFiles = Program.LocalFiles;
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var logSetting = typeof(Program).GetProperty(nameof(Program.Activity), flags);
            var filesSetting = typeof(Program).GetProperty(nameof(Program.LocalFiles), flags);

            using var upstream = new TcpListener(IPAddress.Loopback, 0);
            upstream.Start();
            var hosted = new Uri($"http://127.0.0.1:{((IPEndPoint)upstream.LocalEndpoint).Port}/");
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://localhost:{port}/") };

            async Task<JObject> Call(string operation, string parameters)
            {
                var accepted = listener.GetContextAsync();
                using var body = new StringContent("ProductId=7&Key=sample&token=private-test-token&" + parameters,
                    Encoding.UTF8, "application/x-www-form-urlencoded");
                var sent = client.PostAsync("/api/data/" + operation, body);
                var context = await accepted.WaitAsync(TimeSpan.FromSeconds(10));
                ActivityEvent entry = null;
                try { Program.ServeApiRequest(context, hosted, ref entry); }
                finally { context.Response.Close(); }
                using var response = await sent;
                return JObject.Parse(await response.Content.ReadAsStringAsync());
            }
            try
            {
                Program.licenseCache = cache;
                Program.attemptToRefresh = false;
                Program.cacheLength = 30;
                logSetting.SetValue(null, log);
                filesSetting.SetValue(null, files);
                Assert.Equal(0, (int)(await Call("IncrementIntValueToKey", "Id=19&IntValue=2"))["Result"]);
                Assert.Equal(6, (int)(await Call("ListDataObjectsToKey", ""))["DataObjects"].Single()["IntValue"]);
                var created = await Call("AddDataObjectToMachineCode", "MachineCode=desk&Name=runs&IntValue=9");
                Assert.True((long)created["Id"] > 0);
                Assert.Equal(0, (int)(await Call("DecrementIntValueToMachineCode", "MachineCode=desk&Name=runs&IntValue=4"))["Result"]);
                Assert.Equal(5, (int)(await Call("ListDataObjectsToMachineCode", "MachineCode=desk"))["DataObjects"].Single()["IntValue"]);
                Assert.Equal(1, (int)(await Call("ListDataObjectsToMachineCode", "MachineCode=unknown"))["Result"]);
                Assert.False(upstream.Pending());
                var snapshot = Export(log);
                var dataEvents = snapshot["events"].Select(e => (string)e["Event"])
                    .Where(name => name.EndsWith("ToKey") || name.EndsWith("ToMachineCode"));
                Assert.Equal(new[] { "IncrementIntValueToKey", "ListDataObjectsToKey", "AddDataObjectToMachineCode",
                    "DecrementIntValueToMachineCode", "ListDataObjectsToMachineCode", "ListDataObjectsToMachineCode" }, dataEvents);
                Assert.DoesNotContain("private-test-token", snapshot.ToString());
            }
            finally
            {
                Program.licenseCache = oldCache;
                Program.attemptToRefresh = oldRefresh;
                Program.cacheLength = oldDays;
                logSetting.SetValue(null, previousLog);
                filesSetting.SetValue(null, previousFiles);
            }
        }

        [Fact]
        public void UnavailableSeatCountsRemainUnknownAndExistingLeasesUpgradeAsRegular()
        {
            var log = new ActivityLog(DatabasePath);
            var file = FileWith(5, Now - 60, "alice");
            var unknown = new ActivityEvent("Activate", key, "alice") { File = file, Source = "forwarded" };
            log.TryRecord(unknown, "success");
            var result = Export(log)["events"].Last();
            Assert.Null(result["MaxNoOfMachines"]);
            Assert.Null(result["NodeMachines"]);
            Assert.Null(result["FloatingMachines"]);

            var path = Path.Combine(directory.FullName, "previous.sqlite");
            using (var connection = new SqliteConnection("Data Source=" + path))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"CREATE TABLE floating_leases (product_id INTEGER,license_key TEXT,machine_code TEXT,
                    activated_at INTEGER,last_renewed_at INTEGER,expires_at INTEGER,friendly_name TEXT,remote_endpoint TEXT,
                    PRIMARY KEY(product_id,license_key,machine_code));
                    INSERT INTO floating_leases VALUES(7,'sample','old',10,20,$expires,NULL,NULL);";
                command.Parameters.AddWithValue("$expires", Now + 300);
                command.ExecuteNonQuery();
            }
            var migrated = new FloatingLeaseStore(path);
            Assert.Equal("floating:old", Helpers.FloatingResponseDevice(Assert.Single(migrated.GetActive(7, "sample"))).Mid);
        }

        [Fact]
        public void OnlyTheConfiguredFolderRecordsRemovalAndRestartsDoNotDuplicateImports()
        {
            var log = new ActivityLog(DatabasePath);
            var file = FileWithCounter(2, Now - 20, 3, "desk");
            var format = new LAKey { ProductId = 7, Key = key.Key, SignMethod = 1 };
            var sources = new HashSet<string> { directory.FullName };
            LocalLicenseFiles Load(Dictionary<LAKey, LAResult> cache, ISet<string> paths) =>
                new LocalLicenseFiles(DatabasePath, cache, null, policy.RSAPublicKey, 30, policy.ValidUntil, log, paths);

            var loaded = new Dictionary<LAKey, LAResult> { [format] = file };
            var first = Load(loaded, sources);
            Load(loaded, sources);
            Load(new Dictionary<LAKey, LAResult>(), null);
            using (var connection = log.Open())
            using (var transaction = connection.BeginTransaction(deferred: true))
                Assert.True(first.IsCurrent(transaction, key, file));
            Assert.Single(Export(log)["events"]);

            File.Delete(file.ActivationFilePath);
            Load(new Dictionary<LAKey, LAResult>(), sources);
            var history = Export(log)["events"];
            Assert.Equal(new[] { "ImportLicense", "RemoveLicense" }, history.Select(e => (string)e["Event"]));
            Assert.All(history, e => Assert.Equal("folder", (string)StoredEvent(log, e)["source"]));
        }
    }
}
