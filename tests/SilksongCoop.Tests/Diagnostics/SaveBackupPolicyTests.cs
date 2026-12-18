using System;
using System.Collections.Generic;
using SilksongCoop.Core.Diagnostics;
using Xunit;

namespace SilksongCoop.Tests.Diagnostics
{
    public class SaveBackupPolicyTests
    {
        [Fact]
        public void BuildFolderName_UsesProfileAndFixedWidthUtcTimestamp()
        {
            string name = SaveBackupPolicy.BuildFolderName(1362368504, new DateTime(2026, 12, 18, 3, 15, 0, DateTimeKind.Utc));

            Assert.Equal("save-1362368504-20261218-031500", name);
            Assert.True(SaveBackupPolicy.IsBackupFolderName(name));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void BuildFolderName_RejectsInvalidProfile(int profileId)
        {
            Assert.Equal(string.Empty, SaveBackupPolicy.BuildFolderName(profileId, DateTime.UtcNow));
        }

        [Theory]
        [InlineData("save-1362368504-20261218-031500", true)]
        [InlineData("save-1-20261218-031500", true)]
        [InlineData("save-12-20261218-031500-1", true)]
        [InlineData("save-12-20261218-031500-12", true)]
        [InlineData("save-12-2026121-031500", false)]
        [InlineData("save-12-20261218-03150", false)]
        [InlineData("save-12-20261218-031500-", false)]
        [InlineData("save-12-20261218-031500-x", false)]
        [InlineData("save--20261218-031500", false)]
        [InlineData("save-abc-20261218-031500", false)]
        [InlineData("backup-12-20261218-031500", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsBackupFolderName_MatchesOnlyTimestampedBackups(string? name, bool expected)
        {
            Assert.Equal(expected, SaveBackupPolicy.IsBackupFolderName(name));
        }

        [Fact]
        public void SelectExpired_KeepsNewestAndIgnoresForeignFolders()
        {
            var existing = new List<string>
            {
                "save-1-20261218-031500",
                "README",
                "save-1-20261218-031502",
                "save-1-20261218-031501",
                "save-1-20261218-031503-1",
            };

            var expired = SaveBackupPolicy.SelectExpired(existing, keep: 2);

            Assert.Equal(new[] { "save-1-20261218-031500", "save-1-20261218-031501" }, expired);
            Assert.DoesNotContain("README", expired);
        }

        [Fact]
        public void SelectExpired_ReturnsNothingWhenCountIsWithinLimit()
        {
            var existing = new[] { "save-1-20261218-031500", "save-1-20261218-031501" };

            Assert.Empty(SaveBackupPolicy.SelectExpired(existing, keep: 5));
            Assert.Empty(SaveBackupPolicy.SelectExpired(existing, keep: 2));
            Assert.Empty(SaveBackupPolicy.SelectExpired(null, keep: 2));
        }

        [Fact]
        public void SelectExpired_KeepBelowOneStillKeepsTheNewest()
        {
            var existing = new[] { "save-1-20261218-031500", "save-1-20261218-031502", "save-1-20261218-031501" };

            var expired = SaveBackupPolicy.SelectExpired(existing, keep: 0);

            Assert.Equal(new[] { "save-1-20261218-031500", "save-1-20261218-031501" }, expired);
        }

        [Fact]
        public void SelectExpired_WorksWithNamesBuiltFromTimestamps()
        {
            var start = new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc);
            var names = new List<string>();
            for (int i = 0; i < 7; i++) names.Add(SaveBackupPolicy.BuildFolderName(7, start.AddSeconds(i)));

            var expired = SaveBackupPolicy.SelectExpired(names, SaveBackupPolicy.DefaultKeep);

            Assert.Equal(2, expired.Count);
            Assert.Equal(SaveBackupPolicy.BuildFolderName(7, start), expired[0]);
            Assert.Equal(SaveBackupPolicy.BuildFolderName(7, start.AddSeconds(1)), expired[1]);
        }
    }
}
