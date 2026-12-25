using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    [CollectionDefinition("Local server configuration", DisableParallelization = true)]
    public sealed class LocalServerConfigurationCollection { }

    [Collection("Local server configuration")]
    public sealed partial class NodeLockedTests : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("node-locked-");
        private readonly RSA publisher = RSA.Create(2048);
        private readonly RSA server = RSA.Create(2048);
        private readonly LAKeyGeneral key = new LAKeyGeneral { ProductId = 7, Key = "sample" };
        private readonly LicenseServerConfiguration policy;
        private readonly FloatingLeaseStore floating;
        private readonly Dictionary<string, string> errors = new Dictionary<string, string>();
        private string DatabasePath => Path.Combine(directory.FullName, "license-service.sqlite");

        public NodeLockedTests()
        {
            floating = new FloatingLeaseStore(DatabasePath);
            policy = new LicenseServerConfiguration { AllowLocalNodeLockedActivations = true,
                RSAPublicKey = publisher.ToXmlString(false), ServerKey = server.ToXmlString(true), CacheLength = 30,
                ValidUntil = DateTimeOffset.UtcNow.AddDays(7), ReassignmentCooldownDays = 0 };
        }

        private LAResult FileWith(int seats, long signedAt, params string[] ids)
            => FileWithCounter(seats, signedAt, null, ids);

        private LAResult FileWithCounter(int seats, long signedAt, int? openingValue, params string[] ids)
        {
            var payload = new LicenseKeyPI { Key = key.Key, ProductId = key.ProductId, ID = 42, F3 = true,
                MaxNoOfMachines = seats, Created = signedAt - 60, SignDate = signedAt, Expires = signedAt + 86400,
                ActivatedMachines = ids.Select(id => new ActivationDataPIV3 { Mid = id, Time = signedAt }).ToList() };
            if (openingValue.HasValue)
                payload.DataObjects = new List<SKM.V3.DataObject> { new SKM.V3.DataObject { Id = 19, Name = "runs", IntValue = openingValue.Value } };
            return SignTestLicense(payload);
        }

        private LAResult SignTestLicense(LicenseKeyPI payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
            var file = Path.Combine(directory.FullName, "license.skm");
            File.WriteAllText(file, JsonConvert.SerializeObject(new { LicenseKey = Convert.ToBase64String(bytes),
                Signature = Convert.ToBase64String(publisher.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)), Result = 0 }));
            var cache = new Dictionary<LAKey, LAResult>();
            Assert.True(Helpers.LoadLicenseFromFile(cache, new ConcurrentDictionary<LAKey, string>(), file,
                policy.RSAPublicKey, policy.CacheLength, out var error), error);
            return cache.Values.Single();
        }

        private NodeLockedAssignments Open(params LAResult[] files) => new NodeLockedAssignments(DatabasePath, policy, files, errors);
        private long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        [Theory]
        [InlineData(true, 60, 30)]
        [InlineData(true, 7, 7)]
        [InlineData(false, 60, 60)]
        public void OfflineEnvironmentOverridesRespectTheSignedFileAgeAndLegacyMode(bool enforceOffline,
            int requestedDays, int expectedDays)
        {
            const string days = "cryptolens_cachelength";
            const string offline = "cryptolens_offlinemode";
            var oldDays = Environment.GetEnvironmentVariable(days);
            var oldMode = Environment.GetEnvironmentVariable(offline);

            try
            {
                policy.EnforceOffline = enforceOffline;
                policy.OfflineMode = true;
                Environment.SetEnvironmentVariable(days, requestedDays.ToString());
                Environment.SetEnvironmentVariable(offline, "false");

                var config = Helpers.ReadFromEnvironmentVariables(policy);
                Assert.Equal(expectedDays, config.CacheLength);
                Assert.Equal(enforceOffline, config.OfflineMode);
            }
            finally
            {
                Environment.SetEnvironmentVariable(days, oldDays);
                Environment.SetEnvironmentVariable(offline, oldMode);
            }
        }

        [Fact]
        public void SameLocalAssignmentSupportsLegacyRsaAndMlDsaClients()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.NotEqual("true", Environment.GetEnvironmentVariable("LICENSE_SERVER_REQUIRE_ML_DSA_TESTS"));
                return;
            }

#pragma warning disable SYSLIB5006
            using var mlDsaKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
            var signing = LocalSigningPolicy.FromMlDsaKey(true, mlDsaKey.ExportPkcs8PrivateKeyPem());
