using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Replicates the item containers that are not stored in PlayerData.Collectables:
    /// Relics (IsCollected/IsDeposited/seen), the Materium catalogue, journal kill counts,
    /// memento/reelbug deposit boards and a handful of item-bound PlayerData ints. They ride
    /// the existing CollectableStackSync packet as namespaced entries ("@relic:Name" and
    /// friends) so protocol v15 stays unchanged; the coordinator parses the prefix on receive
    /// and applies the container value directly under RemoteApplyScope.
    /// </summary>
    public static class CollectableContainerHooks
    {
        public const string RelicPrefix = "@relic:";
        public const string MateriumPrefix = "@materium:";
        public const string MementoPrefix = "@memento:";
        public const string ReelbugPrefix = "@reelbug:";
        public const string JournalPrefix = "@journal:";
        public const string PdIntPrefix = "@pdint:";

        /// <summary>Item-bound PlayerData ints (tool kit/pouch upgrades, attunement, quill).</summary>
        public static readonly string[] SyncedPlayerDataInts =
        {
            "ToolKitUpgrades", "ToolPouchUpgrades", "attunement", "QuillState"
        };

        private static readonly HashSet<string> SyncedPlayerDataIntSet =
            new HashSet<string>(SyncedPlayerDataInts, StringComparer.Ordinal);

        internal static void Install(Harmony harmony)
        {
            TryPatchContainerSetData(harmony, typeof(CollectableRelicsData), typeof(CollectableRelicsData.Data),
                nameof(PostfixRelicSetData), "Relics");
            TryPatchContainerSetData(harmony, typeof(MateriumItemsData), typeof(MateriumItemsData.Data),
                nameof(PostfixMateriumSetData), "MateriumCollected");
            TryPatchContainerSetData(harmony, typeof(BasicCollectionBoardData), typeof(BasicCollectionBoardData.Data),
                nameof(PostfixBoardSetData), "deposit boards");

            try
            {
                var record = AccessTools.Method(typeof(EnemyJournalKillData), "RecordKillData",
                    new[] { typeof(string), typeof(EnemyJournalKillData.KillData) });
                var postfix = typeof(CollectableContainerHooks).GetMethod(nameof(PostfixJournalRecordKillData),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (record != null && postfix != null)
                    harmony.Patch(record, postfix: new HarmonyMethod(postfix));
                else
                    SilksongCoopPlugin.LogWarn("[ItemContainers] EnemyJournalKillData.RecordKillData not found");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ItemContainers] Journal hook failed: {ex.Message}");
            }

            try
            {
                var setInt = AccessTools.Method(typeof(PlayerData), nameof(PlayerData.SetInt),
                    new[] { typeof(string), typeof(int) });
                var postfix = typeof(CollectableContainerHooks).GetMethod(nameof(PostfixPlayerDataSetInt),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (setInt != null && postfix != null)
                    harmony.Patch(setInt, postfix: new HarmonyMethod(postfix));
                else
                    SilksongCoopPlugin.LogWarn("[ItemContainers] PlayerData.SetInt not found");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ItemContainers] SetInt hook failed: {ex.Message}");
            }
        }

        private static void TryPatchContainerSetData(Harmony harmony, Type containerType, Type dataType,
            string postfixName, string label)
        {
            try
            {
                var setData = AccessTools.Method(containerType.BaseType!, "SetData", new[] { typeof(string), dataType });
                var postfix = typeof(CollectableContainerHooks).GetMethod(postfixName,
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (setData == null || postfix == null)
                {
                    SilksongCoopPlugin.LogWarn($"[ItemContainers] {label} SetData not found");
                    return;
                }
                harmony.Patch(setData, postfix: new HarmonyMethod(postfix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ItemContainers] {label} hook failed: {ex.Message}");
            }
        }

        public static void PostfixRelicSetData(CollectableRelicsData __instance, string itemName,
            CollectableRelicsData.Data data)
        {
            int mask = (data.IsCollected ? 1 : 0) | (data.IsDeposited ? 2 : 0) |
                       (data.HasSeenInRelicBoard ? 4 : 0);
            Broadcast(RelicPrefix, itemName, mask);
        }

        public static void PostfixMateriumSetData(MateriumItemsData __instance, string itemName,
            MateriumItemsData.Data data)
        {
            int mask = (data.IsCollected ? 1 : 0) | (data.HasSeenInRelicBoard ? 2 : 0);
            Broadcast(MateriumPrefix, itemName, mask);
        }

        public static void PostfixBoardSetData(BasicCollectionBoardData __instance, string itemName,
            BasicCollectionBoardData.Data data)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            string prefix;
            try
            {
                var pd = PlayerData.instance;
                if (pd == null) return;
                if (ReferenceEquals(__instance, pd.MementosDeposited)) prefix = MementoPrefix;
                else if (ReferenceEquals(__instance, pd.ReelbugsDeposited)) prefix = ReelbugPrefix;
                else return;
            }
            catch
            {
                return;
            }
            int mask = (data.IsDeposited ? 1 : 0) | (data.HasSeenInRelicBoard ? 2 : 0);
            Broadcast(prefix, itemName, mask);
        }

        public static void PostfixJournalRecordKillData(EnemyJournalKillData __instance, string journalRecordName,
            EnemyJournalKillData.KillData killData)
        {
            // SetJournalSeen also rewrites the record (same Kills, HasBeenSeen flipped); the
            // receiver only ever raises Kills, so the duplicate value is a harmless no-op.
            Broadcast(JournalPrefix, journalRecordName, killData.Kills);
        }

        public static void PostfixPlayerDataSetInt(PlayerData __instance, string intName, int value)
        {
            if (string.IsNullOrEmpty(intName) || !SyncedPlayerDataIntSet.Contains(intName)) return;
            Broadcast(PdIntPrefix, intName, value);
        }

        private static void Broadcast(string prefix, string name, int value)
        {
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (string.IsNullOrEmpty(name)) return;
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                string key = prefix + name;
                if (key.Length > 64) return;
                SilksongCoopPlugin.Instance.InventoryCoordinator?.BroadcastCollectableStack(key, value);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ItemContainers] Broadcast {prefix}{name} failed: {ex.Message}");
            }
        }
    }
}
