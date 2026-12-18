using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Hooks;
using SilksongCoop.Mod.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Shared Act 1 cutscenes and personal rides (additive packet 0x67). One player's
    /// cutscene (a greeting, the fall into Greymoor, a crest, a skill shrine, a memory
    /// scene) starts for everyone in the same room: the leading game's FSM state entries go
    /// to the room (<see cref="CutsceneFollower"/> / <see cref="CutsceneRun"/>), the others
    /// move their own FSM to the same states on their own heroes, and a skip by one player
    /// skips the room's cutscene for all (<see cref="SharedSkip"/>). Rides — the Bellway
    /// beast and the flea caravan — are never followed: they stay each rider's own.
    /// </summary>
    public static class CutsceneSync
    {
        private static bool _installed;
        private static bool _connected;
        private static string? _scene;
        private static uint _sequence;
        private static bool _applyingRemoteSkip;
        private static readonly SharedSkip PendingSkip = new SharedSkip();

        private static readonly FieldInfo? SkippingField =
            typeof(InputHandler).GetField("skippingCutscene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>Registers the packet handler and the skip hook. Idempotent.</summary>
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                ExtendedPacketRouting.Register(PacketType.CutsceneRide, HandlePacket);
                CutsceneRideHooks.Install();
                CutsceneFollower.Start();
                SilksongCoopPlugin.LogInfo("[Cutscene] Shared Act 1 cutscenes installed (rides stay personal)");
            }
            catch (Exception ex)
            {
                _installed = false;
                SilksongCoopPlugin.LogWarn($"[Cutscene] Install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the packet handler and hooks, and stops watching cutscenes.</summary>
        public static void Uninstall()
        {
            try { ExtendedPacketRouting.Unregister(PacketType.CutsceneRide); } catch { /* ignore */ }
            try { CutsceneRideHooks.Uninstall(); } catch { /* ignore */ }
            CutsceneFollower.Stop();
            PendingSkip.Reset();
            _installed = false;
            _connected = false;
            _scene = null;
            _sequence = 0;
            _applyingRemoteSkip = false;
        }

        /// <summary>Once per frame while connected: watches the room and applies any pending shared skip.</summary>
        public static void Tick()
        {
            if (!_installed) return;
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                bool connected = plugin != null &&
                                 plugin.SessionState?.IsConnected == true &&
                                 plugin.ActiveTransport != null;
                if (!connected)
                {
                    if (_connected)
                    {
                        _connected = false;
                        _scene = null;
                        CutsceneFollower.Stop();
                        CutsceneFollower.Start();
                        PendingSkip.Reset();
                    }
                    return;
                }

                if (!_connected)
                {
                    _connected = true;
                    CutsceneFollower.Start();
                }

                var gm = GameManager.SilentInstance;
                if (gm == null) return;

                // A ride's travel cinematic is personal: nothing of the room's cutscenes is
                // watched or sent there, and the ride never drags the partner along.
                if (gm.IsFastTravelScene())
                {
                    if (_scene != null)
                    {
                        _scene = null;
                        CutsceneFollower.Stop();
                        CutsceneFollower.Start();
                    }
                    return;
                }

                string active = SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(active, _scene, StringComparison.Ordinal))
                {
                    // the previous room's FSM objects are unloading: drop every attached reference
                    CutsceneFollower.ResetWatchers();
                    _scene = active;
                }

                CutsceneFollower.Tick();
                TickSharedSkip(gm, active);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Tick error: {ex.Message}");
            }
        }

        /// <summary>Called by the skip hook before the game's own skip of a cinematic.</summary>
        internal static void OnLocalSkip()
        {
            if (!_installed || _applyingRemoteSkip) return;
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null || plugin.SessionState?.IsConnected != true || plugin.ActiveTransport == null) return;
                var gm = GameManager.SilentInstance;
                if (gm == null || gm.GameState != GameState.CUTSCENE) return;
                string scene = SceneManager.GetActiveScene().name ?? string.Empty;
                if (gm.IsFastTravelScene() || RideRule.IsTravelScene(scene) || RideRule.IsTravelScene(_scene)) return;
                if (string.IsNullOrEmpty(scene)) return;
                int count = PendingSkip.OwnSkip(scene);
                if (count <= 0 || count > ushort.MaxValue) return;
                Send(new CutsceneRidePacket
                {
                    Kind = (byte)CutsceneRideKind.Skip,
                    Scene = scene,
                    Name = string.Empty,
                    State = string.Empty,
                    Seq = (ushort)count
                }, "[Cutscene]");
                SilksongCoopPlugin.LogInfo($"[Cutscene] Shared skip {count} in {scene}");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Local skip hook error: {ex.Message}");
            }
        }

        private static void TickSharedSkip(GameManager gm, string scene)
        {
            var input = InputHandler.Instance;
            if (input == null) return;
            bool skipping = false;
            if (SkippingField != null)
            {
                try { skipping = SkippingField.GetValue(input) is bool b && b; } catch { /* ignore */ }
            }

            bool skippable = !skipping &&
                             (input.SkipMode == SkipPromptMode.SKIP_PROMPT || input.SkipMode == SkipPromptMode.SKIP_INSTANT);
            if (!PendingSkip.TakeDue(scene, gm.GameState == GameState.CUTSCENE, skippable, Time.unscaledTimeAsDouble))
                return;

            _applyingRemoteSkip = true;
            try
            {
                try { SkippingField?.SetValue(input, true); } catch { /* ignore */ }
                gm.SkipCutscene();
                SilksongCoopPlugin.LogInfo($"[Cutscene] Applied a partner's cutscene skip in {scene}");
            }
            finally
            {
                _applyingRemoteSkip = false;
            }
        }

        /// <summary>
        /// Sends that this room's cutscene entered a state (seq &gt; 0) or took a press step
        /// (seq == 0, state "from\nto"). Called by <see cref="CutsceneFollower"/>.
        /// </summary>
        internal static void TellRoom(string? scene, CutsceneEntry entry, string state, ushort seq)
        {
            if (string.IsNullOrEmpty(scene)) return;
            if (RideRule.IsRide(entry)) return;
            if (RideRule.IsTravelScene(scene)) return;
            Send(new CutsceneRidePacket
            {
                Kind = (byte)CutsceneRideKind.State,
                Scene = scene!,
                Name = entry.Name,
                State = state,
                Seq = seq
            }, "[Cutscene]");
        }

        private static void Send(CutsceneRidePacket packet, string context)
        {
            var plugin = SilksongCoopPlugin.Instance;
            var transport = plugin?.ActiveTransport;
            if (plugin == null || transport == null || plugin.SessionState?.IsConnected != true) return;
            packet.Header = new PacketHeader(PacketType.CutsceneRide, NetworkChannels.World, ++_sequence, NetworkClock.NowMs);
            if (!CutsceneRidePacket.Validate(packet)) return;
            PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered,
                NetworkChannels.World, CutsceneRidePacket.MaxEncodedBytes, plugin.MenuUI?.Diagnostics, context);
        }

        /// <summary>True when the packet came from this guest's host (the host's run leads).</summary>
        private static bool FromHost(NetworkPeerId peer)
        {
            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session == null || session.IsHost) return false;
            var host = session.RemotePeerId;
            return host.HasValue && host.Value == peer;
        }

        private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            CutsceneRidePacket packet;
            try
            {
                packet = CutsceneRidePacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }

            if (reader.Remaining != 0) return false;
            if (packet.Header.PacketId != PacketType.CutsceneRide || !packet.Header.IsValidMagic) return false;
            if (!CutsceneRidePacket.Validate(packet)) return false;

            try
            {
                string active = SceneManager.GetActiveScene().name ?? string.Empty;
                if (packet.Kind == (byte)CutsceneRideKind.Skip)
                {
                    // Received holds the skip for up to HoldSeconds; TakeDue applies it only
                    // in that same room, inside a cutscene and once it is skippable.
                    PendingSkip.Received(packet.Scene, packet.Seq, Time.unscaledTimeAsDouble);
                    return true;
                }

                // the room's cutscene state packet: same room, followed cutscene, not a ride
                if (!string.Equals(packet.Scene, active, StringComparison.Ordinal)) return true;
                if (RideRule.IsTravelScene(active)) return true;
                var entry = CutsceneCatalog.Find(packet.Name);
                if (entry == null || !entry.Follow || !entry.PlaysIn(active) || RideRule.IsRide(entry)) return true;

                if (packet.Seq == 0)
                {
                    // another player's press (a bind, a parry, the Needolin): take the same step
                    if (CutscenePress.Decode(packet.State) is { } step)
                    {
                        var pressedFsm = CutsceneFollower.BoundFsm(entry.Name) ?? CutsceneFollower.Find(entry);
                        CutsceneFollower.Press(entry, pressedFsm, step);
                    }
                    return true;
                }

                CutsceneFollower.Follow(entry, packet.Seq, packet.State, FromHost(peer));
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Packet handling failed: {ex.Message}");
                return true;
            }
        }
    }
}
