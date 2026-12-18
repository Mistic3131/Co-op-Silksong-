using System;
using System.Collections.Generic;
using System.Globalization;

namespace SilksongCoop.Core.Diagnostics
{
    /// <summary>
    /// Engine-agnostic naming and retention rules for the manual save backup created from
    /// the co-op menu. The mod copies the profile folder of the active save slot into a
    /// timestamped folder next to the diagnostics bundles and keeps only the newest copies.
    /// </summary>
    public static class SaveBackupPolicy
    {
        /// <summary>How many timestamped backup folders are kept by default.</summary>
        public const int DefaultKeep = 5;

        /// <summary>Prefix shared by every backup folder name.</summary>
        public const string FolderPrefix = "save-";

        /// <summary>
        /// Builds the folder name for a backup: <c>save-&lt;profileId&gt;-&lt;yyyyMMdd-HHmmss&gt;</c>.
        /// The fixed-width UTC timestamp sorts chronologically as a plain ordinal string.
        /// Returns an empty string when <paramref name="profileId"/> is not a valid slot.
        /// </summary>
        public static string BuildFolderName(int profileId, DateTime utcNow)
        {
            if (profileId <= 0) return string.Empty;
            return FolderPrefix + profileId.ToString(CultureInfo.InvariantCulture) + "-" +
                   utcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// True when <paramref name="name"/> is a folder name produced by
        /// <see cref="BuildFolderName"/> (optionally with a <c>-&lt;digits&gt;</c> collision
        /// suffix) and therefore may be pruned by <see cref="SelectExpired"/>.
        /// </summary>
        public static bool IsBackupFolderName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string value = name!;
            if (!value.StartsWith(FolderPrefix, StringComparison.Ordinal)) return false;

            // save-<profileId digits>-<8 date digits>-<6 time digits>[-<suffix digits>]
            int pos = FolderPrefix.Length;
            int profileEnd = value.IndexOf('-', pos);
            if (profileEnd <= pos) return false;
            if (!AreDigits(value, pos, profileEnd)) return false;

            pos = profileEnd + 1;
            if (pos + 8 > value.Length || !AreDigits(value, pos, pos + 8)) return false;
            pos += 8;
            if (pos >= value.Length || value[pos] != '-') return false;
            pos++;
            if (pos + 6 > value.Length || !AreDigits(value, pos, pos + 6)) return false;
            pos += 6;

            if (pos == value.Length) return true;
            if (value[pos] != '-') return false;
            pos++;
            return pos < value.Length && AreDigits(value, pos, value.Length);
        }

        private static bool AreDigits(string value, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (value[i] < '0' || value[i] > '9') return false;
            }
            return true;
        }

        /// <summary>
        /// Returns the backup folder names that fall outside the newest <paramref name="keep"/>
        /// copies. Non-backup names are ignored (never deleted). The selection is deterministic:
        /// chronological by folder name (timestamp ascending), so the oldest ones expire.
        /// </summary>
        public static List<string> SelectExpired(IEnumerable<string>? existingFolderNames, int keep)
        {
            var expired = new List<string>();
            if (existingFolderNames == null) return expired;
            if (keep < 1) keep = 1;

            var backups = new List<string>();
            foreach (var name in existingFolderNames)
            {
                if (IsBackupFolderName(name)) backups.Add(name!);
            }

            if (backups.Count <= keep) return expired;
            backups.Sort(StringComparer.Ordinal);
            int removeCount = backups.Count - keep;
            for (int i = 0; i < removeCount; i++)
                expired.Add(backups[i]);
            return expired;
        }
    }
}
