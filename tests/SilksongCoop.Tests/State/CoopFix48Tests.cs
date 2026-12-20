using System;
using System.IO;
using System.Linq;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// 4.1.30 (coopfix48): partner HP panel restyle + respawn HP sync, shared-wallet cocoon
    /// duplication guards, mask shard single pickup + live key-item sync, and replayable
    /// lever pulses (levers that never set activated, e.g. every Lever in Greymoor).
    /// </summary>
    public class CoopFix48Tests
    {
        #region Partner HP HUD + vitals sync

        [Fact]
        public void Partner_hud_uses_the_shared_rounded_skin_surface()
        {
            string hud = ReadRepoFile("src/SilksongCoop.Mod/UI/CoopMenuUI.Hud.cs");
            Assert.Contains("SilksongSkin.DrawShadow(panel, 11f, 3f, alive ? 0.9f : 0.5f);", hud);
            Assert.Contains("SilksongSkin.DrawPanel(panel, alive ? 1f : 0.70f);", hud);
            Assert.Contains("SilksongSkin.DrawPill(new Rect(x + 8f, y + 10f, 4f, Mathf.Max(4f, hudH - 20f)),", hud);
            Assert.Contains("SilksongSkin.DrawPill(new Rect(x, y, w, h), track);", hud);
            Assert.Contains("const float hudH = 92f;", hud);
            int block = hud.IndexOf("private void DrawPeerVitalsBlock", StringComparison.Ordinal);
            Assert.True(block > 0);
            Assert.DoesNotContain("SilksongSkin.WhitePixel", hud.Substring(block, 2400));
        }

        [Fact]
        public void Max_health_upgrade_adopts_the_restored_health_before_broadcasting()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, 0, 0);
            VitalsSyncPacket? sent = null;
            service.OnOutgoingVitalsBroadcast += p => sent = p;

            service.OnLocalMaxHealthUpgrade(6, 6);

            Assert.Equal(6, service.SharedMaxHealth);
            Assert.Equal(6, service.LocalHealth);
            Assert.NotNull(sent);
            Assert.Equal(6, sent!.Value.CurrentHealth);
            Assert.Equal(6, sent.Value.MaxHealth);
        }

        [Fact]
        public void Partner_death_packet_zeroes_the_displayed_remote_vitals()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, 0, 0);
            var peer = new NetworkPeerId(2);
            service.HandleVitalsPacket(peer, new VitalsSyncPacket
            {
                Header = new PacketHeader(PacketType.VitalsSync, 2, 0, 10),
                CurrentHealth = 4,
                CurrentSilk = 3,
                MaxHealth = 5,
                MaxSilkSpools = 9
            });
            Assert.Equal(4, service.RemotePeers.Single().Health);

            service.MarkRemotePeerDead(peer);

            var dead = service.RemotePeers.Single();
            Assert.Equal(0, dead.Health);
            Assert.Equal(0, dead.Silk);
            Assert.Equal(5, dead.MaxHealth);
        }

        [Fact]
        public void Respawn_and_silk_hooks_and_death_vitals_are_registered()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/HeroVitalsHooks.cs");
            Assert.Contains("PostfixMaxHealth", hooks);
            Assert.Contains("PostfixAddSilk", hooks);
            Assert.Contains("if (!__runOriginal || RemoteApplyScope.IsActive) return;", hooks);
            Assert.Contains("OnLocalMaxHealthUpgrade(save.maxHealthBase, save.health);", hooks);
            string contract = ReadRepoFile("src/SilksongCoop.Mod/Hooks/GameBindingContract.cs");
            Assert.Contains("\"PlayerData\", \"MaxHealth\", \"void()\"", contract);
            Assert.Contains("\"HeroController\", \"AddSilk\", \"void(int,bool,SilkSpool+SilkAddSource,bool)\"", contract);
            string revive = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs");
            Assert.Contains("if (pd != null && pd.health > 0)", revive);
            Assert.Contains("SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalDamageTaken(0, 0);", revive);
            string rebind = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("BroadcastRestoredHealth();", rebind);
            Assert.Contains("BroadcastDownVitals();", rebind);
            string router = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/IncomingPacketRouter.cs");
            Assert.Contains("_vitalsSync.MarkRemotePeerDead(peer);", router);
        }

        #endregion

        #region Shared wallet / cocoon duplication

        [Fact]
        public void Cocoon_death_clamps_to_the_shared_wallet_and_ignores_pending_cocoon_money()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.Contains("int pendingCocoon = ReadPendingCocoonMoneyPool();", c);
            Assert.Contains("int moved = Math.Min(poolFromWallet, sharedAvailable);", c);
            Assert.Contains("WalletCocoonRule.WalletDeltaOnDeath(moved)", c);
            Assert.Contains("pendingCocoonMoneyPool", c);
            Assert.Contains("if (packet.Owner == localOwner) return;", c);
            Assert.Contains("if (entry.Owner == localOwner) return false;", c);
            Assert.Contains("if (entry.Owner == peer.Value) continue;", c);
        }

        [Fact]
        public void Unconfirmed_currency_journal_survives_a_non_resumed_reseed_with_its_sequence()
        {
            string handshake = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/PeerHandshakeCoordinator.cs");
            Assert.Contains("currencyManager?.HasPendingCurrencyPackets == true", handshake);
            Assert.Contains("currencyManager.ResetCurrencyJournal(keepPending: true);", handshake);
            Assert.Contains("_vitalsSync.CarryLocalCurrencySequence(carriedCurrencySequence);", handshake);
            string manager = ReadRepoFile("src/SilksongCoop.Mod/Services/VitalsSyncManager.cs");
            Assert.Contains("internal void ResetCurrencyJournal(bool keepPending = false)", manager);
            Assert.Contains("internal bool HasPendingCurrencyPackets", manager);
        }

        [Fact]
        public void Currency_sequence_can_be_carried_across_reinitialization()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, 100, 0);
            service.OnLocalCurrencyChanged(CurrencyType.Rosaries, 10, 110, Guid.NewGuid());
            uint sequence = service.LocalCurrencySequence;
            Assert.True(sequence >= 1);

            service.InitializeState(5, 5, 9, 1, 0, 110, 0);
            Assert.Equal(0u, service.LocalCurrencySequence);
            service.CarryLocalCurrencySequence(sequence);
            Assert.Equal(sequence, service.LocalCurrencySequence);
        }

        #endregion

        #region Mask shard / items

        [Fact]
        public void Remote_persistent_bool_applies_to_an_item_that_never_loaded_a_value()
        {
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");
            int start = world.IndexOf("if (packet.ValueType == PersistentValueType.Bool)", StringComparison.Ordinal);
            Assert.True(start > 0);
            string branch = world.Substring(start, 900);
            Assert.Contains("if (_boolItems == null || !_boolItems.TryGetValue(packet.ItemKey, out var item) || item == null)", branch);
            Assert.DoesNotContain("!item.HasLoadedValue", branch);
        }

        [Fact]
        public void Duplicate_fragment_pickup_is_blocked_and_arrived_piece_objects_are_consumed()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/FragmentHooks.cs");
            Assert.Contains("PrefixAddHeroInputBlocker(AddHeroInputBlocker __instance)", hooks);
            Assert.Contains("!coordinator.IsFragmentKeyCollected(key)", hooks);
            Assert.Contains("ConsumeFragmentPickupInScene(ulong key)", hooks);
            string frag = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/InventoryApplicationCoordinator.Fragments.cs");
            Assert.Contains("if (key != 0) FragmentPickupConsumer?.Invoke(key);", frag);
            Assert.Contains("internal bool IsFragmentKeyCollected(ulong key)", frag);
            string contract = ReadRepoFile("src/SilksongCoop.Mod/Hooks/GameBindingContract.cs");
            Assert.Contains("\"HutongGames.PlayMaker.Actions.AddHeroInputBlocker\", \"OnEnter\", \"void()\"", contract);
        }

        [Fact]
        public void Key_item_and_piece_flags_are_shared_live_and_as_key_items_only()
        {
            Assert.True(SharedSaveBoolPolicy.IsAllowed("PurchasedBonebottomHeartPiece", ItemCategory.KeyItem));
            Assert.False(SharedSaveBoolPolicy.IsAllowed("PurchasedBonebottomHeartPiece", ItemCategory.Ability));
            Assert.True(SharedSaveBoolPolicy.IsAllowed("HasMelodyArchitect", ItemCategory.KeyItem));
            Assert.True(SharedSaveBoolPolicy.IsAllowed("simpleKey", ItemCategory.KeyItem));
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/InventoryHooks.cs");
            Assert.Contains("else if (SharedSaveBoolPolicy.IsAllowed(boolName!, ItemCategory.KeyItem))", hooks);
            string coord = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/InventoryApplicationCoordinator.cs");
            Assert.Contains("var keyItemNames = SharedSaveBoolPolicy.KeyItemBools;", coord);
        }

        #endregion

        #region Levers

        [Fact]
        public void Lever_pulse_token_roundtrips_and_stays_a_one_shot_pulse()
        {
            uint revision = WorldEventPacket.EncodeLeverPulseRevision(1234);
            var packet = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, 4, 12, 123),
                ObjectKey = 0xABCDEF0123456789UL,
                OriginScene = "greymoor_15",
                EventType = WorldEventType.LeverActivated,
                StateRevision = revision,
                OriginPeerId = 76561198000000003UL
            };

            Assert.True(packet.IsTransientLeverPulse);
            Assert.False(packet.IsLeverStateAction);
            Assert.Equal(WorldEventPacket.TransientLeverRevision, packet.LeverRevisionCode);
            Assert.Equal(1234u, packet.LeverPulseToken);
            Assert.NotEqual(WorldEventPacket.TransientLeverRevision, revision);
            Assert.True(PacketValidator.ValidateWorldEvent(packet));

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldEventPacket.Deserialize(ref reader);
            Assert.Equal(revision, roundtrip.StateRevision);
            Assert.True(roundtrip.IsTransientLeverPulse);
            Assert.Equal(1234u, roundtrip.LeverPulseToken);
        }

        [Fact]
        public void Scripted_set_activated_is_a_lever_state_action()
        {
            var packet = new WorldEventPacket
            {
                EventType = WorldEventType.LeverActivated,
                StateRevision = WorldEventPacket.LeverSetActivatedRevision,
                OriginScene = "greymoor_07"
            };
            Assert.Equal(11u, WorldEventPacket.LeverSetActivatedRevision);
            Assert.True(packet.IsLeverStateAction);
            Assert.False(packet.IsTransientLeverPulse);
            Assert.True(packet.IsNonHistoryLeverEvent);
        }

        [Fact]
        public void Lever_pulses_and_state_actions_are_recorded_replayed_and_deduplicated()
        {
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");
            Assert.Contains("if (transientPulse) RememberLeverPulse(packet);", world);
            Assert.Contains("RememberLeverStateAction(packet);", world);
            Assert.Contains("if (!SendCosmeticPacket(packet)) _cosmeticReplay.Enqueue(packet);", world);
            Assert.Contains("if (transient && IsLeverPulseTokenApplied(packet)) return;", world);
            Assert.Contains("if (transient)\n                    {", world.Replace("\r\n", "\n"));
            Assert.Contains("RememberAppliedLeverPulse(packet);", world);
            Assert.Contains("foreach (var pair in _leverPulses)", world);
            Assert.Contains("foreach (var stored in _leverPulses.Values)", world);
            Assert.Contains("StateRevision = stored.StateRevision,", world);
            Assert.Contains("MaxPendingLeverPulseAttempts", world);
            Assert.Contains("ClearReplayableLeverRecords();",
                ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.cs"));
            Assert.Contains("scripted.SetActivated();", world);
            Assert.Contains("gates[i].Open();", world);
            Assert.Contains("fsmGates[i].SendEvent(\"OPEN\");", world);
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            Assert.Contains("PostfixLeverSetActivated(Lever __instance, bool fromStart)", hooks);
            Assert.Contains("InstallExtraHook(AccessTools.Method(typeof(Lever), \"SetActivated\", new[] { typeof(bool) }),", hooks);
        }

        #endregion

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
            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
