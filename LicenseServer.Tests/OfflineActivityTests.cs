using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;
using Newtonsoft.Json.Bson;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        private static string ExportCsv(ActivityLog log)
        {
            using var output = new StringWriter();
            log.ExportCsv(output);
            return output.ToString();
        }

        private static List<Dictionary<string, string>> ReadCsv(string csv)
        {
            using var parser = new TextFieldParser(new StringReader(csv)) { TrimWhiteSpace = false };
            parser.SetDelimiters(",");
            string[] headers = parser.ReadFields();
            var rows = new List<Dictionary<string, string>>();
            while (!parser.EndOfData)
            {
                var fields = parser.ReadFields();
                Assert.Equal(headers.Length, fields.Length);
                rows.Add(headers.Zip(fields).ToDictionary(pair => pair.First, pair => pair.Second));
            }
            return rows;
        }

        private static List<Dictionary<string, string>> Export(ActivityLog log) => ReadCsv(ExportCsv(log));

        [Theory]
        [InlineData(null, false)]
        [InlineData(0, false)]
        [InlineData(1, true)]
        [InlineData(90, true)]
        public void RetentionRemovesExpiredRowsFromBothExports(int? retentionDays, bool enabled)
        {
            var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            var original = new ActivityLog(DatabasePath);
            original.Initialize();

            // Populate an existing database before restarting with a retention setting.
            using (var connection = original.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"INSERT INTO key_logs(event_id, occurred_at, state, source, device) VALUES
                    ('00000000000000000000000000000001', $cutoff - 1, -1, 'local', 'expired'),
                    ('00000000000000000000000000000002', $cutoff, -1, 'local', 'boundary'),
                    ('00000000000000000000000000000003', $now, -1, 'local', 'recent');
                    INSERT INTO feature_events(occurred_at, received_at, feature_name, event_name, value, currency, metadata) VALUES
                    ($cutoff - 1, $now, 'expired', 'usage', 1, '', ''),
                    ($cutoff, $now, 'boundary', 'usage', 1, '', ''),
                    ($now, $now, 'recent', 'usage', 1, '', '');";
                var ageInDays = enabled ? retentionDays.Value : 1;
                command.Parameters.AddWithValue("$cutoff", now.AddDays(-ageInDays).ToUnixTimeSeconds());
                command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
                command.ExecuteNonQuery();
            }

            var log = new ActivityLog(DatabasePath, retentionDays);
            log.Initialize();
            log.PruneExpired(now);

            string[] expected = enabled ? new[] { "boundary", "recent" } : new[] { "expired", "boundary", "recent" };
            AssertExports(expected);

            log.PruneExpired(now.AddSeconds(1));
            AssertExports(enabled ? new[] { "recent" } : expected);

            void AssertExports(string[] names)
            {
                Assert.Equal(names, Export(log).Select(row => row["MachineCode"]));
                using var output = new StringWriter();
                log.ExportCsv(output, featureEvents: true);
                Assert.Equal(names, ReadCsv(output.ToString()).Select(row => row["FeatureName"]));
            }
        }

        [Fact]
        public void LegacyFeatureRowsReceivePersistentIdsAndArchivePartsPreserveThem()
        {
            var log = new ActivityLog(DatabasePath + ".legacy");
            using (var connection = log.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"CREATE TABLE feature_events (
                    id INTEGER PRIMARY KEY, occurred_at INTEGER NOT NULL, received_at INTEGER NOT NULL,
                    product_id INTEGER, license_key TEXT, machine_code TEXT, feature_name TEXT NOT NULL,
                    event_name TEXT NOT NULL, value INTEGER NOT NULL, currency TEXT NOT NULL,
                    metadata TEXT NOT NULL, client_event_id TEXT UNIQUE);
                    INSERT INTO feature_events (occurred_at, received_at, feature_name, event_name, value, currency, metadata)
                    VALUES (1796120100, 1796120100, 'Build', 'Finished', 4, '', '');";
                command.ExecuteNonQuery();
            }

            log.Initialize();
            var legacyId = FeatureIds(log).Single();
            Assert.True(Guid.TryParse(legacyId, out _));

            var otherLog = new ActivityLog(DatabasePath + ".second");
            otherLog.Initialize();
            InsertFeature(otherLog);
            Assert.NotEqual(legacyId, FeatureIds(otherLog).Single());

            InsertFeature(log);
            log.Initialize();
            var ids = FeatureIds(log);
            Assert.Equal(legacyId, ids[0]);
            Assert.NotEqual(ids[0], ids[1]);

            const int maximumPartBytes = 420;
            using var output = new MemoryStream();
            Assert.True(log.ExportBsonArchive(() =>
            {
                InsertFeature(log);
                return output;
            }, featureEvents: true, maximumPartBytes: maximumPartBytes));
            Assert.Equal(3, FeatureIds(log).Length);
            using var archive = new ZipArchive(output, ZipArchiveMode.Read);
            Assert.Equal(2, archive.Entries.Count);
            var archivedIds = new List<string>();
            foreach (var entry in archive.Entries)
            {
                Assert.InRange(entry.Length, 1, maximumPartBytes);
                using var reader = new BsonDataReader(entry.Open()) { SupportMultipleContent = true };
                Assert.Equal(2, (int)JObject.Load(reader)["version"]);
                Assert.True(reader.Read());
                archivedIds.Add((string)JObject.Load(reader)["EventId"]);
                Assert.True(reader.Read());
                Assert.Equal(1L, (long)JObject.Load(reader)["recordCount"]);
                Assert.False(reader.Read());
            }
            Assert.Equal(ids, archivedIds);

            static void InsertFeature(ActivityLog log)
            {
                using var connection = log.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"INSERT INTO feature_events
                    (occurred_at, received_at, feature_name, event_name, value, currency, metadata)
                    VALUES (1796120100, 1796120100, 'Build', 'Finished', 4, '', '');";
                command.ExecuteNonQuery();
            }

            static string[] FeatureIds(ActivityLog log)
            {
                using var csv = new StringWriter();
                log.ExportCsv(csv, featureEvents: true);
                return ReadCsv(csv.ToString()).Select(row => row["EventId"]).ToArray();
            }
        }

        private static JObject StoredEvent(ActivityLog log, Dictionary<string, string> exported)
        {
            using var connection = log.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM key_logs WHERE event_id=$id";
            command.Parameters.AddWithValue("$id", exported["Id"]);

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
            var seventh = initial.First(e => e["MachineCode"] == "f7");
            Assert.Equal("2015", seventh["State"]);
            var firstDevice = initial.Where(e => e["MachineCode"] == "f1").ToArray();
            Assert.All(firstDevice, e => Assert.Equal("2014", e["State"]));
            Assert.Equal(new[] { "Activate", "Renew" }, firstDevice.Select(e => e["Event"]));
            Assert.Equal("Renew", (string)StoredEvent(log, firstDevice.Last())["event"]);
            Assert.Equal("5", seventh["MaxNoOfMachines"]);
            Assert.Equal("5", seventh["NodeMachines"]);
            Assert.Equal("7", seventh["FloatingMachines"]);
            var storedGrant = StoredEvent(log, seventh);
            Assert.Null(storedGrant["event"]);
            Assert.Equal(2, (int)storedGrant["max_overdraft"]);
            Assert.Null(storedGrant["released_overdraft"]);
            Assert.EndsWith("Z", seventh["FloatingExpires"]);
            var denied = initial.Single(e => e["MachineCode"] == "f8");
            Assert.Equal("2024", denied["State"]);
            Assert.Equal("7", denied["FloatingMachines"]);
            Assert.DoesNotContain("private-endpoint", ExportCsv(log));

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
            var finalCsv = ExportCsv(log);
            var final = ReadCsv(finalCsv);
            Assert.Equal(seventh, final.Single(e => e["Id"] == seventh["Id"]));
            var latest = final.Last();
            Assert.Equal("2011", latest["State"]);
            var release = final.Single(e => e["Event"] == "Deactivate");
            Assert.Equal("6011", release["State"]);
            Assert.Equal("5", release["MaxNoOfMachines"]);
            Assert.Equal("4", release["NodeMachines"]);
            Assert.Equal("6", release["FloatingMachines"]);
            Assert.All(final.Where(e => e["Event"] == "GetKey" || e["Event"] == "AssignSeat"),
                e => Assert.Equal("-1", e["State"]));
            Assert.Equal("8", latest["MaxNoOfMachines"]);
            Assert.Equal("4", latest["NodeMachines"]);
            Assert.Equal(1, (int)StoredEvent(log, latest)["node_cooldown"]);
            Assert.Equal("1", latest["NodeCooldown"]);
            Assert.Equal("5", latest["FloatingMachines"]);
            Assert.Equal(final.Count, final.Select(e => e["Id"]).Distinct().Count());
            Assert.Equal(finalCsv, ExportCsv(log));

            Assert.True(leases.Release(key.ProductId, key.Key, "f7"));
            Assert.Equal(1, (int)StoredEvent(log, Export(log).Last())["released_overdraft"]);
            Assert.False(leases.Release(key.ProductId, key.Key, "f7"));
            Assert.Equal("AlreadyReleased", Export(log).Last()["Event"]);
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
            var decrement = export.Single(e => e["Event"] == "DecrementIntValueToMachineCode" && e["State"] == "8015");
            Assert.Contains(export, e => e["Event"] == "DecrementIntValueToMachineCode" && e["State"] == "8025");
            Assert.Contains(export, e => e["Event"] == "IncrementIntValueToKey" && e["State"] == "8014");
            Assert.Contains(export, e => e["Event"] == "IncrementIntValueToKey" && e["State"] == "8024");
            Assert.Contains(export, e => e["Event"] == "AddDataObjectToKey" && e["State"] == "8011");
            Assert.Contains(export, e => e["Event"] == "ListDataObjectsToMachineCode" && e["State"] == "8013");
            var machineAdds = export.Where(e => e["Event"] == "AddDataObjectToMachineCode");
            Assert.Equal("alice", machineAdds.Single(e => e["State"] == "8021")["MachineCode"]);
            Assert.Equal("-2", machineAdds.Single(e => e["MachineCode"] == "unassigned")["State"]);
            Assert.Equal(machineId.ToString(), decrement["DOId"]);
            Assert.Equal("3", decrement["DOIntValue"]);
            var storedDecrement = StoredEvent(log, decrement);
            Assert.Equal(5, (int)storedDecrement["value_before"]);
            Assert.Equal(2, (int)storedDecrement["value_after"]);
            Assert.Equal(-3, (int)storedDecrement["amount"]);
            var machineAdd = machineAdds.Single(e => e["State"] == "8011" && e["MachineCode"] == "alice");
            Assert.Equal(machineId.ToString(), machineAdd["DOId"]);
            Assert.Equal("2", machineAdd["DOIntValue"]);
            var licenseAdd = export.Single(e => e["DOId"] == added["Id"].ToString());
            Assert.Equal("-2", licenseAdd["DOIntValue"]);
            Assert.DoesNotContain("private-payload", ExportCsv(log));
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
                command.CommandText = "CREATE TRIGGER reject_event BEFORE INSERT ON key_logs BEGIN SELECT RAISE(ABORT,'test failure'); END";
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DownloadRequiresTheAdministratorAndReturnsStableExports(bool featureEvents)
        {
            var log = new ActivityLog(DatabasePath);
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

            async Task<HttpResponseMessage> Download(string supplied, bool crossSite = false, string format = null)
            {
                var accepted = listener.GetContextAsync();
                using var request = new HttpRequestMessage(HttpMethod.Post, featureEvents ? ServerPages.FeatureExportPath : ServerPages.ExportPath);
                var form = new Dictionary<string, string> { ["password"] = supplied };
                if (format != null) form.Add("format", format);
                request.Content = new FormUrlEncodedContent(form);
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

                using var emptyZip = await Download(password, format: "bson-zip");
                Assert.Equal(HttpStatusCode.NotFound, emptyZip.StatusCode);
                Assert.Null(emptyZip.Content.Headers.ContentDisposition);
                Assert.Equal("text/html", emptyZip.Content.Headers.ContentType.MediaType);
                Assert.True(emptyZip.Headers.CacheControl.NoStore);
                Assert.Contains(featureEvents ? "There are no feature events to export." : "There is no license activity to export.",
                    await emptyZip.Content.ReadAsStringAsync());

                log.TryRecord(new ActivityEvent("GetKey", key), KeyLogStates.Success);
                if (featureEvents)
                {
                    var fields = HttpUtility.ParseQueryString("FeatureName=Build&EventName=Finished&token=private-test-token");
                    var entry = ActivityEvent.Request(APIMethod.RegisterEvent, fields);
                    Assert.Equal(0, (int)JObject.Parse(FeatureEvents.Register(log, entry, fields, false, policy.ValidUntil))["Result"]);
                }

                using var download = await Download(password);
                Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                Assert.Equal("attachment", download.Content.Headers.ContentDisposition.DispositionType);
                Assert.Equal(featureEvents ? "feature-events.csv" : "license-activity.csv", download.Content.Headers.ContentDisposition.FileName.Trim('"'));
                Assert.Equal("text/csv", download.Content.Headers.ContentType.MediaType);
                Assert.Equal("utf-8", download.Content.Headers.ContentType.CharSet);
                Assert.True(download.Headers.CacheControl.NoStore);
                var text = await download.Content.ReadAsStringAsync();
                Assert.DoesNotContain(password, text);
                var check = Assert.Single(ReadCsv(text));
                if (featureEvents)
                {
                    Assert.StartsWith("Id,Time,ReceivedUtc,ProductId,LicenseKey,MachineCode,FeatureName,EventName,Value,Currency,Metadata,ClientEventId,EventId\r\n", text);
                    Assert.Equal("Finished", check["EventName"]);
                    Assert.Equal("Build", check["FeatureName"]);
                    Assert.DoesNotContain("private-test-token", text);
                }
                else
                {
                    Assert.StartsWith("Id,Time,Event,State,Product,LicenseKey,MachineCode,FloatingExpires,MaxNoOfMachines,NodeMachines,FloatingMachines,DOId,DOIntValue,NodeCooldown\r\n", text);
                    Assert.Equal("GetKey", check["Event"]);
                    Assert.Equal("-1", check["State"]);
                    Assert.Equal("", check["MaxNoOfMachines"]);
                    Assert.True(Guid.TryParse(check["Id"], out _));
                }
                Assert.EndsWith("Z", check["Time"]);
                using var second = await Download(password);
                Assert.Equal(text, await second.Content.ReadAsStringAsync());

                using var binary = await Download(password, format: "bson");
                Assert.Equal(HttpStatusCode.OK, binary.StatusCode);
                Assert.Equal("application/bson", binary.Content.Headers.ContentType.MediaType);
                Assert.True(binary.Headers.CacheControl.NoStore);
                var kind = featureEvents ? "feature-events" : "license-activity";
                Assert.Equal(kind + ".bson", binary.Content.Headers.ContentDisposition.FileName.Trim('"'));
                using var bson = new BsonDataReader(await binary.Content.ReadAsStreamAsync())
                {
                    SupportMultipleContent = true,
                    DateTimeKindHandling = DateTimeKind.Utc
                };
                var header = JObject.Load(bson);
                Assert.Equal(kind, (string)header["format"]);
                Assert.Equal(2, (int)header["version"]);
                Assert.True(bson.Read());
                var record = JObject.Load(bson);
                Assert.Equal(JTokenType.Date, record["Time"].Type);
                Assert.Equal(check["Id"], record["Id"].ToString());
                Assert.Equal(featureEvents ? "Finished" : "GetKey", (string)record[featureEvents ? "EventName" : "Event"]);
                Assert.True(bson.Read());
                Assert.Equal(1L, (long)JObject.Load(bson)["recordCount"]);
                Assert.False(bson.Read());

                using var zipped = await Download(password, format: "bson-zip");
                Assert.Equal(HttpStatusCode.OK, zipped.StatusCode);
                Assert.Equal("application/zip", zipped.Content.Headers.ContentType.MediaType);
                Assert.Equal(kind + ".zip", zipped.Content.Headers.ContentDisposition.FileName.Trim('"'));
                using var archive = new ZipArchive(await zipped.Content.ReadAsStreamAsync());
                Assert.Equal(kind + "-0001.bson", Assert.Single(archive.Entries).Name);

                // Insert the oversized record after a valid record to catch premature attachment writes.
                const int limit = 20 * 1024 * 1024;
                var oversizedId = Guid.NewGuid().ToString("N");
                using (var connection = log.Open())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = featureEvents
                        ? @"INSERT INTO feature_events
                            (occurred_at, received_at, feature_name, event_name, value, currency, metadata, event_uuid)
                            VALUES (0, 0, 'Build', 'Finished', 1, '', $payload, $id)"
                        : @"INSERT INTO key_logs (event_id, occurred_at, state, source, device)
                            VALUES ($id, 0, -1, 'local', $payload)";
                    command.Parameters.AddWithValue("$id", oversizedId);
                    command.Parameters.AddWithValue("$payload", new string('x', limit));
                    command.ExecuteNonQuery();
                }

                using var oversizedZip = await Download(password, format: "bson-zip");
                Assert.Equal(422, (int)oversizedZip.StatusCode);
                Assert.Null(oversizedZip.Content.Headers.ContentDisposition);
                Assert.Equal("text/html", oversizedZip.Content.Headers.ContentType.MediaType);
                Assert.True(oversizedZip.Headers.CacheControl.NoStore);
                var error = await oversizedZip.Content.ReadAsStringAsync();
                Assert.Contains("Event " + oversizedId + " is 20,971,", error);
                Assert.Contains("A ZIP part can contain up to 20,971,520 bytes.", error);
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
                var csv = ExportCsv(log);
                var dataEvents = ReadCsv(csv).Select(e => e["Event"])
                    .Where(name => name.EndsWith("ToKey") || name.EndsWith("ToMachineCode"));
                Assert.Equal(new[] { "IncrementIntValueToKey", "ListDataObjectsToKey", "AddDataObjectToMachineCode",
                    "DecrementIntValueToMachineCode", "ListDataObjectsToMachineCode", "ListDataObjectsToMachineCode" }, dataEvents);
                Assert.DoesNotContain("private-test-token", csv);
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
            log.TryRecord(unknown, KeyLogStates.Success);
            var result = Export(log).Last();
            Assert.Equal("", result["MaxNoOfMachines"]);
            Assert.Equal("", result["NodeMachines"]);
            Assert.Equal("", result["FloatingMachines"]);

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
            Assert.Single(Export(log));

            File.Delete(file.ActivationFilePath);
            Load(new Dictionary<LAKey, LAResult>(), sources);
            var history = Export(log);
            Assert.Equal(new[] { "ImportLicense", "RemoveLicense" }, history.Select(e => e["Event"]));
            Assert.All(history, e => Assert.Equal("folder", (string)StoredEvent(log, e)["source"]));
        }

        [Fact]
        public void CsvKeepsIdentifierTextInOneCellAndNumericFieldsNumeric()
        {
            var log = new ActivityLog(DatabasePath);
            Assert.Empty(Export(log));
            var license = new LAKeyGeneral { ProductId = 7, Key = " =account" };
            const string device = "desk,\"Malm\u00f6\"\r\nwest";
            log.TryRecord(new ActivityEvent("GetKey", license, device), KeyLogStates.Denied);
            var row = Assert.Single(Export(log));
            Assert.Equal("' =account", row["LicenseKey"]);
            Assert.Equal(device, row["MachineCode"]);
            Assert.Equal("-2", row["State"]);
            Assert.Equal(license.Key, (string)StoredEvent(log, row)["license_key"]);
        }
    }
}
