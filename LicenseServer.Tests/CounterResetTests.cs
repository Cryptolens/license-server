using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SKM.V3;
using Xunit;

namespace LicenseServer.Tests
{
    public sealed partial class NodeLockedTests
    {
        private LAResult ResetFile(long signedAt, int opening, int quota, int frequency = 1, bool disable = false, string counter = "runs")
        {
            var rules = disable ? "[]" : JsonConvert.SerializeObject(new[] { new { Name = counter, Freq = frequency, Default = quota } });
            return SignTestLicense(new LicenseKeyPI
            {
                ProductId = key.ProductId, Key = key.Key, ID = 42, Created = signedAt - 100, SignDate = signedAt,
                Expires = Now + 86400, MaxNoOfMachines = 2,
                ActivatedMachines = new List<ActivationDataPIV3> { new ActivationDataPIV3 { Mid = "desktop", Time = signedAt } },
                DataObjects = new List<DataObject> {
                    new DataObject { Id = 19, Name = counter, IntValue = opening },
                    new DataObject { Id = 20, Name = CounterResets.PolicyName, StringValue = rules }
                }
            });
        }

        private JObject CounterCall(ActivityLog log, LocalLicenseFiles files, LAResult file, string method, string form, string machine = null)
        {
            var activity = new ActivityEvent(method, key, machine);
            return JObject.Parse(UsageCounters.Execute(log, activity, HttpUtility.ParseQueryString(form), file,
                null, files, 30, policy.ValidUntil));
        }

        private static long ResetQuery(ActivityLog log, string sql)
        {
            using var connection = log.Open();
            using var command = connection.CreateCommand();
            // This private fixture helper runs only SQL literals from the tests below on their temporary database.
            command.CommandText = sql; // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
            return Convert.ToInt64(command.ExecuteScalar());
        }

        [Fact]
        public void SignedReplacementPreservesSpentCreditsAndFinishesTheCurrentPeriod()
        {
            var log = new ActivityLog(DatabasePath);
            var files = FileStore(new Dictionary<LAKey, LAResult>());
            long signedAt = Now - 90;
            var file = ResetFile(signedAt, 5, 5);
            void Import(LAResult f) => Assert.Null(files.Import("license.skm", Encoding.UTF8.GetBytes(f.Response)));
            int Balance() => (int)Assert.Single(CounterCall(log, files, file, "ListDataObjectsToKey", "")["DataObjects"])["IntValue"];

            Import(file);
            Assert.Equal(0, (int)CounterCall(log, files, file, "DecrementIntValueToKey", "Name=runs&IntValue=3&EnableBound=true&Bound=0")["Result"]);
            Assert.Equal(2, Balance());
            var originalEnd = ResetQuery(log, "SELECT next_reset FROM counter_reset_rules");

            var old = file;
            file = ResetFile(signedAt + 20, 10, 10, 7);
            Import(file);
            Import(file);
            files = FileStore(new Dictionary<LAKey, LAResult>());
            Assert.Equal(7, Balance());
            Assert.Equal(originalEnd, ResetQuery(log, "SELECT next_reset FROM counter_reset_rules"));
            Assert.NotNull(files.Import("older.skm", Encoding.UTF8.GetBytes(old.Response)));
            Assert.Equal(7, Balance());
            var change = Assert.Single(Export(log), e => e["Event"] == "CounterQuotaChanged");
            Assert.Equal(2, (int)StoredEvent(log, change)["value_before"]);
            Assert.Equal(7, (int)StoredEvent(log, change)["value_after"]);

            using (var connection = log.Open())
            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                CounterResets.ApplyDue(transaction, key, originalEnd);
                transaction.Commit();
            }
            long newEnd = ResetQuery(log, "SELECT next_reset FROM counter_reset_rules");
            Assert.True(newEnd > originalEnd);
            Assert.Equal(0, DateTimeOffset.FromUnixTimeSeconds(newEnd).DayOfYear % 7);
            Assert.Equal(10, Balance());
            file = ResetFile(signedAt + 40, 50, 0, disable: true);
            Import(file);
            Assert.Equal(0, ResetQuery(log, "SELECT COUNT(*) FROM counter_reset_rules"));
            Assert.Equal(10, Balance());
        }