#pragma warning restore SYSLIB5006
            var assignments = Open(FileWith(1, Now - 10, "machine-a"));
            var rsa = JObject.Parse(assignments.SignedResponse(key, false, "machine-a", null));
            Assert.True(server.VerifyData(Convert.FromBase64String((string)rsa["LicenseKey"]),
                Convert.FromBase64String((string)rsa["Signature"]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            var pqc = JObject.Parse(assignments.SignedResponse(key, false, "machine-a", null, mlDsaSigner: signing.Sign));
            var payload = Convert.FromBase64String((string)pqc["signedPayload"]);
            Assert.True(mlDsaKey.VerifyData(payload, Convert.FromBase64String((string)pqc["signature"])));
            Assert.Equal("machine-a", (string)JObject.Parse(Encoding.UTF8.GetString(payload))["license"]["ActivatedMachines"][0]["Mid"]);
        }

        [Fact]
        public void LicenseCardsShowCurrentUsersForEachEnabledModeAfterRestart()
        {
            var file = FileWith(0, Now - 5);
            var assignments = Open(file);
            Assert.Null(assignments.Change(key, "user-1", false, "Mia"));
            Assert.Null(assignments.Change(key, "user-1", false, "Mia Chen"));
            Assert.Null(assignments.Change(key, "user-1", false));
            Assert.Null(assignments.Change(key, "released-user", false));
            Assert.Null(assignments.Change(key, "released-user", true));

            Assert.NotNull(floating.TryGrant(key.ProductId, key.Key, "workstation", "Jo <Lee>", "private-endpoint", 300, 0, _ => "ok"));
            Assert.NotNull(floating.TryGrant(key.ProductId, key.Key, "workstation", null, null, 300, 0, _ => "ok"));
            Assert.NotNull(floating.TryGrant(key.ProductId, key.Key, "released-seat", null, null, 300, 0, _ => "ok"));
            Assert.True(floating.Release(key.ProductId, key.Key, "released-seat"));
            Assert.NotNull(floating.TryGrant(key.ProductId + 1, key.Key, "other-product", null, null, 300, 0, _ => "ok"));
            Assert.NotNull(floating.TryGrant(key.ProductId, "another-key", "other-license", null, null, 300, 0, _ => "ok"));

            var restarted = new FloatingLeaseStore(DatabasePath);
            var named = Open(file);
            string Page(NodeLockedAssignments n, FloatingLeaseStore f) =>
                ServerPages.LicenseList(new[] { file }, errors, n, floating: f).ToString();
            var both = Page(named, restarted);
            Assert.Contains("1 assigned · 1 floating", both);
            Assert.Contains("Assigned Users and Devices (1)", both);
            Assert.Contains("Mia Chen", both);
            Assert.Contains("Active Floating Leases (1)", both);
            Assert.Contains("workstation", both);
            Assert.Contains("Jo &lt;Lee&gt;", both);
            Assert.DoesNotContain("private-endpoint", both);
            Assert.DoesNotContain("released-", both);
            Assert.DoesNotContain("other-product", both);
            Assert.DoesNotContain("other-license", both);
            Assert.DoesNotContain("Active Floating Leases", Page(named, null));
            Assert.DoesNotContain("Assigned Users and Devices", Page(null, restarted));
            Assert.Contains("Active Floating Leases (1)", Page(null, restarted));
            Assert.True(restarted.Release(key.ProductId, key.Key, "workstation"));
            Assert.Contains("Active Floating Leases (0)", Page(named, restarted));
        }

        [Fact]
        public void ExistingAssignmentsRecordOnlySuccessfulActivationsAcrossRestarts()
        {
            var assignedAt = Now - 86400;
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"CREATE TABLE node_assignments (
                    product_id INTEGER NOT NULL, license_key TEXT NOT NULL, machine_code TEXT NOT NULL,
                    assigned_at INTEGER NOT NULL, friendly_name TEXT, reusable_at INTEGER,
                    PRIMARY KEY(product_id, license_key, machine_code));
                    INSERT INTO node_assignments VALUES ($product,$key,'alice',$assigned,NULL,NULL);";
                command.Parameters.AddWithValue("$product", key.ProductId);
                command.Parameters.AddWithValue("$key", key.Key);
                command.Parameters.AddWithValue("$assigned", assignedAt);
                command.ExecuteNonQuery();
            }

            var file = FileWith(2, Now - 60, "bob");
            var named = Open(file);
            var page = ServerPages.LicenseList(new[] { file }, errors, named);
            Assert.Contains("Last Active (UTC)", page.Value);
            Assert.Equal(2, page.Descendants("td").Count(cell => cell.Value == "Not recorded"));
            Assert.Contains("no local assignment", named.SignedResponse(key, false, "unknown", null));
            Verified(named.SignedResponse(key, true, null, null));
            Assert.All(named.Active(key), seat => Assert.Null(seat.LastActiveUtc));

            var validKey = policy.ServerKey;
            policy.ServerKey = "invalid signing key";
            Assert.NotNull(Record.Exception(() => named.SignedResponse(key, false, "alice", null)));
            policy.ServerKey = validKey;
            Assert.Null(named.Active(key).Single(seat => seat.Device.Mid == "alice").LastActiveUtc);

            var before = DateTimeOffset.FromUnixTimeSeconds(Now).UtcDateTime;
            var response = Verified(named.SignedResponse(key, false, "alice", null));
            Assert.Equal(assignedAt, (long)response["ActivatedMachines"].Single()["Time"]);
            named = Open(file);
            var alice = named.Active(key).Single(seat => seat.Device.Mid == "alice");
            Assert.InRange(alice.LastActiveUtc.Value, before, DateTime.UtcNow);
            Assert.Null(named.Active(key).Single(seat => seat.Device.Mid == "bob").LastActiveUtc);
            Assert.Null(named.Change(key, "alice", false, "Alice"));
            page = ServerPages.LicenseList(new[] { file }, errors, named);
            var row = page.Descendants("tr").Single(tr => tr.Elements("td").FirstOrDefault()?.Value == "alice");
            Assert.Equal(alice.LastActiveUtc.Value.ToString("yyyy-MM-dd HH:mm"), row.Elements("td").ElementAt(2).Value);

            Assert.Null(named.Change(key, "alice", true));
            Assert.Null(named.Change(key, "alice", false));
            Assert.Null(named.Active(key).Single(seat => seat.Device.Mid == "alice").LastActiveUtc);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task NamedRequestsStayLocal(bool offlineMode, bool enableFloating)
        {
            var devices = new[] { "alice", "bob", "charlie", "dana", "eli" };
            var file = FileWith(5, Now - 60, "alice", "bob", "charlie", "dana");
            var named = Open(file);
            var cache = new Dictionary<LAKey, LAResult>
            {
                [new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 }] = file
            };
            // Any unexpected forwarding connects only to this loopback listener.
            using var upstream = new TcpListener(IPAddress.Loopback, 0);
            upstream.Start();
            var upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;

            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://localhost:{port}/"), Timeout = TimeSpan.FromSeconds(10) };

            async Task<string> Call(string method, string parameters)
            {
                using var form = new StringContent("ProductId=7&SignMethod=1&" + parameters, Encoding.UTF8, "application/x-www-form-urlencoded");
                var sending = client.PostAsync("/api/key/" + method, form);
                var context = await listener.GetContextAsync().WaitAsync(client.Timeout);
                var path = context.Request.Url.AbsolutePath;
                var operation = Helpers.GetAPIMethod(path);
                var body = Helpers.ReadToByteArray(context.Request.InputStream);
                var forwarding = WebRequest.CreateHttp($"http://127.0.0.1:{upstreamPort}{path}");
                forwarding.Method = "POST";
                forwarding.Proxy = null;
                forwarding.Timeout = 500;
                if (operation == APIMethod.Deactivate)
                    Helpers.ProcessDeactivateRequest(body, forwarding, context, operation, floating);
                else
                    Helpers.ProcessActivateRequest(body, cache, policy.CacheLength, forwarding, context,
                        new ConcurrentDictionary<LAKey, string>(), !offlineMode, enableFloating, floating, operation);

                using var response = await sending;
                Assert.False(upstream.Pending(), $"{method} attempted to forward a locally managed request.");
                return await response.Content.ReadAsStringAsync();
            }

            // Exercise the same configured handlers as the server without a production-signed configuration.
            var setting = typeof(Program).GetProperty(nameof(Program.NamedAssignments),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var previousAssignments = Program.NamedAssignments;
            var previousFloating = Program.localFloatingServer;
            var previousSigningKey = Program.RSAServerKey;
            try
            {
                setting.SetValue(null, named);
                Program.localFloatingServer = enableFloating;
                Program.RSAServerKey = policy.ServerKey;
                Assert.Contains("no local assignment", await Call("Activate", "Key=sample&MachineCode=unknown"));
                Assert.Contains("verified activation file", await Call("Activate", "Key=unknown&MachineCode=alice"));
                Assert.Contains("verified activation file", await Call("GetKey", "Key=unknown"));

                if (enableFloating)
                {
                    foreach (var id in devices)
                    {
                        var lease = Verified(await Call("Activate", $"Key=sample&MachineCode={id}&FloatingTimeInterval=300"));
                        Assert.Equal("floating:" + id, (string)lease["ActivatedMachines"].Single()["Mid"]);
                    }
                    Assert.Contains("limit has been reached", await Call("Activate", "Key=sample&MachineCode=sixth&FloatingTimeInterval=300"));
                    Verified(await Call("Activate", "Key=sample&MachineCode=alice&FloatingTimeInterval=300"));
                    var extra = Verified(await Call("Activate", "Key=sample&MachineCode=sixth&FloatingTimeInterval=300&MaxOverdraft=1"));
                    Assert.Equal("floating-overdraft:sixth", (string)extra["ActivatedMachines"].Single()["Mid"]);
                    var all = Verified(await Call("GetKey", "Key=sample"));
                    Assert.Contains(all["ActivatedMachines"], m => (string)m["Mid"] == "floating-overdraft:sixth");
                    Assert.Equal(0, (int)JObject.Parse(await Call("Deactivate", "Key=sample&MachineCode=sixth&Floating=true"))["Result"]);
                }

                Assert.Null(named.Change(key, "eli", false));
                Assert.Contains("All node-locked seats", named.Change(key, "sixth", false));
                foreach (var id in devices)
                {
                    var activation = Verified(await Call("Activate", $"Key=sample&MachineCode={id}"));
                    Assert.Equal(id, (string)activation["ActivatedMachines"].Single()["Mid"]);
                }

                var machines = Verified(await Call("GetKey", "Key=sample"))["ActivatedMachines"];
                Assert.Equal(enableFloating ? 10 : 5, machines.Count());
                Assert.Contains(machines, machine => (string)machine["Mid"] == "alice");
                Assert.Equal(enableFloating, machines.Any(machine => (string)machine["Mid"] == "floating:alice"));
                Assert.Contains("administrator", await Call("Deactivate", "Key=sample&MachineCode=alice"));
                Assert.Contains("administrator", await Call("Deactivate", "Key=unknown&MachineCode=alice&Floating=false"));

                var release = JObject.Parse(await Call("Deactivate", "Key=sample&MachineCode=alice&Floating=true"));
                Assert.Equal(enableFloating ? 0 : 1, (int)release["Result"]);
                var remainingLeases = floating.GetActive(key.ProductId, key.Key);
                Assert.Equal(enableFloating ? 4 : 0, remainingLeases.Count);
                Assert.DoesNotContain(remainingLeases, device => device.Mid == "alice");
                Assert.Contains(named.Active(key), seat => seat.Device.Mid == "alice");
            }
            finally
            {
                setting.SetValue(null, previousAssignments);
                Program.localFloatingServer = previousFloating;
                Program.RSAServerKey = previousSigningKey;
            }
        }

        [Fact]
        public void OverviewShowsOnlyCurrentLocallyActivatedNamedUsers()
        {
            var file = FileWith(3, Now - 5, "assigned-only", "released", "device-1");
            var named = Open(file);
            string Overview(NodeLockedAssignments assignments) =>
                ServerPages.Overview("Test configuration", null, 0, assignments).Value;
            Assert.DoesNotContain("Recent Named-User Activations", Overview(null));
            Assert.Contains("No current named-user assignments", Overview(named));

            Assert.Null(named.Change(key, "device-1", false, "Mia Chen"));
            Verified(named.SignedResponse(key, false, "device-1", null));
            Verified(named.SignedResponse(key, false, "released", null));
            Assert.Null(named.Change(key, "released", true));
            named = Open(file);
            var page = ServerPages.Overview("Test configuration", null, 0, named);
            Assert.Contains("Recent Named-User Activations", page.Value);
            Assert.DoesNotContain("Active Floating Leases", page.Value);
            Assert.Empty(page.Descendants("form"));
            var row = Assert.Single(page.Descendants("tbody").Single().Elements("tr"));
            var seat = named.Active(key).Single(item => item.Device.Mid == "device-1");
            Assert.Equal(new[] { "device-1", "Mia Chen", "7", key.Key, seat.LastActiveUtc.Value.ToString("yyyy-MM-dd HH:mm") },
                row.Elements("td").Select(cell => cell.Value));
            var target = ServerPages.LicenseList(new[] { file }, errors, named).Descendants("section").Single(s => s.Attribute("id") != null);
            Assert.Equal("/licenses#" + (string)target.Attribute("id"), (string)row.Descendants("a").Single().Attribute("href"));

            named.SetFile(key, null);
            Assert.DoesNotContain("Mia Chen", Overview(named));
        }

        private JObject Verified(string response)
        {
            var envelope = JObject.Parse(response);
            var bytes = Convert.FromBase64String((string)envelope["LicenseKey"]);
            var signature = Convert.FromBase64String((string)envelope["Signature"]);
            Assert.True(server.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Assert.False(publisher.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var clientLicense = SKM.V3.LicenseKey.FromResponse(server.ToXmlString(false),
                JsonConvert.DeserializeObject<SKM.V3.Models.RawResponse>(response));
            Assert.Equal(key.Key, clientLicense.Key);
            return JObject.Parse(Encoding.UTF8.GetString(bytes));
        }

        [Fact]
        public void OverviewShowsTheFiveMostRecentlyActivatedCurrentAssignments()
        {
            var file = FileWith(7, Now - 5);
            var named = Open(file);
            for (var i = 1; i <= 7; i++)
            {
                var id = "user-" + i;
                Assert.Null(named.Change(key, id, false));
                Verified(named.SignedResponse(key, false, id, null));
            }

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE node_assignments SET last_active_at=$start + CAST(substr(machine_code, 6) AS INTEGER)";
                command.Parameters.AddWithValue("$start", Now - 10);
                command.ExecuteNonQuery();
            }
            Assert.Null(named.Change(key, "user-6", true));

            var page = ServerPages.Overview("Test", null, 0, named);
            var rows = page.Descendants("tbody").Single().Elements("tr");
            Assert.Equal(new[] { "user-7", "user-5", "user-4", "user-3", "user-2" }, rows.Select(row => row.Element("td").Value));
            Assert.Contains("View All Licenses", page.Value);
        }

        [Fact]
        public void SeedsOnceAndSignsOnlyCurrentAssignmentsAcrossRestarts()
        {
            var signed = Now - 60;
            var first = FileWith(3, signed, "alice", "bob", "floating:old");
            var assignments = Open(first);
            Assert.Equal(new[] { "alice", "bob" }, assignments.Active(key).Select(seat => seat.Device.Mid));
            Assert.Contains("no local assignment", assignments.SignedResponse(key, false, "charlie", null));
            Assert.Null(assignments.Change(key, "charlie", false));
            Assert.NotNull(assignments.Change(key, "diana", false));
            Assert.Null(assignments.Change(key, "alice", true));

            var renewed = FileWith(4, signed + 10, "alice", "bob", "another-cloud-user");
            assignments = Open(renewed);
            Assert.Empty(errors);
            var data = Verified(assignments.SignedResponse(key, true, null, floating));
            Assert.Equal(new[] { "bob", "charlie" }, data["ActivatedMachines"].Select(x => (string)x["Mid"]));
            Assert.True((bool)data["F3"]);
            Assert.Equal(4, (int)data["MaxNoOfMachines"]);
            var check = Verified(assignments.SignedResponse(key, false, "bob", null));
            Assert.Equal("bob", (string)check["ActivatedMachines"].Single()["Mid"]);
            Assert.Contains("no local assignment", assignments.SignedResponse(key, false, "alice", null));
            Assert.False(Open(first).TryGetFile(key, out _));
            Assert.False(Open().TryGetFile(key, out _));
        }

        [Fact]
        public async Task NamedCooldownLeavesFloatingCapacityAvailable()
        {
            var file = FileWith(1, Now - 5);
            policy.ReassignmentCooldownDays = 1;
            var assignments = Open(file);
            string Float(string id) => floating.TryGrant(key.ProductId, key.Key, id, null, null, 60, 1, _ => "ok");
            var grant = Task.Run(() => Float("first"));
            var assign = Task.Run(() => assignments.Change(key, "alice", false));
            Assert.NotNull(await grant);
            Assert.Null(await assign);

            Assert.Null(assignments.Change(key, "alice", true));
            Assert.True(floating.Release(key.ProductId, key.Key, "first"));
            assignments = Open(file);
            Assert.Empty(assignments.Active(key));
            Assert.NotNull(assignments.Change(key, "bob", false));
            Assert.NotNull(Float("second"));
            Assert.Null(Float("third"));
        }

        [Fact]
        public void RemovingOneOfFourAssignmentsHoldsOnlyThatSeatForTwoDays()
        {
            policy.ReassignmentCooldownDays = 2;
            var file = FileWith(5, Now - 5, "desk-a", "desk-b", "desk-c");
            var named = Open(file);
            Assert.Null(named.Change(key, "desk-d", false, "Diana"));
            Verified(named.SignedResponse(key, false, "desk-d", null));

            var before = Now;
            Assert.Null(named.Change(key, "desk-d", true));
            named = Open(file);
            var held = Assert.Single(named.ReservedSeats(key), seat => seat.ReusableAtUnixSeconds.HasValue);
            Assert.InRange(held.ReusableAtUnixSeconds.Value, before + 2 * 86400, Now + 2 * 86400);
            var page = ServerPages.LicenseList(new[] { file }, errors, named);
            Assert.Contains("Assigned Users and Devices (3)", page.Value);
            Assert.Contains("4 of 5 node-locked seats in use. 1 available.", page.Value);
            Assert.Contains("3 assigned · 1 in cooldown", page.Value);
            var row = page.Descendants("details").Single(d => d.Element("summary")?.Value == "Seats in Cooldown (1)")
                .Descendants("tbody").Single().Elements("tr").Single();
            var availableAt = DateTimeOffset.FromUnixTimeSeconds(held.ReusableAtUnixSeconds.Value);
            Assert.Equal(new[] { "desk-d", "Diana", availableAt.ToString("yyyy-MM-dd HH:mm:ss") },
                row.Elements("td").Select(cell => cell.Value));
            Assert.Empty(row.Descendants("form"));
            Assert.Empty(named.LocallyActivatedSeats());
            Assert.Contains("no local assignment", named.SignedResponse(key, false, "desk-d", null));
            Assert.DoesNotContain("desk-d", Verified(named.SignedResponse(key, true, null, null))["ActivatedMachines"].ToString());
            Assert.Contains("cooldown", named.Change(key, "desk-d", false));
            Assert.Null(named.Change(key, "desk-e", false));
            Assert.Contains("All node-locked seats", named.Change(key, "desk-f", false));

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"UPDATE node_assignments SET reusable_at=$now
                    WHERE product_id=$product AND license_key=$key AND machine_code='desk-d'";
                command.Parameters.AddWithValue("$now", Now);
                command.Parameters.AddWithValue("$product", key.ProductId);
                command.Parameters.AddWithValue("$key", key.Key);
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            page = ServerPages.LicenseList(new[] { file }, errors, named);
            Assert.DoesNotContain("Seats in Cooldown", page.Value);
            Assert.Contains("4 of 5 node-locked seats in use. 1 available.", page.Value);
            Assert.Null(named.Change(key, "desk-f", false));
            Assert.Equal(5, named.Active(key).Count);
        }

        [Fact]
        public void UnidentifiedSeatsRemainReservedAndCannotAuthenticate()
        {
            var file = FileWith(2, Now - 5, "", "");
            policy.ReassignmentCooldownDays = null;
            var assignments = Open(file);
            Assert.Equal(2, assignments.Active(key).Count);
            Assert.Empty(Verified(assignments.SignedResponse(key, true, null, null))["ActivatedMachines"]);
            Assert.Contains("required", assignments.SignedResponse(key, false, "unidentified-import:1", null));
            Assert.NotNull(assignments.Change(key, "bob", false));

            Assert.Null(assignments.Change(key, "unidentified-import:1", true));
            assignments = Open(file);
            Assert.Single(assignments.ReservedSeats(key));
            Assert.Null(assignments.Change(key, "bob", false));
            Assert.Equal(2, assignments.Active(key).Count);
        }

        [Fact]
        public void SmallerRenewalRequiresReleasingExcessSeats()
        {
            var signed = Now - 60;
            Open(FileWith(3, signed, "alice", "bob"));
            string Float(string id, int limit) => floating.TryGrant(key.ProductId, key.Key, id, null, null, 60, limit, _ => "ok");
            Assert.NotNull(Float("one", 3));
            Assert.NotNull(Float("two", 3));
            var reduced = Open(FileWith(1, signed + 5));
            Assert.Contains("exceed", reduced.SignedResponse(key, false, "alice", null));
            Assert.Null(reduced.Change(key, "bob", true));
            Assert.Equal("alice", (string)Verified(reduced.SignedResponse(key, false, "alice", floating))["ActivatedMachines"].Single()["Mid"]);
            Assert.Contains("floating leases exceed", reduced.SignedResponse(key, true, null, floating));
            Assert.Null(Float("one", 1));
            Assert.True(floating.Release(key.ProductId, key.Key, "two"));
            Assert.NotNull(Float("one", 1));
            Assert.Equal(2, Verified(reduced.SignedResponse(key, true, null, floating))["ActivatedMachines"].Count());
        }

        private LicenseServerConfiguration ReadSignedConfiguration(byte[] data)
        {
            var envelope = new SerializedLSC { LSC = data, Signature = publisher.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) };
            return Helpers.ReadConfiguration(Convert.ToBase64String(MessagePack.MessagePackSerializer.Serialize(envelope)), policy.RSAPublicKey);
        }

        [Theory]
        [InlineData(null, "No limit")]
        [InlineData(0, "No limit")]
        [InlineData(1, "1 day")]
        [InlineData(30, "30 days")]
        public void OverviewShowsTheRetentionInTheSignedConfiguration(int? days, string expected)
        {
            policy.LogRetentionDays = days;
            var config = ReadSignedConfiguration(MessagePack.MessagePackSerializer.Serialize(policy));
            Assert.Equal(days > 0 ? days : null, config.LogRetentionDays);

            var overview = ServerPages.Overview("Signed configuration", config.ValidUntil, 0, logRetentionDays: config.LogRetentionDays);
            var label = Assert.Single(overview.Descendants("dt"), node => node.Value == "Log Retention");
            Assert.Equal(expected, label.Parent.Element("dd").Value);
        }

        [Fact]
        public void SignedConfigurationRejectsNegativeRetention()
        {
            policy.LogRetentionDays = -1;
            Assert.Null(ReadSignedConfiguration(MessagePack.MessagePackSerializer.Serialize(policy)));
        }

        [Fact]
        public void SignedConfigurationPreservesNewSettingsAndDefaultsMissingFieldsToOff()
        {
            Assert.False(policy.AllowOfflineFeatureEvents);
            policy.AllowOfflineFeatureEvents = true;
            policy.EnforceOffline = true;
            policy.OnlineMlDsaPublisherKey = "fixture-publisher-key";
            var current = MessagePack.MessagePackSerializer.Serialize(policy);
            Assert.True(ReadSignedConfiguration(current).AllowLocalNodeLockedActivations);
            Assert.True(ReadSignedConfiguration(current).AllowOfflineFeatureEvents);
            var reader = new MessagePack.MessagePackReader(new ReadOnlyMemory<byte>(current));
            Assert.Equal(19, reader.ReadArrayHeader());
            Assert.True(ReadSignedConfiguration(current).EnforceOffline);
            Assert.Equal("fixture-publisher-key", ReadSignedConfiguration(current).OnlineMlDsaPublisherKey);

            LicenseServerConfiguration ReadEarlierContract(int fieldCount)
            {
                var earlierReader = new MessagePack.MessagePackReader(new ReadOnlyMemory<byte>(current));
                earlierReader.ReadArrayHeader();
                var start = (int)earlierReader.Consumed;
                for (var field = 0; field < fieldCount; field++)
                    earlierReader.Skip();

                var length = (int)earlierReader.Consumed - start;
                var headerLength = fieldCount < 16 ? 1 : 3;
                var earlier = new byte[headerLength + length];
                earlier[0] = fieldCount < 16 ? (byte)(0x90 + fieldCount) : (byte)0xdc;
                if (headerLength == 3) earlier[2] = (byte)fieldCount;
                Array.Copy(current, start, earlier, headerLength, length);
                return ReadSignedConfiguration(earlier);
            }

            Assert.False(ReadEarlierContract(18).EnforceOffline);
            Assert.Null(ReadEarlierContract(17).OnlineMlDsaPublisherKey);

            var beforeMlDsa = ReadEarlierContract(15);
            Assert.False(beforeMlDsa.EnableMlDsaResponses);
            Assert.Null(beforeMlDsa.MlDsaServerPrivateKey);

            var beforeRetention = ReadEarlierContract(14);
            Assert.Null(beforeRetention.LogRetentionDays);
            Assert.True(beforeRetention.AllowOfflineFeatureEvents);

            var beforeFeatureEvents = ReadEarlierContract(13);
            Assert.False(beforeFeatureEvents.AllowOfflineFeatureEvents);
            Assert.True(beforeFeatureEvents.AllowLocalNodeLockedActivations);

            var original = ReadEarlierContract(11);
            Assert.False(original.EnforceOffline);
            Assert.False(original.AllowOfflineFeatureEvents);
            Assert.False(original.AllowLocalNodeLockedActivations);
            Assert.Null(original.ReassignmentCooldownDays);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(0)]
        public void SeatActionsIdentifyTheLicenseAndTheAssignedUser(int? cooldownDays)
        {
            policy.ReassignmentCooldownDays = cooldownDays;
            var file = FileWith(5, Now - 5, "desk-a", "desk-b", "");
            var assignments = Open(file);
            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);
            var licenses = new[] { file };
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                var readOnly = ServerPages.LicenseList(licenses, errors, assignments);
                Assert.Contains("Assigned Users and Devices (3)", readOnly.Value);
                Assert.Empty(readOnly.Descendants("form"));

                Environment.SetEnvironmentVariable(variable, "test-admin");
                var page = ServerPages.LicenseList(licenses, errors, assignments, floating: floating);
                var section = page.Descendants("section").Single(s => s.Descendants("h2").Any(h => h.Value == "Assigned Users and Devices (3)"));
                var assign = section.Descendants("details").Single(d => d.Element("summary").Value == "Assign Seat");
                Assert.Equal(key.Key, (string)assign.Descendants("input").Single(i => (string)i.Attribute("name") == "key").Attribute("value"));
                var rows = section.Descendants("tbody").Single().Elements("tr").ToList();
                Assert.Equal(new[] { "desk-a", "desk-b", "Not provided" }, rows.Select(row => row.Element("td").Value));
                Assert.DoesNotContain("unidentified-import:", page.Value);
                foreach (var row in rows)
                {
                    Assert.Equal("Remove Assignment", row.Descendants("summary").Single().Value);
                    var release = Assert.Single(row.Descendants("form"));
                    Assert.Contains(release.Descendants("input"), i => (string)i.Attribute("type") == "password" && i.Attribute("required") != null);
                    var displayedId = row.Element("td").Value;
                    var expectedTarget = displayedId == "Not provided" ? "unidentified-import:1" : displayedId;
                    Assert.Equal(expectedTarget, (string)release.Descendants("input").Single(i => (string)i.Attribute("name") == "machineCode").Attribute("value"));
                    Assert.Contains("immediately", release.Value);
                }

                Assert.Empty(ServerPages.LicenseList(licenses, errors, floating: floating).Descendants("form"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DashboardReleasesOnlyTheSelectedFloatingLease(bool withNamedAssignments)
        {
            var file = FileWith(1, Now - 10, "desk");
            var assignments = withNamedAssignments ? Open(file) : null;
            if (withNamedAssignments)
                Assert.NotNull(floating.TryGrant(key.ProductId, key.Key, "other", null, null, 300, 1, _ => "ok"));

            void GrantDesk() => Assert.NotNull(floating.TryGrant(key.ProductId, key.Key, "desk", "Desk A", null, 300, 1, _ => "ok", maxOverdraft: 1));
            GrantDesk();

            var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            using var listener = new HttpListener();
            var baseUrl = $"http://localhost:{port}";
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };

            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);
            var password = Guid.NewGuid().ToString();
            try
            {
                XElement Page() => ServerPages.LicenseList(new[] { file }, errors, assignments, floating: floating);
                Environment.SetEnvironmentVariable(variable, null);
                Assert.DoesNotContain("Release Floating Seat", Page().Value);

                Environment.SetEnvironmentVariable(variable, password);
                var section = Page().Descendants("section").Single(s => s.Element("h2")?.Value.StartsWith("Active Floating Leases") == true);
                var row = section.Descendants("tbody").Elements("tr").Single(r => r.Element("td").Value == "desk");
                Assert.Contains(withNamedAssignments ? "Overdraft" : "Regular", row.Value);
                Assert.Equal("Release Floating Seat", row.Descendants("summary").Single().Value);
                var form = Assert.Single(row.Descendants("form"));
                var fields = form.Descendants("input").ToDictionary(i => (string)i.Attribute("name"), i => (string)i.Attribute("value"));

                async Task<HttpResponseMessage> Submit(string credential, bool dialog = false)
                {
                    fields["password"] = credential;
                    using var request = new HttpRequestMessage(HttpMethod.Post, (string)form.Attribute("action"))
                        { Content = new FormUrlEncodedContent(fields) };
                    request.Headers.Add("Origin", baseUrl);
                    if (dialog) request.Headers.Accept.ParseAdd("text/plain");
                    var sent = client.SendAsync(request);
                    ServerPages.ManageAssignment(await listener.GetContextAsync().WaitAsync(client.Timeout), assignments, floating);
                    return await sent;
                }

                using var denied = await Submit("incorrect");
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Contains(floating.GetActive(key.ProductId, key.Key), d => d.Mid == "desk");

                GrantDesk(); // A normal renewal is still the lease the admin selected.
                using var released = await Submit(password, dialog: true);
                Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
                Assert.Equal("/licenses?change=floating-released#" + (string)section.Attribute("id"), released.Headers.Location.OriginalString);
                Assert.DoesNotContain(floating.GetActive(key.ProductId, key.Key), d => d.Mid == "desk");
                var log = Export(new ActivityLog(DatabasePath)).Last();
                Assert.Equal("ReleaseFloatingSeat", log["Event"]);
                Assert.Equal("desk", log["MachineCode"]);
                if (withNamedAssignments)
                {
                    Assert.Equal("desk", Assert.Single(assignments.Active(key)).Device.Mid);
                    Assert.Equal("other", Assert.Single(floating.GetActive(key.ProductId, key.Key)).Mid);
                }

                GrantDesk();
                using var stale = await Submit(password);
                Assert.Equal(HttpStatusCode.SeeOther, stale.StatusCode);
                Assert.Equal("/licenses?change=floating-ended#" + (string)section.Attribute("id"), stale.Headers.Location.OriginalString);
                Assert.Contains(floating.GetActive(key.ProductId, key.Key), d => d.Mid == "desk");
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData(0)]
        public async Task DashboardFormRequiresAdministratorPasswordToChangeSeats(int? cooldownDays)
        {
            policy.ReassignmentCooldownDays = cooldownDays;
            var file = FileWith(1, Now - 5);
            var assignments = Open(file);
            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);
            var password = Guid.NewGuid().ToString();
            var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();

            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri($"http://localhost:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
            async Task<HttpResponseMessage> Submit(string credential, string action = "assign", bool dialog = false)
            {
                var accepted = listener.GetContextAsync();
                using var request = new HttpRequestMessage(HttpMethod.Post, ServerPages.AssignmentPath)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                        { ["productId"] = "7", ["key"] = key.Key, ["action"] = action, ["machineCode"] = "alice", ["password"] = credential })
                };
                if (dialog) request.Headers.Accept.ParseAdd("text/plain");
                var sent = client.SendAsync(request);
                ServerPages.ManageAssignment(await accepted.WaitAsync(TimeSpan.FromSeconds(10)), assignments, null);
                return await sent;
            }
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                using var disabled = await Submit(password);
                Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
                Environment.SetEnvironmentVariable(variable, password);
                using var denied = await Submit("incorrect", dialog: true);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Equal("The administrator password is incorrect.", await denied.Content.ReadAsStringAsync());
                Assert.Empty(assignments.Active(key));
                using var assigned = await Submit(password);
                Assert.Equal(HttpStatusCode.SeeOther, assigned.StatusCode);
                Assert.Equal("alice", Assert.Single(assignments.Active(key)).Device.Mid);

                var section = ServerPages.LicenseList(new[] { file }, errors, assignments)
                    .Descendants("section").Single(s => s.Attribute("id") != null);
                var anchor = "#" + (string)section.Attribute("id");
                Assert.Equal("/licenses?change=assigned" + anchor, assigned.Headers.Location.OriginalString);
                using var unauthorizedRemoval = await Submit("incorrect", "release", dialog: true);
                Assert.Equal(HttpStatusCode.Forbidden, unauthorizedRemoval.StatusCode);
                Assert.Equal("alice", Assert.Single(assignments.Active(key)).Device.Mid);

                using var released = await Submit(password, "release", dialog: true);
                Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
                Assert.Equal("/licenses?change=released" + anchor, released.Headers.Location.OriginalString);
                Assert.Empty(assignments.Active(key));
                Assert.Empty(assignments.ReservedSeats(key));
                using var reassigned = await Submit(password, dialog: true);
                Assert.Equal(HttpStatusCode.NoContent, reassigned.StatusCode);
                Assert.Equal("alice", Assert.Single(assignments.Active(key)).Device.Mid);

                policy.ReassignmentCooldownDays = 2;
                using var removedWithCooldown = await Submit(password, "release", dialog: true);
                Assert.Equal(HttpStatusCode.NoContent, removedWithCooldown.StatusCode);
                var held = Assert.Single(assignments.ReservedSeats(key));
                Assert.True(held.ReusableAtUnixSeconds.HasValue);
                using var tooSoon = await Submit(password, dialog: true);
                Assert.Equal(HttpStatusCode.Conflict, tooSoon.StatusCode);
                Assert.Contains("cooldown", await tooSoon.Content.ReadAsStringAsync());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Fact]
        public void RefusesCacheOnlyUnverifiedBlockedAndExpiredLicenses()
        {
            var file = FileWith(1, Now - 5, "alice");
            file.ActivationFileName = null;
            Assert.False(Open(file).TryGetFile(key, out _));
            file.ActivationFileName = "license.skm";
            file.HasSignedAssignmentFields = false;
            Assert.False(Open(file).TryGetFile(key, out _));
            file.HasSignedAssignmentFields = true;
            var assignments = Open(file);
            policy.ValidUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
            Assert.Contains("configuration has expired", assignments.SignedResponse(key, false, "alice", null));
            policy.ValidUntil = DateTimeOffset.UtcNow.AddDays(1);
            file.LicenseKey.Block = true;
            Assert.Contains("blocked", assignments.SignedResponse(key, false, "alice", null));
            file.LicenseKey.Block = false;
            file.LicenseKey.Expires = DateTime.UtcNow.AddHours(-1);
            Assert.Contains("license has expired", assignments.SignedResponse(key, false, "alice", null));
        }

        public void Dispose()
        {
            publisher.Dispose();
            server.Dispose();
            SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }

        private LocalLicenseFiles FileStore(Dictionary<LAKey, LAResult> cache, NodeLockedAssignments assignments = null) =>
            new LocalLicenseFiles(DatabasePath, cache, assignments, policy.RSAPublicKey, policy.CacheLength, policy.ValidUntil);

        [Fact]
        public void EmptyLicensesPageExplainsHowToUploadOnlyWhenImportsAreSupported()
        {
            var cache = new Dictionary<LAKey, LAResult>();
            var files = FileStore(cache);
            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);

            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                var disabled = ServerPages.LicenseList(cache.Values, errors, localFiles: files, floating: floating);
                Assert.Contains(variable, disabled.Value);
                Assert.DoesNotContain("Import License File", disabled.Value);

                Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString());
                var enabled = ServerPages.LicenseList(cache.Values, errors, localFiles: files, floating: floating);
                Assert.Contains("Import License File", enabled.Value);
                Assert.Contains("activation folder", enabled.Value);
                Assert.DoesNotContain(variable, enabled.Value);

                var expired = new LocalLicenseFiles(DatabasePath, cache, null, policy.RSAPublicKey, 10, DateTimeOffset.UtcNow.AddDays(-1));
                Assert.DoesNotContain("Import License File",
                    ServerPages.LicenseList(cache.Values, errors, localFiles: expired, floating: floating).Value);
                Assert.DoesNotContain("Import License File",
                    ServerPages.LicenseList(cache.Values, errors, floating: floating).Value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Fact]
        public void UploadRetainsOriginalAndAssignmentsAcrossReplacementRemovalAndRestart()
        {
            var format = new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 };
            var cache = new Dictionary<LAKey, LAResult>();
            var assignments = Open();
            var store = FileStore(cache, assignments);
            var time = Now - 30;
            var original = Encoding.UTF8.GetBytes(FileWith(2, time, "alice").Response);
            Assert.Null(store.Import("first.skm", original));
            Assert.Null(assignments.Change(key, "bob", false));

            var renewed = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(FileWith(3, time + 10, "alice", "other").Response)).ToArray();
            Assert.Null(store.Import("renewal.skm", renewed));
            Assert.Null(store.Import("renewal.skm", renewed));
            Assert.NotNull(store.Import("older.skm", original));
            using (var connection = new SqliteConnection("Data Source=" + DatabasePath))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT content FROM local_license_files";
                Assert.Equal(renewed, (byte[])command.ExecuteScalar());
            }

            cache.Clear();
            assignments = Open();
            store = FileStore(cache, assignments);
            Assert.Equal(3, cache[format].LicenseKey.MaxNoOfMachines);
            Assert.Equal(new[] { "alice", "bob" }, assignments.Active(key).Select(seat => seat.Device.Mid));
            Assert.True(assignments.TryGetFile(key, out _));

            Assert.Null(store.Remove(key));
            Assert.False(assignments.TryGetFile(key, out _));
            var diskCache = Directory.CreateDirectory(Path.Combine(directory.FullName, "cache"));
            File.WriteAllBytes(Path.Combine(diskCache.FullName, "7.sample.1.skm"), original);
            store = FileStore(cache, Open());
            Helpers.LoadFromLocalCache(cache, _ => { }, directory.FullName, store);
            Assert.Empty(cache);
            Assert.False(store.IsUploaded(key));
            Assert.True(store.Manages(key));
        }

        [Fact]
        public void FolderFilesTakePrecedenceAndOnlyTheStoredCopyCanBeDeleted()
        {
            var file = FileWith(2, Now - 5, "alice");
            var bytes = Encoding.UTF8.GetBytes(file.Response);
            var format = new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 };
            var cache = new Dictionary<LAKey, LAResult>();
            var store = FileStore(cache);
            Assert.Null(store.Import("upload.skm", bytes));

            cache[format] = file;
            store = FileStore(cache);
            Assert.Single(store.Unavailable);
            Assert.False(store.IsUploaded(key));
            Assert.Contains("folder", store.Import("upload.skm", bytes));
            Assert.Null(store.Remove(key));
            Assert.Same(file, cache[format]);
            Assert.NotNull(store.Remove(key));

            cache.Clear();
            store = FileStore(cache);
            Assert.True(store.Manages(key));
            Assert.Empty(cache);
        }

        [Fact]
        public async Task RemoveFormReturnsToLicensesAndDeletesOnlyTheSelectedUpload()
        {
            var cache = new Dictionary<LAKey, LAResult>();
            var upload = FileWith(1, Now - 5);
            var folderKey = new LAKey { ProductId = 8, Key = "folder", SignMethod = 1 };
            var folder = new LAResult { LicenseKey = new SKM.V3.LicenseKey { ProductId = 8, Key = "folder" },
                ActivationFileName = "folder.skm" };
            cache.Add(folderKey, folder);
            var files = FileStore(cache);
            Assert.Null(files.Import("upload.skm", Encoding.UTF8.GetBytes(upload.Response)));

            var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            var baseUrl = $"http://localhost:{port}";
            using var listener = new HttpListener();
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };

            const string variable = "LICENSE_SERVER_ADMIN_PASSWORD";
            var previous = Environment.GetEnvironmentVariable(variable);
            var password = Guid.NewGuid().ToString();
            try
            {
                Environment.SetEnvironmentVariable(variable, password);
                var page = ServerPages.LicenseList(cache.Values, errors, localFiles: files);
                var gettingPage = client.GetStringAsync("/licenses");
                var pageRequest = await listener.GetContextAsync().WaitAsync(client.Timeout);
                ServerPages.WriteHtmlPage(pageRequest.Response, "Licenses", page.ToString(), "/licenses");
                // Native form POSTs send Origin: null under a no-referrer policy.
                Assert.Contains("<meta name=\"referrer\" content=\"same-origin\">", await gettingPage);

                var form = page.Descendants("form").Single(element => (string)element.Attribute("action") == ServerPages.RemovePath);
                var fields = form.Descendants("input").ToDictionary(input => (string)input.Attribute("name"), input => (string)input.Attribute("value"));
                async Task<HttpResponseMessage> Submit(string origin, string suppliedPassword)
                {
                    fields["password"] = suppliedPassword;
                    using var request = new HttpRequestMessage(HttpMethod.Post, (string)form.Attribute("action"))
                        { Content = new FormUrlEncodedContent(fields) };
                    request.Headers.Add("Origin", origin);
                    var sending = client.SendAsync(request);
                    ServerPages.ManageLicenseFile(await listener.GetContextAsync().WaitAsync(client.Timeout), files);
                    return await sending;
                }

                using var missingOrigin = await Submit("null", password);
                Assert.Equal(HttpStatusCode.Forbidden, missingOrigin.StatusCode);
                using var incorrectPassword = await Submit(baseUrl, "incorrect");
                Assert.Equal(HttpStatusCode.Forbidden, incorrectPassword.StatusCode);
                Assert.True(files.IsUploaded(key));

                using var removed = await Submit(baseUrl, password);
                Assert.Equal(HttpStatusCode.SeeOther, removed.StatusCode);
                Assert.Equal("/licenses?change=removed", removed.Headers.Location.OriginalString);
                Assert.False(files.IsUploaded(key));
                Assert.Same(folder, Assert.Single(cache).Value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Fact]
        public void FailedSignatureLeavesThePreviouslyImportedFileInPlace()
        {
            var original = FileWith(2, Now - 20, "alice");
            var cache = new Dictionary<LAKey, LAResult>();
            var store = FileStore(cache);
            Assert.Null(store.Import("valid.skm", Encoding.UTF8.GetBytes(original.Response)));
            var wrong = JObject.Parse(FileWith(4, Now - 5).Response);
            wrong["Signature"] = JObject.Parse(original.Response)["Signature"];
            Assert.NotNull(store.Import("wrong.skm", Encoding.UTF8.GetBytes(wrong.ToString())));
            Assert.Equal("valid.skm", store.StoredName(key));
            Assert.Equal(2, Assert.Single(cache).Value.LicenseKey.MaxNoOfMachines);

            policy.ValidUntil = DateTimeOffset.UtcNow.AddDays(-1);
            cache.Clear();
            store = FileStore(cache);
            Assert.Empty(cache);
            Assert.Single(store.Unavailable);
            Assert.Null(store.Remove(key));
        }
    }
}
