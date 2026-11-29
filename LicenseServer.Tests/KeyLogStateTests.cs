using System.Collections.Specialized;
using System.Linq;
using Newtonsoft.Json.Linq;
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

            var denied = Export(log)["events"].Where(e => (string)e["Outcome"] == "denied");
            Assert.Equal(new int?[] { null, 2020, null, 2022 }, denied.Select(e => (int?)e["State"]));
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
                log.TryRecord(entry, "success");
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
                log.TryRecord(entry, flag == null ? "unknown" : "success");
            }

            var states = Export(log)["events"].Select(e => (int?)e["State"]);
            Assert.Equal(new int?[] { 2015, 2014, null, 2014, null, 6011, 6010, null }, states);
        }

        [Fact]
        public void ACounterDenialWithoutAStateStaysUnclassifiedAfterRestart()
        {
            var log = new ActivityLog(DatabasePath);
            var entry = new ActivityEvent("IncrementIntValueToKey", key) { Before = 5, After = 5 };
            log.TryRecord(entry, "denied");

            var recorded = Export(log)["events"].Single();
            Assert.Null(recorded["State"]);

            var restarted = new ActivityLog(DatabasePath);
            restarted.Initialize();
            Assert.True(JToken.DeepEquals(recorded, Export(restarted)["events"].Single()));
        }
    }
}
