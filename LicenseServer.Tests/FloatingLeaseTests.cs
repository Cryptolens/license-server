using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed class FloatingLeaseTests : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("lease-tests-");
        private string DatabasePath => Path.Combine(directory.FullName, "license-service.sqlite");
        private readonly FloatingLeaseStore store;

        public FloatingLeaseTests()
        {
            store = new FloatingLeaseStore(ServerDatabase.PreparePath(directory.FullName));
        }

        [Fact]
        public void FullLicenseStaysFullAcrossRestartUntilReleased()
        {
            Assert.NotNull(Grant(store, "one"));
            Assert.NotNull(Grant(store, "two"));
            var restarted = new FloatingLeaseStore(DatabasePath);

            Assert.Null(Grant(restarted, "three"));
            Assert.Equal(2, restarted.GetActive(1, "sample").Count);
            Assert.True(restarted.Release(1, "sample", "one"));
            Assert.False(restarted.Release(1, "sample", "one"));
            Assert.NotNull(Grant(restarted, "three"));
        }

        [Fact]
        public void RenewalPreservesStartAndUpdatesLastRenewalAndExpiry()
        {
            Grant(store, "one");
            using (var connection = OpenDatabase())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT activated_at = last_renewed_at FROM floating_leases;";
                Assert.Equal(1L, command.ExecuteScalar());
                command.CommandText = "UPDATE floating_leases SET activated_at = 100, last_renewed_at = 110;";
                command.ExecuteNonQuery();
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expires = store.TryGrant(1, "sample", "one", "Desk", "127.0.0.1:1234", 600, 1,
                lease => new DateTimeOffset(lease.FloatingExpires.Value).ToUnixTimeSeconds().ToString());
            Assert.NotNull(expires);
            Assert.NotNull(store.TryGrant(1, "sample", "one", "Desk", "127.0.0.1:1234", 1, 1, lease => "renewed"));

            using (var connection = OpenDatabase())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT activated_at, last_renewed_at, expires_at FROM floating_leases;";
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(100, reader.GetInt64(0));
                Assert.True(reader.GetInt64(1) >= now);
                Assert.Equal(long.Parse(expires), reader.GetInt64(2));
                Assert.False(reader.Read());
            }

            var machine = Assert.Single(store.GetActive(1, "sample"));
            Assert.Equal("Desk", machine.FriendlyName);
            Assert.Equal("127.0.0.1:1234", machine.IP);
            var seats = store.GetActiveByLicense();
            var seat = Assert.Single(seats[new LAKeyGeneral { ProductId = 1, Key = "sample" }]);
            Assert.True(seat.LastActiveUtc >= DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime);
            Assert.Equal(DateTime.UnixEpoch.AddSeconds(100), machine.Time);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ExpiredLeaseReleasesCapacityAndStartsFresh(bool restart)
        {
            Grant(store, "one", limit: 1);
            using (var connection = OpenDatabase())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE floating_leases SET activated_at = 1, last_renewed_at = 2, expires_at = 3;";
                command.ExecuteNonQuery();
            }

            var current = restart ? new FloatingLeaseStore(DatabasePath) : store;
            Assert.Empty(current.GetActive(1, "sample"));
            current.GetActiveCounts(out var licenses, out var machines);
            Assert.Equal(0, licenses);
            Assert.Equal(0, machines);
            Assert.NotNull(Grant(current, "one", limit: 1));
            Assert.True(Assert.Single(current.GetActive(1, "sample")).Time > DateTime.UnixEpoch.AddSeconds(3));
        }

        [Fact]
        public async Task ConcurrentConnectionsCannotBothClaimTheLastSeat()
        {
            var other = new FloatingLeaseStore(DatabasePath);
            using var start = new Barrier(2);
            Task<string> Claim(FloatingLeaseStore database, string machine) => Task.Run(() =>
            {
                Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
                return Grant(database, machine, limit: 1);
            });

            var results = await Task.WhenAll(Claim(store, "one"), Claim(other, "two"));
            Assert.Single(results, result => result != null);
            Assert.Single(store.GetActive(1, "sample"));
        }

        [Fact]
        public void SigningFailureRollsBackAndLicensePoolsAreIndependent()
        {
            Assert.Throws<InvalidOperationException>(() => store.TryGrant(1, "sample", "one", null, null, 60, 1,
                lease => throw new InvalidOperationException("test signing failure")));
            Assert.NotNull(Grant(store, "two", limit: 1));
            Assert.NotNull(Grant(store, "two", limit: 1, product: 2));
            Assert.NotNull(Grant(store, "two", limit: 1, key: "other"));
            store.GetActiveCounts(out var licenses, out var machines);
            Assert.Equal(3, licenses);
            Assert.Equal(3, machines);
        }

        [Fact]
        public void OverviewShowsTheNextFiveUnexpiredLeasesAcrossLoadedLicenses()
        {
            var loaded = new[] { new LAKey { ProductId = 1, Key = "a" }, new LAKey { ProductId = 2, Key = "b" } };
            string Lease(int product, string key, string id, int seconds) =>
                store.TryGrant(product, key, id, "Desk " + id, null, seconds, 0, _ => "ok");
            var empty = ServerPages.Overview("Test", null, 0, floating: store.ActiveByExpiry(loaded));
            Assert.Contains("No active floating leases.", empty.Value);
            Assert.DoesNotContain("Recent Named-User Activations", empty.Value);

            for (var i = 6; i >= 1; i--)
            {
                var license = loaded[i % 2];
                Assert.NotNull(Lease(license.ProductId, license.Key, "user-" + i, i * 120));
            }
            Assert.NotNull(Lease(3, "a", "unloaded", 30));
            Assert.NotNull(Lease(1, "a", "released", 30));
            Assert.True(store.Release(1, "a", "released"));
            Assert.NotNull(Lease(2, "b", "expired", 30));
            using (var connection = OpenDatabase())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE floating_leases SET expires_at=1 WHERE machine_code='expired'";
                command.ExecuteNonQuery();
            }

            var page = ServerPages.Overview("Test", null, 0, floating: store.ActiveByExpiry(loaded));
            var rows = page.Descendants("tbody").Single().Elements("tr").ToList();
            Assert.Equal(Enumerable.Range(1, 5).Select(i => "user-" + i), rows.Select(row => row.Element("td").Value));
            Assert.Equal(new[] { "b", "a", "b", "a", "b" }, rows.Select(row => row.Descendants("a").Single().Value));
            Assert.All(rows, row => Assert.StartsWith("/licenses#seats-floating-", (string)row.Descendants("a").Single().Attribute("href")));
            Assert.Contains("Expires (UTC)", page.Value);
            Assert.Contains("View All Licenses", page.Value);
            Assert.Empty(page.Descendants("form"));
        }

        [Fact]
        public void OnlineFloatingLeasesAppearWithoutALoadedLicenseAfterRestart()
        {
            Assert.NotNull(Grant(store, "online-device", key: "hosted-license"));
            var reopened = new FloatingLeaseStore(DatabasePath);
            var noLoadedLicenses = Array.Empty<LAResult>();
            var noFileErrors = new System.Collections.Generic.Dictionary<string, string>();

            var licenses = ServerPages.LicenseList(noLoadedLicenses, noFileErrors,
                floating: reopened, showOnlineLeases: true);
            Assert.DoesNotContain("No licenses are loaded", licenses.Value);
            Assert.Contains("hosted-license", licenses.Value);
            Assert.Contains("Active Floating Leases (1)", licenses.Value);
            Assert.Contains("online-device", licenses.Value);
            Assert.Contains("No licenses are loaded", ServerPages.LicenseList(noLoadedLicenses, noFileErrors, floating: reopened).Value);

            var overview = ServerPages.Overview("Online ML-DSA", null, 0, floating: reopened.ActiveByExpiry(null));
            var leaseLink = overview.Descendants("a").Single(link => link.Value == "hosted-license");
            var anchor = ((string)leaseLink.Attribute("href")).Split('#').Last();
            Assert.Contains(licenses.Descendants("section"), section => (string)section.Attribute("id") == anchor);

            var loaded = new LAResult
            {
                LicenseKey = new SKM.V3.LicenseKey { ProductId = 1, Key = "hosted-license" },
                SignDate = DateTime.UtcNow
            };
            var merged = ServerPages.LicenseList(new[] { loaded }, noFileErrors, floating: reopened, showOnlineLeases: true);
            Assert.Single(merged.Descendants("details"), card => (string)card.Attribute("class") == "license-card");

            Assert.True(reopened.Release(1, "hosted-license", "online-device"));
            Assert.Contains("No licenses are loaded", ServerPages.LicenseList(noLoadedLicenses, noFileErrors,
                floating: reopened, showOnlineLeases: true).Value);
        }

        private static string Grant(FloatingLeaseStore database, string machine, int limit = 2, int product = 1, string key = "sample")
        {
            return database.TryGrant(product, key, machine, null, null, 120, limit, lease => lease.Mid);
        }

        private SqliteConnection OpenDatabase()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
            connection.Open();
            return connection;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
