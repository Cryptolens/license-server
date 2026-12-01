using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using SKM.V3;
using Xunit;

namespace LicenseServer.Tests
{
    public class LicensePageTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void OverviewLinksToLicenseErrorsOnlyWhenPresent(int errorCount)
        {
            var errors = Enumerable.Range(1, errorCount).ToDictionary(i => $"license-{i}.skm", i => "Could not be read.");
            var overview = ServerPages.Overview("Test configuration", null, errors.Count);
            var details = ServerPages.LicenseList(Array.Empty<LAResult>(), errors);

            if (errorCount == 0)
            {
                Assert.Empty(overview.Descendants("a"));
                Assert.DoesNotContain("could not be loaded", overview.Value);
                return;
            }

            var notice = overview.Elements().First();
            Assert.Contains(errorCount == 1 ? "1 license file or folder" : "2 license files or folders", notice.Value);
            var link = Assert.Single(notice.Elements("a"));
            var errorPanel = Assert.Single(details.Elements("section"));
            Assert.Equal("/licenses#" + errorPanel.Attribute("id").Value, (string)link.Attribute("href"));
            Assert.Equal(errorCount, errorPanel.Descendants("tbody").Single().Elements("tr").Count());
        }

        [Fact]
        public void SummaryUsesNewestCopyAndDetailsKeepNodeLockedDevicesSeparate()
        {
            var license = new LicenseKey
            {
                ProductId = 42, Key = "sample", Expires = new DateTime(2030, 12, 1), F3 = true,
                ActivatedMachines = new List<ActivationData>
                {
                    new ActivationData { Mid = "device-1", FriendlyName = "Desk <east>", IP = "private-ip" },
                    new ActivationData { Mid = "floating:temporary" },
                    new ActivationData { Mid = "floating-overdraft:temporary" },
                    new ActivationData { Mid = "", FriendlyName = "Workshop", Time = new DateTime(2026, 11, 28, 21, 41, 0, DateTimeKind.Utc) }
                },
                DataObjects = new List<DataObject>
                {
                    new DataObject { Name = "cryptolens_features", StringValue = "[\"Export\",[\"Voice\",[\"Record\"]]]" },
                    new DataObject { Name = "internal", StringValue = "private-value" }
                }
            };
            var older = new LAResult { LicenseKey = license, SignDate = new DateTime(2025, 1, 1) };
            var current = new LAResult { LicenseKey = license, SignDate = new DateTime(2026, 1, 1), ActivationFileName = "renewal.skm" };

            var page = ServerPages.LicenseList(new[] { older, current }, new Dictionary<string, string>());
            var card = Assert.Single(page.Elements("details"));
            Assert.Null(card.Attribute("open"));
            var summary = card.Element("summary").Value;
            Assert.Contains("42", summary);
            Assert.Contains("2030-12-01", summary);
            Assert.Contains("renewal.skm", summary);
            Assert.DoesNotContain("device-1", summary);
            Assert.Contains("F3 On", card.Value);
            Assert.Contains("F4 Off", card.Value);
            Assert.Contains(card.Descendants("li"), li => li.Value == "VoiceRecord" && li.Element("ul") != null);
            Assert.Contains("Device Activations (2)", card.Value);
            var rows = card.Descendants("tbody").Single().Elements("tr").ToList();
            Assert.Equal(2, rows.Count);
            Assert.Equal("device-1", rows[0].Element("td").Value);
            Assert.Equal(new[] { "Not provided", "Workshop", "2026-11-28 21:41" }, rows[1].Elements("td").Select(cell => cell.Value));
            Assert.Contains("Desk &lt;east&gt;", card.ToString());
            Assert.DoesNotContain("temporary", card.Value);
            Assert.DoesNotContain("private-", card.Value);
        }

        [Fact]
        public void FolderLoadReportsOnlyBasenamesAndAcceptsValidFilesAlongsideFailures()
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(directory.FullName, "good.skm"), "{\"productId\":1,\"key\":\"sample\"}");
                File.WriteAllText(Path.Combine(directory.FullName, "bad.skm"), "invalid-data");
                var cache = new Dictionary<LAKey, LAResult>();
                var errors = new Dictionary<string, string>();

                Assert.False(Helpers.LoadLicenseFromPath(cache, new ConcurrentDictionary<LAKey, string>(),
                    directory.FullName, _ => { }, errors));
                var entry = Assert.Single(cache.Values);
                Assert.Equal("good.skm", entry.ActivationFileName);
                var page = ServerPages.LicenseList(cache.Values, errors);
                Assert.Contains("bad.skm", page.Value);
                Assert.Contains("could not be read", page.Value);
                Assert.DoesNotContain(directory.FullName, page.Value);
                Assert.DoesNotContain("invalid-data", page.Value);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }
}
