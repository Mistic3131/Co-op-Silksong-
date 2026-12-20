using System;
using System.IO;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// 4.1.31 (coopfix49): generic world activators (unlockables, trapdoors, temp gates,
    /// simple buttons, pressure plates, crank/harpoon/bell/statue levers) and full item
    /// container sync (Relics, MateriumCollected, journal kills, memento/reelbug boards,
    /// item-bound ints) plus the missing collectable unique bools (Craftmetal "Tool Metal").
    /// </summary>
    public class CoopFix49Tests
    {
        [Fact]
        public void World_action_revision_packs_code_in_low_byte_and_argument_above_it()
        {
            uint encoded = WorldEventPacket.EncodeWorldActionRevision(
                WorldEventPacket.TrapdoorOpenRevision, 0x1AB);
            Assert.Equal(WorldEventPacket.TrapdoorOpenRevision, encoded & WorldEventPacket.LeverRevisionMask);
            Assert.Equal(0x1ABu, (encoded >> (int)WorldEventPacket.WorldActionArgShift) & WorldEventPacket.WorldActionArgMask);

            var packet = new WorldEventPacket
            {
                ObjectKey = 1,
                EventType = WorldEventType.LeverActivated,
                OriginScene = "Room",
                StateRevision = encoded,
                OriginPeerId = 1
            };
            Assert.Equal(WorldEventPacket.TrapdoorOpenRevision, packet.LeverRevisionCode);
            Assert.Equal(0x1ABu, packet.WorldActionArg);
            Assert.True(packet.IsLeverStateAction);
            Assert.False(packet.IsTransientLeverPulse);
            Assert.True(PacketValidator.ValidateWorldEvent(packet));
        }

        [Fact]
        public void World_action_codes_cover_every_activator_and_fit_the_low_byte()
        {
            Assert.Equal(12u, WorldEventPacket.UnlockableOpenRevision);
            Assert.True(WorldEventPacket.BossStatueLeverToggleRevision <= WorldEventPacket.MaxWorldActionRevision);
            Assert.True(WorldEventPacket.MaxWorldActionRevision < WorldEventPacket.LeverRevisionMask);
            Assert.True(WorldEventPacket.UnlockableOpenRevision >
                        WorldEventPacket.LeverSetActivatedRevision);
        }

        [Fact]
        public void Unlockable_open_depth_only_undoes_on_exception()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            Assert.Contains("public static void FinalizeUnlockableOpen(Exception __exception)", hooks);
            Assert.Contains("if (__exception != null && _unlockableOpenDepth > 0) _unlockableOpenDepth--;", hooks);
            Assert.Contains("internal static void InstallUnlockableOpenHooks(Harmony harmony)", hooks);
            Assert.Contains("if (type == typeof(Gate) || type == typeof(BellBench)) continue;", hooks);
            Assert.Contains("if (IsOpenedBySyncedActivator(__instance)) return;", hooks);
            Assert.Contains("public static void PostfixActivatingBaseSetActive(ActivatingBase __instance, bool value, bool isInstant)", hooks);
            Assert.Contains("public static void PostfixTrapdoorInternalOpen(Trapdoor __instance, int direction, bool skip)", hooks);
            Assert.Contains("public static void PostfixTempGateSetBroken(TempGate __instance)", hooks);
            Assert.Contains("public static void PostfixJournalRecordKillData", ReadRepoFile("src/SilksongCoop.Mod/Hooks/CollectableContainerHooks.cs"));
        }

        [Fact]
        public void Activator_hooks_are_installed_and_applied_through_the_game_methods()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");

            Assert.Contains("try { InstallUnlockableOpenHooks(harmony); }", hooks);
            Assert.Contains("AccessTools.Method(typeof(TempGate), nameof(TempGate.SetBroken))", hooks);
            Assert.Contains("AccessTools.Method(typeof(PersistentActivator), nameof(PersistentActivator.Activate))", hooks);
            Assert.Contains("AccessTools.Method(typeof(PressurePlateBinarySwitcher), nameof(PressurePlateBinarySwitcher.Toggle))", hooks);
            Assert.Contains("AccessTools.Method(typeof(RosaryCache), \"Hit\", new[] { typeof(HitInstance) })", hooks);

            Assert.Contains("public void OnLocalActivatorStateEvent(Transform? transform, uint revision, uint arg = 0,", world);
            Assert.Contains("StateRevision = WorldEventPacket.EncodeWorldActionRevision(revision, arg),", world);
            Assert.Contains("if (revision >= WorldEventPacket.UnlockableOpenRevision)", world);
            Assert.Contains("private bool ApplyWorldActivatorAction(WorldEventPacket packet, uint revision)", world);
            Assert.Contains("using (RemoteApplyScope.Begin()) activating.SetActive(value, isInstant);", world);
            Assert.Contains("using (RemoteApplyScope.Begin()) tempGate.SetBroken();", world);
            Assert.Contains("using (RemoteApplyScope.Begin()) activator.Activate();", world);
        }

        [Fact]
        public void Craftmetal_unique_bool_and_related_item_flags_are_shared()
        {
            foreach (string name in new[]
                     {
                         "CollectedToolMetal", "CollectedCommonSpine", "CollectedMementoGrey",
                         "CollectedMementoSprintmaster", "collectedGiantGullRemains", "collectedPirateLodestone",
                         "collectedBayKelpPsalmCylinder", "ConstructedMaterium", "DeskPlacedRelicList",
                         "HasLocketLure", "hasLavaLure", "CompletedRedMemory",
                         "PurchasedForgeToolKit", "PurchasedBonebottomToolMetal", "MerchantEnclaveToolMetal",
                         "SavedFlea_Song_11"
                     })
            {
                Assert.True(SharedSaveBoolPolicy.IsAllowed(name, ItemCategory.KeyItem), name);
                Assert.False(SharedSaveBoolPolicy.IsAllowed(name, ItemCategory.Ability), name);
            }
        }

        [Fact]
        public void Item_container_hooks_are_installed_and_use_the_existing_stack_packet()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/CollectableContainerHooks.cs");
            string bindings = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.GameBindings.cs");
            string coordinator = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/InventoryApplicationCoordinator.cs");

            Assert.Contains("CollectableContainerHooks.Install(harmony);", bindings);
            Assert.Contains("public static void PostfixRelicSetData(CollectableRelicsData __instance, string itemName,", hooks);
            Assert.Contains("public static void PostfixMateriumSetData(MateriumItemsData __instance, string itemName,", hooks);
            Assert.Contains("public static void PostfixBoardSetData(BasicCollectionBoardData __instance, string itemName,", hooks);
            Assert.Contains("public static void PostfixJournalRecordKillData(EnemyJournalKillData __instance, string journalRecordName,", hooks);
            Assert.Contains("public static void PostfixPlayerDataSetInt(PlayerData __instance, string intName, int value)", hooks);
            Assert.Contains("SilksongCoopPlugin.Instance.InventoryCoordinator?.BroadcastCollectableStack(key, value);", hooks);
            Assert.Contains("if (key.Length > 64) return;", hooks);
            Assert.Contains("public static readonly string[] SyncedPlayerDataInts", hooks);

            Assert.Contains("if (TryApplyNamespacedItemEntry(pd, e.ItemName, value)) continue;", coordinator);
            Assert.Contains("private static bool TryApplyNamespacedItemEntry(PlayerData pd, string key, int value)", coordinator);
            Assert.Contains("if (key[0] == '@') return true;", coordinator);
            Assert.Contains("AppendItemContainerSnapshot(stacks, pd);", coordinator);
            Assert.Contains("if (key.Length > PacketValidator.MaxCollectableItemNameLength) return;", coordinator);
        }

        [Fact]
        public void Journal_apply_only_grows_the_local_kill_count()
        {
            string coordinator = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/InventoryApplicationCoordinator.cs");
            int block = coordinator.IndexOf("if (key.StartsWith(journalPrefix, StringComparison.Ordinal))", StringComparison.Ordinal);
            Assert.True(block > 0);
            string journalBranch = coordinator.Substring(block, 700);
            Assert.Contains("if (value > data.Kills)", journalBranch);
            Assert.Contains("journal.RecordKillData(name, data);", journalBranch);
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                    Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
                    return File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Repository root with SilksongCoop.sln was not found.");
        }
    }
}
