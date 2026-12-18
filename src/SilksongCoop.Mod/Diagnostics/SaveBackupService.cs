using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using SilksongCoop.Core.Diagnostics;
using UnityEngine;

namespace SilksongCoop.Mod.Diagnostics
{
    /// <summary>
    /// Copies the active save profile folder into a timestamped backup folder and keeps only
    /// the newest copies. Manual operation only: nothing is written unless the player clicks
    /// the backup button in the co-op menu. The game's own save files are only read.
    /// </summary>
    public static class SaveBackupService
    {
        /// <summary>BepInEx/SilksongCoop-save-backups — next to the diagnostics folder.</summary>
        public static string GetBackupRoot()
        {
            string root = string.IsNullOrEmpty(Paths.BepInExRootPath)
                ? Directory.GetCurrentDirectory()
                : Paths.BepInExRootPath;
            return Path.Combine(root, "SilksongCoop-save-backups");
        }

        /// <summary>The game's save folder for one profile slot (LocalLow/.../&lt;profileID&gt;).</summary>
        public static string GetSaveProfileDirectory(int profileId)
        {
            if (profileId <= 0) return string.Empty;
            return Path.Combine(Application.persistentDataPath, profileId.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Copies <see cref="GetSaveProfileDirectory"/> into a new timestamped folder under
        /// <see cref="GetBackupRoot"/> and prunes old backups (newest <paramref name="keep"/>
        /// are kept). Returns false with <paramref name="error"/> when there is nothing to copy
        /// or the copy failed; a partial target folder is removed on failure.
        /// </summary>
        public static bool TryCreateBackup(int profileId, out string backupPath, out string error,
            int keep = SaveBackupPolicy.DefaultKeep)
        {
            backupPath = string.Empty;
            error = string.Empty;
            try
            {
                string source = GetSaveProfileDirectory(profileId);
                if (string.IsNullOrEmpty(source) || !Directory.Exists(source))
                {
                    error = "save folder not found";
                    return false;
                }

                if (Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length == 0)
                {
                    error = "save folder is empty";
                    return false;
                }

                string root = GetBackupRoot();
                Directory.CreateDirectory(root);
                string folderName = SaveBackupPolicy.BuildFolderName(profileId, DateTime.UtcNow);
                if (string.IsNullOrEmpty(folderName))
                {
                    error = "invalid save slot";
                    return false;
                }

                // Two backups within the same second get a numeric suffix; the policy treats
                // suffixed names as backups too, so they are pruned normally.
                string target = Path.Combine(root, folderName);
                int suffix = 1;
                while (Directory.Exists(target))
                {
                    target = Path.Combine(root, folderName + "-" + suffix.ToString(CultureInfo.InvariantCulture));
                    suffix++;
                }

                try
                {
                    CopyDirectory(source, target);
                }
                catch
                {
                    try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); } catch { /* best effort */ }
                    throw;
                }

                PruneOldBackups(root, keep);
                backupPath = target;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }
            foreach (string dir in Directory.GetDirectories(source))
            {
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
            }
        }

        private static void PruneOldBackups(string root, int keep)
        {
            try
            {
                var names = new List<string>();
                foreach (string dir in Directory.GetDirectories(root))
                    names.Add(Path.GetFileName(dir));
                var expired = SaveBackupPolicy.SelectExpired(names, keep);
                for (int i = 0; i < expired.Count; i++)
                {
                    try { Directory.Delete(Path.Combine(root, expired[i]), recursive: true); }
                    catch { /* best effort */ }
                }
            }
            catch
            {
                // Pruning is best effort: a failed delete must not fail the backup itself.
            }
        }
    }
}