        [Fact]
        public async Task DowntimeAndConcurrentUseRefillOnlyOnceAndLeaveMachineCountersAlone()
        {
            var log = new ActivityLog(DatabasePath);
            var files = FileStore(new Dictionary<LAKey, LAResult>());
            var file = ResetFile(Now - 3 * 86400, 0, 5);
            Assert.Null(files.Import("license.skm", Encoding.UTF8.GetBytes(file.Response)));
            Assert.Equal(0, (int)CounterCall(log, files, file, "AddDataObjectToMachineCode", "Name=runs&IntValue=71", "desktop")["Result"]);
            Assert.Equal(0, ResetQuery(log, "SELECT COUNT(*) FROM key_logs WHERE event='CounterReset'"));

            var calls = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
                (int)CounterCall(log, files, file, "DecrementIntValueToKey", "Id=19&IntValue=1&EnableBound=true&Bound=0")["Result"])).ToArray();
            Assert.Equal(5, (await Task.WhenAll(calls)).Count(result => result == 0));
            files = FileStore(new Dictionary<LAKey, LAResult>());
            Assert.Equal(0, (int)Assert.Single(CounterCall(log, files, file, "ListDataObjectsToKey", "")["DataObjects"])["IntValue"]);
            Assert.Equal(71, (int)Assert.Single(CounterCall(log, files, file, "ListDataObjectsToMachineCode", "", "desktop")["DataObjects"])["IntValue"]);
            var reset = Assert.Single(Export(log), e => e["Event"] == "CounterReset");
            Assert.Equal("19", reset["DOId"]);
            Assert.Equal(0, (int)StoredEvent(log, reset)["value_before"]);
            Assert.Equal(5, (int)StoredEvent(log, reset)["value_after"]);

            ResetQuery(log, "UPDATE counter_reset_rules SET next_reset=1");
            Assert.Equal(5, (int)Assert.Single(CounterCall(log, files, file, "ListDataObjectsToKey", "")["DataObjects"])["IntValue"]);
        }

        [Fact]
        public void ApplicationsCannotCreateOrAdjustThePublisherPolicy()
        {
            var log = new ActivityLog(DatabasePath);
            var files = FileStore(new Dictionary<LAKey, LAResult>());
            var file = ResetFile(Now - 60, 4, 5);
            Assert.Null(files.Import("license.skm", Encoding.UTF8.GetBytes(file.Response)));
            Assert.Equal(1, (int)CounterCall(log, files, file, "AddDataObjectToKey", "Name=cryptolens_dobjreset&StringValue=[]")["Result"]);
            Assert.Equal(1, (int)CounterCall(log, files, file, "IncrementIntValueToKey", "Id=20&IntValue=1")["Result"]);
            Assert.Equal(1, (int)CounterCall(log, files, file, "DecrementIntValueToKey", "Name=cryptolens_dobjreset&IntValue=1")["Result"]);
            Assert.Single(CounterCall(log, files, file, "ListDataObjectsToKey", "")["DataObjects"]);

            var tampered = JObject.Parse(file.Response);
            var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String((string)tampered["LicenseKey"])));
            payload["DataObjects"][1]["StringValue"] = "[]";
            tampered["LicenseKey"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToString()));
            Assert.NotNull(files.Import("changed.skm", Encoding.UTF8.GetBytes(tampered.ToString())));
            Assert.Equal(5, ResetQuery(log, "SELECT quota FROM counter_reset_rules"));
        }

        [Theory]
        [InlineData("[{\"Name\":\"runs\",\"Freq\":1.5,\"Default\":5}]")]
        [InlineData("[{\"Name\":\"runs\",\"Freq\":0,\"Default\":5}]")]
        [InlineData("[{\"Name\":\"runs\",\"Freq\":1}]")]
        [InlineData("[{\"Name\":\"runs\",\"Freq\":1,\"Default\":2147483648}]")]
        [InlineData("[{\"Name\":\"runs\",\"Freq\":1,\"Default\":1},{\"Name\":\"runs\",\"Freq\":1,\"Default\":2}]")]
        public void MalformedResetRulesAreRejected(string json)
        {
            var policyObject = new DataObject { Name = CounterResets.PolicyName, StringValue = json };
            Assert.Throws<InvalidDataException>(() => CounterResets.ReadRules(new[] { policyObject }));
        }

        [Fact]
        public void AnOlderFolderFileCannotRenameAnExistingCounterOrRestoreItsOldQuota()
        {
            var log = new ActivityLog(DatabasePath);
            var format = new LAKey { ProductId = key.ProductId, Key = key.Key, SignMethod = 1 };
            long signedAt = Now - 60;
            var stale = ResetFile(signedAt, 50, 50, counter: "old_name");
            var current = ResetFile(signedAt + 10, 5, 5);
            FileStore(new Dictionary<LAKey, LAResult> { [format] = current });
            FileStore(new Dictionary<LAKey, LAResult> { [format] = stale });

            Assert.Equal(5, ResetQuery(log, "SELECT int_value FROM usage_counters WHERE name='runs'"));
            Assert.Equal(5, ResetQuery(log, "SELECT quota FROM counter_reset_rules WHERE name='runs'"));
            Assert.Equal(0, ResetQuery(log, "SELECT COUNT(*) FROM usage_counters WHERE name='old_name'"));
        }

        [Fact]
        public void ResetAndScheduleRollBackIfAuditWriteFails()
        {
            var log = new ActivityLog(DatabasePath);
            var files = FileStore(new Dictionary<LAKey, LAResult>());
            var file = ResetFile(Now - 3 * 86400, 1, 5);
            Assert.Null(files.Import("license.skm", Encoding.UTF8.GetBytes(file.Response)));
            var periodEnd = ResetQuery(log, "SELECT next_reset FROM counter_reset_rules");
            ResetQuery(log, @"CREATE TRIGGER fail_reset BEFORE INSERT ON key_logs WHEN NEW.event='CounterReset'
                BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END");

            Assert.Throws<SqliteException>(() => CounterCall(log, files, file, "ListDataObjectsToKey", ""));
            Assert.Equal(1, ResetQuery(log, "SELECT int_value FROM usage_counters WHERE object_id=19"));
            Assert.Equal(periodEnd, ResetQuery(log, "SELECT next_reset FROM counter_reset_rules"));

            ResetQuery(log, "DROP TRIGGER fail_reset");
            Assert.Equal(5, (int)Assert.Single(CounterCall(log, files, file, "ListDataObjectsToKey", "")["DataObjects"])["IntValue"]);
            Assert.Equal(1, ResetQuery(log, "SELECT COUNT(*) FROM key_logs WHERE event='CounterReset'"));
        }
    }
}
