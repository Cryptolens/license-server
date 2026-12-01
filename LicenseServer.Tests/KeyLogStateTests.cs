using System.Collections.Specialized;
using System.Linq;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        [Fact]
        public void ActivationDenialsDistinguishPublisherLimitsFromLocalPolicy()
        {
            var file = FileWith(2, Now - 30, "alice", "bob");
            var named = Open(file);
            var log = new ActivityLog(DatabasePath);

            // An unassigned device requires an administrator even if another seat becomes available.
            Assert.Contains("no local assignment", named.SignedResponse(key, false, "unknown", null));
            file.LicenseKey.Block = true;
            Assert.Contains("blocked", named.SignedResponse(key, false, "alice", null));
            Assert.Contains("blocked", named.SignedResponse(key, true, null, null));
            named = Open(FileWith(1, Now - 5, "alice"));
            Assert.Contains("exceed", named.SignedResponse(key, false, "alice", null));

            var denied = Export(log).Where(e => e["Event"] == "Activate" || e["Event"] == "GetKey");
            Assert.Equal(new[] { "-2", "2020", "-2", "2022" }, denied.Select(e => e["State"]));
        }

        [Fact]
        public void ForwardedEventsUseOnlyStatesEstablishedByTheRequestAndResponse()
        {
            var log = new ActivityLog(DatabasePath);
            var signed = FileWith(5, Now - 10, "floating-overdraft:desk", "floating:other");
            void RecordActivation(string machine, int? allowance)
            {
                var entry = new ActivityEvent("Activate", key, machine) { Source = "forwarded", MaxOverdraft = allowance };
                entry.ObserveForwardedActivation(signed);
                log.TryRecord(entry, KeyLogStates.Success);
            }

            RecordActivation("desk", 2);
            RecordActivation("other", 2);
            RecordActivation("absent", 2);
            RecordActivation("absent", 0);
            RecordActivation("desk", null);
            foreach (var flag in new[] { "true", "false", null })
            {
                var form = new NameValueCollection { ["ProductId"] = "7", ["Key"] = key.Key, ["Floating"] = flag };
                var entry = ActivityEvent.Request(APIMethod.Deactivate, form);
                entry.Source = "forwarded";
                log.TryRecord(entry, flag == null ? KeyLogStates.Unknown : KeyLogStates.Success);
            }

            var states = Export(log).Select(e => e["State"]);
            Assert.Equal(new[] { "2015", "2014", "-1", "2014", "-1", "6011", "6010", "-4" }, states);
        }

        [Theory]
        [InlineData(KeyLogStates.Denied)]
        [InlineData(KeyLogStates.Error)]
        [InlineData(KeyLogStates.Unknown)]
        public void ACounterRequestWithoutAHostedResultKeepsItsLocalStateAfterRestart(short state)
        {
            var log = new ActivityLog(DatabasePath);
            var entry = new ActivityEvent("IncrementIntValueToKey", key) { Before = 5, After = 5 };
            log.TryRecord(entry, state);

            var recorded = Assert.Single(Export(log));
            Assert.Equal(state.ToString(), recorded["State"]);
            Assert.Equal("IncrementIntValueToKey", recorded["Event"]);

            var restarted = new ActivityLog(DatabasePath);
            restarted.Initialize();
            Assert.Equal(recorded, Assert.Single(Export(restarted)));
        }

        [Fact]
        public void KeyLogStoresTheMethodOnlyWhenTheStateAndDeviceCannotIdentifyIt()
        {
            var log = new ActivityLog(DatabasePath);
            log.TryRecord(new ActivityEvent("IncrementIntValueToKey", key), KeyLogStates.Success);
            log.TryRecord(new ActivityEvent("IncrementIntValueToMachineCode", key, "desk"), KeyLogStates.Success);
            log.TryRecord(new ActivityEvent("IncrementIntValueToKey", key, "desk"), KeyLogStates.Success);
            log.TryRecord(new ActivityEvent("GetKey", key), KeyLogStates.Success);

            var rows = Export(log);
            Assert.Equal(new[] { "IncrementIntValueToKey", "IncrementIntValueToMachineCode", "IncrementIntValueToKey", "GetKey" },
                rows.Select(row => row["Event"]));
            Assert.Equal(new[] { "8014", "8014", "8014", "-1" }, rows.Select(row => row["State"]));
            Assert.Equal(new string[] { null, null, "IncrementIntValueToKey", "GetKey" },
                rows.Select(row => (string)StoredEvent(log, row)["event"]));

            using var connection = log.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM pragma_table_info('key_logs') WHERE name IN ('operation','outcome','action','counter_scope')";
            Assert.Null(command.ExecuteScalar());
        }
    }
}
