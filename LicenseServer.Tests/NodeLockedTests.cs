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
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed class NodeLockedTests : IDisposable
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
        {
            var payload = new LicenseKeyPI { Key = key.Key, ProductId = key.ProductId, ID = 42, F3 = true,
                MaxNoOfMachines = seats, Created = signedAt - 60, SignDate = signedAt, Expires = signedAt + 86400,
                ActivatedMachines = ids.Select(id => new ActivationDataPIV3 { Mid = id, Time = signedAt }).ToList() };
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
        public void SeedsOnceAndSignsOnlyCurrentAssignmentsAcrossRestarts()
        {
            var signed = Now - 60;
            var first = FileWith(3, signed, "alice", "bob", "floating:old");
            var assignments = Open(first);
            Assert.Equal(new[] { "alice", "bob" }, assignments.Active(key).Select(x => x.Mid));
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
        public async Task FloatingAndNamedGrantsShareCapacityAndCooldown()
        {
            var file = FileWith(1, Now - 5);
            policy.ReassignmentCooldownDays = 1;
            var assignments = Open(file);
            string Float() => floating.TryGrant(key.ProductId, key.Key, "float", null, null, 60, 1, _ => "ok", true);
            var grant = Task.Run(Float);
            var assign = Task.Run(() => assignments.Change(key, "alice", false));
            var floatingResult = await grant;
            var namedResult = await assign;
            Assert.NotEqual(floatingResult != null, namedResult == null);
            if (floatingResult != null)
            {
                var combined = Verified(assignments.SignedResponse(key, true, null, floating));
                Assert.Equal("floating:float", (string)combined["ActivatedMachines"].Single()["Mid"]);
                Assert.True(floating.Release(key.ProductId, key.Key, "float"));
                Assert.Null(assignments.Change(key, "alice", false));
            }
            Assert.Null(assignments.Change(key, "alice", false));
            Assert.Null(assignments.Change(key, "alice", true));
            assignments = Open(file);
            Assert.Empty(assignments.Active(key));
            Assert.NotNull(assignments.Change(key, "bob", false));
            Assert.Null(Float());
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
            Assert.NotNull(assignments.Change(key, "unidentified-import:1", true));
            Assert.NotNull(assignments.Change(key, "bob", false));
        }

        [Fact]
        public void SmallerRenewalRequiresReleasingExcessSeats()
        {
            var signed = Now - 60;
            Open(FileWith(3, signed, "alice", "bob"));
            var reduced = Open(FileWith(1, signed + 5));
            Assert.Contains("exceed", reduced.SignedResponse(key, false, "alice", null));
            Assert.Null(reduced.Change(key, "bob", true));
            Assert.Equal("alice", (string)Verified(reduced.SignedResponse(key, false, "alice", null))["ActivatedMachines"].Single()["Mid"]);
        }

        [Fact]
        public void OlderSignedConfigurationsLeaveNamedManagementOff()
        {
            var current = MessagePack.MessagePackSerializer.Serialize(policy);
            LicenseServerConfiguration Read(byte[] data)
            {
                var envelope = new SerializedLSC { LSC = data, Signature = publisher.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) };
                return Helpers.ReadConfiguration(Convert.ToBase64String(MessagePack.MessagePackSerializer.Serialize(envelope)), policy.RSAPublicKey);
            }
            Assert.True(Read(current).AllowLocalNodeLockedActivations);
            // The original contract was an eleven-element array. Our sample adds two single-byte fields.
            Assert.Equal(0x9d, current[0]);
            var old = current.Take(current.Length - 2).ToArray();
            old[0] = 0x9b;
            Assert.False(Read(old).AllowLocalNodeLockedActivations);
            Assert.Null(Read(old).ReassignmentCooldownDays);
        }

        [Fact]
        public async Task DashboardFormRequiresAdministratorPasswordToChangeSeats()
        {
            var assignments = Open(FileWith(2, Now - 5));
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
            async Task<HttpStatusCode> Submit(string credential)
            {
                var accepted = listener.GetContextAsync();
                using var body = new FormUrlEncodedContent(new Dictionary<string, string>
                    { ["productId"] = "7", ["key"] = key.Key, ["action"] = "assign", ["machineCode"] = "alice", ["password"] = credential });
                var sent = client.PostAsync(ServerPages.AssignmentPath, body);
                ServerPages.ManageAssignment(await accepted.WaitAsync(TimeSpan.FromSeconds(10)), assignments);
                using var response = await sent;
                return response.StatusCode;
            }
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                Assert.Equal(HttpStatusCode.Forbidden, await Submit(password));
                Environment.SetEnvironmentVariable(variable, password);
                Assert.Equal(HttpStatusCode.Forbidden, await Submit("incorrect"));
                Assert.Empty(assignments.Active(key));
                Assert.Equal(HttpStatusCode.SeeOther, await Submit(password));
                Assert.Equal("alice", Assert.Single(assignments.Active(key)).Mid);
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
    }
}
