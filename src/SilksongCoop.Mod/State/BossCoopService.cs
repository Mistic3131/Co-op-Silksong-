using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Core;
using SilksongCoop.Core.Coop;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Co-op boss coordination service (BossCoop packet 0x62):
    /// <list type="bullet">
    /// <item>waits for every connected player inside the arena before a catalogued Act 1 boss fight starts
    /// (when <c>CoopRules.BossWaitForAll</c> is on and 2+ players are connected), announcing the wait in chat
    /// without spam and releasing all peers with one host <c>Go</c>;</item>
    /// <item>applies the same boss health percent on every peer (host decides, guests follow <c>Go</c>);</item>
    /// <item>holds a wave-arena walk-in for up to 5 seconds while a player is still in the room, then lets it go;</item>
    /// <item>feeds <see cref="CoopBossFight"/> events (Started/Won/Lost) for the down/rebind flow.</item>
    /// </list>
    /// Installed from <c>BossFsmHooks.Install</c>; ticked from <c>EnemySyncController.UpdateBattleSceneSync</c>
    /// (every frame while connected).
    /// </summary>
    internal static class BossCoopService
    {
        private const string Prefix = "[BossCoop]";
        private const string ArenaKey = "arena";
        private const float PresenceIntervalSeconds = 0.4f;
        private const float PeerPresenceStaleSeconds = 3f;
        private const float PendingGoLifetimeSeconds = 5f;
        private const float WarnIntervalSeconds = 5f;
        private const float RecentGoSeconds = 5f;

        private struct PeerInfo
        {
            public string Name;
            public string SceneName;
            public string BossKey;
            public bool InArena;
            public bool Holding;
            public ulong BattleKey;
            public float LastSeen;
        }

        private sealed class ScaledRecord
        {
            public string Key = string.Empty;
            public int OriginalHp;
            public int ScaledHp;
            public int Percent;
        }

        private static bool _installed;
        private static bool _subscribedRules;
        private static bool _subscribedTeamWipe;
        private static readonly Dictionary<ulong, PeerInfo> Peers = new Dictionary<ulong, PeerInfo>();
        private static readonly Dictionary<int, ScaledRecord> ScaledHp = new Dictionary<int, ScaledRecord>();
        private static FieldInfo? _initHpField;
        private static bool _initHpResolved;

        // Local held start (host or guest).
        private static bool _holding;
        private static bool _holdingIsWaveArena;
        private static string _holdKey = string.Empty;
        private static string _holdScene = string.Empty;
        private static BossEntry? _holdEntry;
        private static BattleScene? _heldBattleScene;
        private static PlayMakerFSM? _heldFsm;
        private static string? _heldFsmEvent;
        private static ulong _heldBattleKey;
        private static float _holdStartedAt;
        private static bool _replayingGo;
        private static readonly ArenaHold WaveHold = new ArenaHold(ArenaSyncRule.JoinWaitSeconds);

        // Host-side wait gate.
        private static bool _hostGateActive;
        private static bool _hostGateIsWave;
        private static string _hostGateKey = string.Empty;
        private static string _hostGateScene = string.Empty;
        private static readonly BossWaitTracker WaitTracker = new BossWaitTracker();
        private static readonly ArenaHold WaveGateHold = new ArenaHold(ArenaSyncRule.JoinWaitSeconds);

        // Fight state (both roles).
        private static string _activeFightKey = string.Empty;
        private static string _activeFightScene = string.Empty;
        private static ulong _activeBattleKey;
        private static ushort _syncedPercent = 100;
        private static bool _hasSyncedPercent;
        private static ushort _syncedPlayers;

        // Presence and packet bookkeeping.
        private static string _sceneName = string.Empty;
        private static float _lastPresenceSentAt;
        private static string _lastPresenceSignature = string.Empty;
        private static uint _packetSequence;
        private static float _nextWarnAt;
        private static BossCoopPacket _pendingGo;
        private static bool _hasPendingGo;
        private static float _pendingGoAt;
        private static string _recentGoScene = string.Empty;
        private static string _recentGoKey = string.Empty;
        private static float _recentGoAt;

        private static float Now => Time.unscaledTime;

        internal static bool IsHolding => _holding;
        internal static string ActiveFightKey => _activeFightKey;

        /// <summary>Registers the packet handler and scaling hook; safe to call repeatedly.</summary>
        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                ExtendedPacketRouting.Register(PacketType.BossCoop, HandlePacket);
                if (!_subscribedRules)
                {
                    _subscribedRules = true;
                    CoopRules.Changed += OnRulesChanged;
                }
                // A team wipe ends the active boss fight as lost (down/revive flow may not call
                // NotifyTeamWipe itself): the host broadcasts State lost and every side clears
                // its fight state.
                if (!_subscribedTeamWipe)
                {
                    _subscribedTeamWipe = true;
                    var death = SilksongCoopPlugin.Instance?.DeathCoordinator;
                    if (death != null) death.OnTeamWipeTriggered += NotifyTeamWipe;
                }
                SilksongCoopPlugin.LogInfo($"{Prefix} service installed (BossCoop 0x62 handler registered)");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"{Prefix} install failed: {ex.Message}");
            }
        }

        /// <summary>Unregisters the packet handler and clears all holds.</summary>
        internal static void Uninstall()
        {
            if (!_installed) return;
            _installed = false;
            try { ExtendedPacketRouting.Unregister(PacketType.BossCoop); }
            catch { }
            if (_subscribedRules)
            {
                _subscribedRules = false;
                try { CoopRules.Changed -= OnRulesChanged; }
                catch { }
            }
            if (_subscribedTeamWipe)
            {
                _subscribedTeamWipe = false;
                try
                {
                    var death = SilksongCoopPlugin.Instance?.DeathCoordinator;
                    if (death != null) death.OnTeamWipeTriggered -= NotifyTeamWipe;
                }
                catch { }
            }
            ResetAll();
        }

        private static void OnRulesChanged()
        {
            // A rule change must reach the boss that is already in the room: lowering the
            // multiplier (or fixing it at 100) rescales the held/active boss back to its
            // original HP instead of waiting for the next fight.
            try
            {
                if (string.IsNullOrEmpty(_activeFightKey)) return;
                var entry = BossCatalog.FindByKey(_activeFightKey);
                if (entry == null) return;
                var session = SilksongCoopPlugin.Instance?.SessionState;
                int total = 1 + CountRemote(session);
                int percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
                ApplyScalingToActiveBoss(entry, percent);
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} OnRulesChanged scaling failed: {ex.Message}");
            }
        }

        private static void ResetAll()
        {
            ClearHold();
            ClearGate();
            WaitTracker.Reset();
            WaveHold.Reset();
            WaveGateHold.Reset();
            Peers.Clear();
            ScaledHp.Clear();
            _activeFightKey = string.Empty;
            _activeFightScene = string.Empty;
            _activeBattleKey = 0;
            _hasSyncedPercent = false;
            _syncedPercent = 100;
            _hasPendingGo = false;
            _recentGoScene = string.Empty;
            _recentGoKey = string.Empty;
            _recentGoAt = 0f;
            _lastPresenceSignature = string.Empty;
            _lastPresenceSentAt = 0f;
            CoopBossFight.Reset();
        }

        private static void WarnThrottled(string message)
        {
            float now = Now;
            if (now < _nextWarnAt) return;
            _nextWarnAt = now + WarnIntervalSeconds;
            SilksongCoopPlugin.LogWarn(message);
        }

        // ---------------------------------------------------------------------
        // Tick
        // ---------------------------------------------------------------------

        /// <summary>Called every frame while a session is connected.</summary>
        internal static void Tick()
        {
            if (!_installed) return;
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (session?.IsConnected != true)
                {
                    // Any leftover fight state (active fight key, synced percent, tracked peers
                    // or scaled HP) must not survive a disconnect into the next session.
                    if (_holding || _hostGateActive || !string.IsNullOrEmpty(_activeFightKey) || _hasSyncedPercent ||
                        Peers.Count > 0 || ScaledHp.Count > 0 || CoopBossFight.IsFightActive)
                        ResetAll();
                    return;
                }

                float now = Now;
                string scene = SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(scene, _sceneName, StringComparison.Ordinal))
                {
                    OnSceneChanged(scene);
                }

                if (_hasPendingGo && now - _pendingGoAt <= PendingGoLifetimeSeconds &&
                    string.Equals(_pendingGo.SceneName ?? string.Empty, scene, StringComparison.Ordinal))
                {
                    var pending = _pendingGo;
                    _hasPendingGo = false;
                    ApplyGo(pending);
                }
                else if (_hasPendingGo && now - _pendingGoAt > PendingGoLifetimeSeconds)
                {
                    _hasPendingGo = false;
                }

                if (session.IsHost == true) TickHost(session, scene, now);
                else TickGuest(session, scene, now);

                TickFightState(scene, now);
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} Tick failed: {ex.Message}");
            }
        }

        private static void OnSceneChanged(string scene)
        {
            _sceneName = scene;
            _lastPresenceSignature = string.Empty;
            ScaledHp.Clear();
            WaveHold.Reset();
            _hasPendingGo = false;
            _recentGoScene = string.Empty;
            _recentGoKey = string.Empty;
            _recentGoAt = 0f;
            if (_holding && !string.Equals(_holdScene, scene, StringComparison.Ordinal))
            {
                ClearHold();
            }
            if (_hostGateActive && !string.Equals(_hostGateScene, scene, StringComparison.Ordinal))
            {
                ClearGate();
                WaitTracker.Reset();
            }
            if (_activeFightKey.Length > 0 && !string.Equals(_activeFightScene, scene, StringComparison.Ordinal))
            {
                _activeFightKey = string.Empty;
                _activeFightScene = string.Empty;
                _hasSyncedPercent = false;
                _syncedPercent = 100;
                // Leaving the fight's room ends the fight for the shared flag too: a stale
                // IsFightActive made later deaths in the next room a boss-fight watch and
                // stopped the same boss from starting a fresh fight after re-entering.
                CoopBossFight.Reset();
            }
        }

        private static void PrunePeers(float now)
        {
            if (Peers.Count == 0) return;
            var stale = new List<ulong>();
            foreach (var pair in Peers)
            {
                if (now - pair.Value.LastSeen > PeerPresenceStaleSeconds * 2f) stale.Add(pair.Key);
            }
            for (int i = 0; i < stale.Count; i++) Peers.Remove(stale[i]);
        }

        private static void TickHost(CoopSessionState session, string scene, float now)
        {
            int total = 1 + CountRemote(session);
            PrunePeers(now);

            if (!_hostGateActive)
            {
                if (_holding)
                {
                    BeginHostGate(_holdScene, _holdKey, _holdingIsWaveArena);
                }
                else
                {
                    // A guest is holding a start; coordinate the gate from our side.
                    foreach (var pair in Peers)
                    {
                        var info = pair.Value;
                        if (now - info.LastSeen > PeerPresenceStaleSeconds) continue;
                        if (!info.Holding || string.IsNullOrEmpty(info.BossKey)) continue;
                        if (!string.Equals(info.SceneName, scene, StringComparison.Ordinal)) continue;
                        BeginHostGate(info.SceneName, info.BossKey, info.BossKey == ArenaKey);
                        break;
                    }
                }
            }

            if (!_hostGateActive) return;

            // A gate opened for a guest hold (or a stale presence packet) must not stay active after
            // nobody holds that start any more; otherwise the host would sit in the wait gate forever.
            if (!_holding && !AnyPeerHolding(_hostGateScene, _hostGateKey, now))
            {
                ClearGate();
                WaitTracker.Reset();
                return;
            }

            if (_hostGateIsWave)
            {
                TickWaveGate(session, scene, now, total);
                return;
            }

            var entry = BossCatalog.FindByKey(_hostGateKey);
            if (entry == null)
            {
                ClearGate();
                WaitTracker.Reset();
                return;
            }

            bool waitApplies = BossWaitRule.ShouldWait(CoopRules.BossWaitForAll, total) &&
                               string.Equals(scene, _hostGateScene, StringComparison.Ordinal);
            var presences = new List<PlayerPresence>(total);
            string hostName = session.LocalPeerId?.DisplayName ?? "Host";
            bool hostInArena = string.Equals(scene, _hostGateScene, StringComparison.Ordinal) &&
                               ArenaPresenceProbe.IsHeroInArena(entry, scene);
            presences.Add(new PlayerPresence(0, hostName, true, hostInArena));

            var remote = session.RemotePeerIds;
            if (remote != null)
            {
                for (int i = 0; i < remote.Count; i++)
                {
                    var peer = remote[i];
                    bool inArena = false;
                    if (Peers.TryGetValue(peer.Value, out var info) && now - info.LastSeen <= PeerPresenceStaleSeconds &&
                        string.Equals(info.SceneName, _hostGateScene, StringComparison.Ordinal) &&
                        string.Equals(info.BossKey, entry.Key, StringComparison.Ordinal) && info.InArena)
                    {
                        inArena = true;
                    }
                    presences.Add(new PlayerPresence((ushort)(peer.Value & 0xFFFF), peer.DisplayName, true, inArena));
                }
            }

            var result = BossWaitRule.Evaluate(presences);
            if (waitApplies && !result.Allowed)
            {
                string? message = WaitTracker.Observe(result);
                if (message != null)
                {
                    CoopChat.AnnounceSystem(message);
                    SilksongCoopPlugin.LogInfo($"{Prefix} {message} (key={entry.Key}, scene='{_hostGateScene}')");
                }
                return;
            }

            int percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
            ulong battleKey = _holding && string.Equals(_holdKey, entry.Key, StringComparison.Ordinal) ? _heldBattleKey : 0;
            SendGo(_hostGateScene, entry.Key, total, percent, battleKey);

            if (_holding && string.Equals(_holdKey, entry.Key, StringComparison.Ordinal))
            {
                ReleaseHold(percent, true);
            }
            else
            {
                _activeFightKey = entry.Key;
                _activeFightScene = _hostGateScene;
                _syncedPercent = (ushort)BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
                _hasSyncedPercent = true;
                _syncedPlayers = (ushort)Math.Min(BossCoopPacket.MaxPlayers, total);
                ApplyScalingToActiveBoss(entry, percent);
                NotifyStartedOnce(entry.Key, _hostGateScene);
            }

            ClearGate();
            WaitTracker.Reset();
        }

        private static void TickWaveGate(CoopSessionState session, string scene, float now, int total)
        {
            bool missing = false;
            if (string.Equals(scene, _hostGateScene, StringComparison.Ordinal))
            {
                if (!ArenaPresenceProbe.IsHeroInAnyBattleSceneTrigger()) missing = true;
            }
            var remote = session.RemotePeerIds;
            if (remote != null)
            {
                for (int i = 0; i < remote.Count; i++)
                {
                    var peer = remote[i];
                    if (!Peers.TryGetValue(peer.Value, out var info)) continue;
                    if (now - info.LastSeen > PeerPresenceStaleSeconds) continue;
                    if (!string.Equals(info.SceneName, _hostGateScene, StringComparison.Ordinal)) continue;
                    if (!info.InArena) { missing = true; break; }
                }
            }

            if (!WaveGateHold.MayGo(!missing, now)) return;

            SendGo(_hostGateScene, ArenaKey, total, 100, _holding ? _heldBattleKey : 0);
            if (_holding && _holdingIsWaveArena) ReleaseHold(100, false);
            ClearGate();
            WaitTracker.Reset();
        }

        private static void TickGuest(CoopSessionState session, string scene, float now)
        {
            int total = 1 + CountRemote(session);

            if (_holding)
            {
                if (_holdingIsWaveArena)
                {
                    bool waveInArena = ArenaPresenceProbe.IsHeroInAnyBattleSceneTrigger();
                    if (WaveHold.MayGo(waveInArena, now))
                    {
                        ReleaseHold(100, false);
                    }
                }
                else if (!BossWaitRule.ShouldWait(CoopRules.BossWaitForAll, total))
                {
                    int percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
                    ReleaseHold(percent, true);
                }
            }

            ComputeLocalPresence(scene, out string key, out bool inArena);
            if (_holding)
            {
                key = string.IsNullOrEmpty(_holdKey) ? ArenaKey : _holdKey;
                if (_holdingIsWaveArena)
                    inArena = ArenaPresenceProbe.IsHeroInAnyBattleSceneTrigger();
                else if (_holdEntry != null)
                    inArena = ArenaPresenceProbe.IsHeroInArena(_holdEntry, scene);
            }

            string signature = scene + "|" + key + "|" + (inArena ? "1" : "0") + "|" + (_holding ? "1" : "0") + "|" +
                               _heldBattleKey + "|" + total;
            if (string.Equals(signature, _lastPresenceSignature, StringComparison.Ordinal) &&
                now - _lastPresenceSentAt < PresenceIntervalSeconds)
                return;

            _lastPresenceSignature = signature;
            _lastPresenceSentAt = now;
            var packet = BossCoopPacket.Presence(scene, key, inArena, _holding, total, _heldBattleKey);
            SendToAllPeers(packet, "[BossCoop]");
        }

        // ---------------------------------------------------------------------
        // Local holds (called from hooks)
        // ---------------------------------------------------------------------

        /// <summary>
        /// Prefix hook for <c>Fsm.ProcessEvent</c>: holds a catalogued boss's start event while the wait-for-all
        /// rule is active; returns true to suppress the event (it will be replayed on Go/timeout).
        /// </summary>
        internal static bool ShouldHoldFsmEvent(Fsm? fsm, FsmEvent? fsmEvent)
        {
            try
            {
                if (_replayingGo || !_installed) return false;
                if (fsm == null || fsmEvent == null || fsmEvent.IsSystemEvent) return false;
                if (!fsm.Active || fsm.Finished) return false;
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsConnected != true) return false;
                if (fsm.Owner == null) return false;

                string scene = _sceneName;
                string eventName = fsmEvent.Name ?? string.Empty;
                if (!BossCatalog.HasFsmStartEvent(scene, eventName)) return false;

                var pm = FindPlayMakerFsm(fsm);
                if (pm == null) return false;

                var entry = BossCatalog.FindByFsmStart(scene, fsm.Owner.name, pm.FsmName, pm.ActiveStateName, eventName);
                if (entry == null) return false;

                int total = 1 + CountRemote(session);
                if (!BossWaitRule.ShouldWait(CoopRules.BossWaitForAll, total))
                {
                    NotifyLocalStartWithoutHold(entry, scene, total);
                    return false;
                }
                if (HasRecentGo(scene, entry.Key)) return false;
                if (_holding) return true;

                BeginHold(entry.Key, scene, null, pm, eventName, false, 0, entry);
                SilksongCoopPlugin.LogInfo(
                    $"{Prefix} holding FSM start '{entry.Key}' event='{eventName}' fsm='{pm.FsmName}' state='{pm.ActiveStateName}' scene='{scene}'");
                return true;
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} ShouldHoldFsmEvent failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Prefix hook for <c>BattleScene.StartBattle</c>: holds catalogued BattleScene boss fights until all
        /// players are in the arena, and non-catalog wave arenas for up to 5 seconds while a player is still in
        /// the room. Returns true to suppress the local start.
        /// </summary>
        internal static bool ShouldHoldBattleStart(BattleScene? scene)
        {
            try
            {
                if (_replayingGo || !_installed) return false;
                if (scene == null) return false;
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsConnected != true) return false;

                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                int total = 1 + CountRemote(session);
                if (total < 2) return false;

                string objectName = scene.gameObject != null ? scene.gameObject.name : "Battle Scene";
                var entry = BossCatalog.FindByBattleScene(activeScene, objectName);
                if (entry != null)
                {
                    if (!BossWaitRule.ShouldWait(CoopRules.BossWaitForAll, total))
                    {
                        NotifyLocalStartWithoutHold(entry, activeScene, total);
                        return false;
                    }
                    if (HasRecentGo(activeScene, entry.Key)) return false;
                    if (_holding) return true;

                    ulong key = 0;
                    try { key = WorldObjectKey.ComputeFresh(scene.transform); } catch { key = 0; }
                    BeginHold(entry.Key, activeScene, scene, null, null, false, key, entry);
                    SilksongCoopPlugin.LogInfo(
                        $"{Prefix} holding BattleScene start '{entry.Key}' object='{objectName}' scene='{activeScene}'");
                    return true;
                }

                // Non-catalog wave arena: wait up to 5 seconds only while a connected peer is in this room
                // but not yet inside an arena trigger.
                if (!AnyPeerStillInRoomNotInArena(activeScene, session, Now)) return false;
                if (_holding) return true;

                ulong battleKey = 0;
                try { battleKey = WorldObjectKey.ComputeFresh(scene.transform); } catch { battleKey = 0; }
                BeginHold(ArenaKey, activeScene, scene, null, null, true, battleKey, null);
                SilksongCoopPlugin.LogInfo(
                    $"{Prefix} holding wave-arena start scene='{activeScene}' up to {ArenaSyncRule.JoinWaitSeconds:0.#}s for a player still in the room");
                return true;
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} ShouldHoldBattleStart failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>Called when the BattleScene start is allowed (not held) and the fight actually begins.</summary>
        internal static void OnBattleSceneStarting(BattleScene? scene)
        {
            try
            {
                if (scene == null) return;
                if (_replayingGo) return; // ReleaseHold handles the notification
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsConnected != true) return;
                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                string objectName = scene.gameObject != null ? scene.gameObject.name : "Battle Scene";
                var entry = BossCatalog.FindByBattleScene(activeScene, objectName);
                if (entry == null) return;

                int total = 1 + CountRemote(session);
                int percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
                _activeFightKey = entry.Key;
                _activeFightScene = activeScene;
                _syncedPercent = (ushort)percent;
                _hasSyncedPercent = true;
                _syncedPlayers = (ushort)Math.Min(BossCoopPacket.MaxPlayers, total);
                ApplyScalingToActiveBoss(entry, percent);
                NotifyStartedOnce(entry.Key, activeScene);
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} OnBattleSceneStarting failed: {ex.Message}");
            }
        }

        private static void NotifyLocalStartWithoutHold(BossEntry entry, string scene, int total)
        {
            int percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
            _activeFightKey = entry.Key;
            _activeFightScene = scene;
            _syncedPercent = (ushort)percent;
            _hasSyncedPercent = true;
            _syncedPlayers = (ushort)Math.Min(BossCoopPacket.MaxPlayers, total);
            ApplyScalingToActiveBoss(entry, percent);
            NotifyStartedOnce(entry.Key, scene);
        }

        /// <summary>
        /// Starts a BattleScene whose fight the host already started (guest-side state sync). Bypasses the
        /// wait-for-all hold and clears a pending local hold for the same arena, so a guest never stays stuck
        /// waiting for a host Go that was already sent before its own walk-in.
        /// </summary>
        internal static void StartBattleFromHostSync(BattleScene? scene)
        {
            if (scene == null) return;
            try
            {
                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                string objectName = scene.gameObject != null ? scene.gameObject.name : "Battle Scene";
                var entry = BossCatalog.FindByBattleScene(activeScene, objectName);
                if (_holding && (ReferenceEquals(_heldBattleScene, scene) ||
                    string.Equals(_holdScene, activeScene, StringComparison.Ordinal)))
                {
                    ClearHold();
                }
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (entry != null && session?.IsConnected == true)
                {
                    OnBattleSceneStarting(scene);
                }
                bool wasReplaying = _replayingGo;
                _replayingGo = true;
                try
                {
                    scene.StartBattle();
                }
                finally
                {
                    _replayingGo = wasReplaying;
                }
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} remote start failed: {ex.Message}");
            }
        }

        private static bool HasRecentGo(string scene, string key)
        {
            if (_recentGoAt <= 0f || Now - _recentGoAt > RecentGoSeconds) return false;
            string active = SceneManager.GetActiveScene().name ?? string.Empty;
            return string.Equals(_recentGoScene, scene, StringComparison.Ordinal) &&
                   string.Equals(_recentGoKey, key, StringComparison.Ordinal) &&
                   string.Equals(scene, active, StringComparison.Ordinal);
        }

        private static bool AnyPeerHolding(string scene, string key, float now)
        {
            foreach (var pair in Peers)
            {
                var info = pair.Value;
                if (now - info.LastSeen > PeerPresenceStaleSeconds) continue;
                if (!info.Holding) continue;
                if (!string.Equals(info.SceneName, scene, StringComparison.Ordinal)) continue;
                if (!string.Equals(info.BossKey, key, StringComparison.Ordinal)) continue;
                return true;
            }
            return false;
        }

        private static void BeginHold(string key, string scene, BattleScene? battleScene, PlayMakerFSM? fsm,
            string? fsmEvent, bool waveArena, ulong battleKey, BossEntry? entry)
        {
            _holding = true;
            _holdingIsWaveArena = waveArena;
            _holdKey = key ?? string.Empty;
            _holdScene = scene ?? string.Empty;
            _heldBattleScene = battleScene;
            _heldFsm = fsm;
            _heldFsmEvent = fsmEvent;
            _heldBattleKey = battleKey;
            _holdEntry = entry;
            _holdStartedAt = Now;
            WaveHold.Reset();
        }

        private static void ClearHold()
        {
            _holding = false;
            _holdingIsWaveArena = false;
            _holdKey = string.Empty;
            _holdScene = string.Empty;
            _holdEntry = null;
            _heldBattleScene = null;
            _heldFsm = null;
            _heldFsmEvent = null;
            _heldBattleKey = 0;
        }

        private static void ReleaseHold(int percent, bool applyScaling)
        {
            var battle = _heldBattleScene;
            var fsm = _heldFsm;
            string? fsmEvent = _heldFsmEvent;
            string key = _holdKey;
            string scene = _holdScene;
            bool waveArena = _holdingIsWaveArena;
            BossEntry? entry = _holdEntry;
            ClearHold();

            if (!waveArena && entry != null)
            {
                _activeFightKey = entry.Key;
                _activeFightScene = scene;
                _syncedPercent = (ushort)Math.Max(BossScaling.MinPercent, Math.Min(BossScaling.MaxPercent, percent));
                _hasSyncedPercent = true;
                if (applyScaling) ApplyScalingToActiveBoss(entry, percent);
                NotifyStartedOnce(entry.Key, scene);
            }

            _replayingGo = true;
            try
            {
                if (battle != null)
                {
                    battle.StartBattle();
                }
                else if (fsm != null && !string.IsNullOrEmpty(fsmEvent))
                {
                    fsm.SendEvent(fsmEvent!);
                }
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} release hold failed: {ex.Message}");
            }
            finally
            {
                _replayingGo = false;
            }
        }

        private static PlayMakerFSM? FindPlayMakerFsm(Fsm fsm)
        {
            try
            {
                var owner = fsm.Owner;
                if (owner == null) return null;
                var components = owner.GetComponents<PlayMakerFSM>();
                if (components == null) return null;
                for (int i = 0; i < components.Length; i++)
                {
                    var pm = components[i];
                    if (pm != null && ReferenceEquals(pm.Fsm, fsm)) return pm;
                }
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------------------
        // Fight lifecycle (CoopBossFight events)
        // ---------------------------------------------------------------------

        private static void NotifyStartedOnce(string key, string scene)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (CoopBossFight.IsFightActive && string.Equals(CoopBossFight.ActiveBossKey, key, StringComparison.Ordinal))
            {
                // Already announced: keep the service's own tracking in step so TickFightState
                // still sees the fight and can detect/send its win.
                _activeFightKey = key;
                _activeFightScene = scene;
                return;
            }
            _activeFightKey = key;
            _activeFightScene = scene;
            CoopBossFight.NotifyStarted(key);
            SilksongCoopPlugin.LogInfo($"{Prefix} fight started key='{key}' scene='{scene}'");
        }

        private static void TickFightState(string scene, float now)
        {
            if (_activeFightKey.Length == 0 || !CoopBossFight.IsFightActive) return;
            var entry = BossCatalog.FindByKey(_activeFightKey);
            if (entry == null)
            {
                _activeFightKey = string.Empty;
                return;
            }

            bool won = false;
            try
            {
                if (PlayerData.HasInstance)
                {
                    var pd = PlayerData.instance;
                    if (pd != null)
                    {
                        if (!string.IsNullOrEmpty(entry.Flag) && SafeGetBool(pd, entry.Flag)) won = true;
                        if (!won)
                        {
                            for (int i = 0; i < entry.ExtraFlags.Length; i++)
                            {
                                if (SafeGetBool(pd, entry.ExtraFlags[i])) { won = true; break; }
                            }
                        }
                    }
                }
            }
            catch { }

            if (!won)
            {
                try
                {
                    int alive = 0;
                    int dead = 0;
                    var enemies = HealthManager.EnumerateActiveEnemies();
                    if (enemies != null)
                    {
                        foreach (var hm in enemies)
                        {
                            if (hm == null) continue;
                            if (!MatchesEntry(entry, hm)) continue;
                            if (hm.GetIsDead()) dead++;
                            else alive++;
                        }
                    }
                    if (dead > 0 && alive == 0 && dead == 1) won = true;
                }
                catch { }
            }

            if (!won) return;

            string key = _activeFightKey;
            string fightScene = _activeFightScene.Length > 0 ? _activeFightScene : scene;
            _activeFightKey = string.Empty;
            _activeFightScene = string.Empty;
            _hasSyncedPercent = false;
            _syncedPercent = 100;

            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session?.IsConnected == true && session.IsHost == true)
            {
                SendState(fightScene, key, BossCoopPacket.StateFlagWon);
            }
            if (CoopBossFight.IsFightActive) CoopBossFight.NotifyWon();
            SilksongCoopPlugin.LogInfo($"{Prefix} fight won key='{key}' scene='{fightScene}'");
        }

        /// <summary>External hook (down/rebind flow): a team wipe ends the active boss fight as lost.</summary>
        public static void NotifyTeamWipe()
        {
            try
            {
                string key = _activeFightKey.Length > 0 ? _activeFightKey : CoopBossFight.ActiveBossKey;
                string scene = _activeFightScene.Length > 0 ? _activeFightScene : (SceneManager.GetActiveScene().name ?? string.Empty);
                _activeFightKey = string.Empty;
                _activeFightScene = string.Empty;
                _hasSyncedPercent = false;
                _syncedPercent = 100;
                ClearHold();
                ClearGate();
                WaitTracker.Reset();

                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsConnected == true && session.IsHost == true && key.Length > 0)
                    SendState(scene, key, BossCoopPacket.StateFlagLost);
                if (CoopBossFight.IsFightActive) CoopBossFight.NotifyLost();
                SilksongCoopPlugin.LogInfo($"{Prefix} fight lost (team wipe) key='{key}' scene='{scene}'");
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} NotifyTeamWipe failed: {ex.Message}");
            }
        }

        /// <summary>
        /// A wave arena (a BattleScene that is not one of the catalogued bosses, so no boss key was
        /// ever tracked) finished in victory on this game: raise the fight-won event so a player
        /// downed in it (a Rebind cocoon or a fight watch) comes back, like after a catalogued boss.
        /// A catalogued fight's win is already announced by <see cref="TickFightState"/> / State won.
        /// </summary>
        public static void NotifyArenaWon(string? sceneName)
        {
            try
            {
                if (CoopBossFight.IsFightActive || _activeFightKey.Length > 0) return;
                string scene = sceneName ?? string.Empty;
                CoopBossFight.NotifyWon();
                SilksongCoopPlugin.LogInfo($"{Prefix} arena won scene='{scene}'");
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} NotifyArenaWon failed: {ex.Message}");
            }
        }

        private static bool SafeGetBool(PlayerData pd, string flag)
        {
            try { return !string.IsNullOrEmpty(flag) && pd.GetBool(flag); }
            catch { return false; }
        }

        // ---------------------------------------------------------------------
        // Boss health scaling
        // ---------------------------------------------------------------------

        /// <summary>Postfix for <c>HealthManager.OnAwake</c>: scale a catalogued boss body when it loads.</summary>
        internal static void OnHealthManagerAwake(HealthManager? hm)
        {
            if (!_installed || hm == null) return;
            try
            {
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsConnected != true) return;
                string scene = SceneManager.GetActiveScene().name ?? string.Empty;
                var entries = BossCatalog.FindAllByScene(scene);
                if (entries.Count == 0) return;

                BossEntry? entry = FindEntryForHealthManager(entries, hm);
                if (entry == null) return;

                int total = 1 + CountRemote(session);
                int percent;
                if (_hasSyncedPercent && string.Equals(_activeFightKey, entry.Key, StringComparison.Ordinal))
                    percent = _syncedPercent;
                else
                    percent = BossScaling.PercentFor(total, CoopRules.BossHpPerExtraPlayerPercent, CoopRules.BossHpFixedPercent);
                if (percent == BossScaling.DefaultPercent) return;

                ApplyScaling(hm, entry, percent);
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} OnHealthManagerAwake failed: {ex.Message}");
            }
        }

        private static void ApplyScalingToActiveBoss(BossEntry entry, int percent)
        {
            try
            {
                if (entry == null) return;
                // 100% is normally a no-op, but a boss already scaled by an earlier rule must be
                // rescaled back to its original HP instead of keeping the old multiplier.
                if (percent == BossScaling.DefaultPercent && !HasScaledRecord(entry)) return;
                var enemies = HealthManager.EnumerateActiveEnemies();
                if (enemies == null) return;
                foreach (var hm in enemies)
                {
                    if (hm == null || hm.GetIsDead()) continue;
                    if (!MatchesEntry(entry, hm)) continue;
                    ApplyScaling(hm, entry, percent);
                }
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} ApplyScalingToActiveBoss failed: {ex.Message}");
            }
        }

        private static bool HasScaledRecord(BossEntry entry)
        {
            foreach (var record in ScaledHp.Values)
            {
                if (string.Equals(record.Key, entry.Key, StringComparison.Ordinal) &&
                    record.Percent != BossScaling.DefaultPercent)
                    return true;
            }
            return false;
        }

        private static bool MatchesEntry(BossEntry entry, HealthManager hm)
        {
            if (hm == null) return false;
            try
            {
                Transform? t = hm.transform;
                for (int depth = 0; depth < 3 && t != null; depth++)
                {
                    if (entry.IsBossObject(t.name)) return true;
                    t = t.parent;
                }
            }
            catch { }
            return false;
        }

        private static BossEntry? FindEntryForHealthManager(IReadOnlyList<BossEntry> entries, HealthManager hm)
        {
            try
            {
                Transform? t = hm.transform;
                for (int depth = 0; depth < 3 && t != null; depth++)
                {
                    string name = t.name;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i].IsBossObject(name)) return entries[i];
                    }
                    t = t.parent;
                }
            }
            catch { }
            return null;
        }

        private static void ApplyScaling(HealthManager hm, BossEntry entry, int percent)
        {
            if (hm == null || hm.GetIsDead()) return;
            if (!_initHpResolved)
            {
                _initHpResolved = true;
                try { _initHpField = AccessTools.Field(typeof(HealthManager), "initHp"); }
                catch { _initHpField = null; }
            }

            int id = hm.GetInstanceID();
            if (ScaledHp.TryGetValue(id, out var record) && string.Equals(record.Key, entry.Key, StringComparison.Ordinal))
            {
                if (record.Percent == percent) return;
                bool untouched = hm.hp == record.ScaledHp;
                int rescaled = BossScaling.ScaleHp(record.OriginalHp, percent);
                record.Percent = percent;
                record.ScaledHp = rescaled;
                if (untouched) hm.hp = rescaled;
                try { _initHpField?.SetValue(hm, rescaled); } catch { }
                SilksongCoopPlugin.LogInfo(
                    $"{Prefix} scaling '{entry.DisplayName}' ({hm.gameObject.name}) -> hp {rescaled} ({percent}%) [rescaled]");
                return;
            }

            int original = hm.hp;
            if (original <= 0) return;
            int scaled = BossScaling.ScaleHp(original, percent);
            if (scaled == original) return;

            hm.hp = scaled;
            try { _initHpField?.SetValue(hm, scaled); } catch { }
            ScaledHp[id] = new ScaledRecord
            {
                Key = entry.Key,
                OriginalHp = original,
                ScaledHp = scaled,
                Percent = percent
            };
            SilksongCoopPlugin.LogInfo(
                $"{Prefix} scaling '{entry.DisplayName}' ({hm.gameObject.name}) hp {original} -> {scaled} ({percent}%)");
        }

        // ---------------------------------------------------------------------
        // Packet handling
        // ---------------------------------------------------------------------

        private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            BossCoopPacket packet;
            try
            {
                packet = BossCoopPacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }

            if (reader.Remaining != 0 || !BossCoopPacket.Validate(packet)) return false;

            try
            {
                OnPacket(peer, packet);
                return true;
            }
            catch (Exception ex)
            {
                WarnThrottled($"{Prefix} packet handling failed: {ex.Message}");
                return true;
            }
        }

        private static void OnPacket(NetworkPeerId peer, BossCoopPacket packet)
        {
            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session?.IsConnected != true) return;
            bool isHost = session.IsHost == true;

            switch (packet.Kind)
            {
                case BossCoopPacket.KindPresence:
                    if (!isHost) return;
                    float now = Now;
                    bool wasHolding = Peers.TryGetValue(peer.Value, out var old) && old.Holding;
                    bool wasInArena = Peers.TryGetValue(peer.Value, out var old2) && old2.InArena;
                    Peers[peer.Value] = new PeerInfo
                    {
                        Name = peer.DisplayName,
                        SceneName = packet.SceneName ?? string.Empty,
                        BossKey = packet.BossKey ?? string.Empty,
                        InArena = (packet.Flags & BossCoopPacket.PresenceFlagInArena) != 0,
                        Holding = (packet.Flags & BossCoopPacket.PresenceFlagHolding) != 0,
                        BattleKey = packet.BattleKey,
                        LastSeen = now
                    };
                    bool holding = (packet.Flags & BossCoopPacket.PresenceFlagHolding) != 0;
                    bool inArena = (packet.Flags & BossCoopPacket.PresenceFlagInArena) != 0;
                    if (wasHolding != holding || wasInArena != inArena)
                    {
                        SilksongCoopPlugin.LogInfo(
                            $"{Prefix} presence peer='{peer.DisplayName}' scene='{packet.SceneName}' inArena={inArena} holding={holding} key='{packet.BossKey}'");
                    }
                    break;

                case BossCoopPacket.KindGo:
                    if (isHost) return;
                    string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                    if (string.Equals(packet.SceneName, activeScene, StringComparison.Ordinal))
                    {
                        ApplyGo(packet);
                    }
                    else
                    {
                        _pendingGo = packet;
                        _hasPendingGo = true;
                        _pendingGoAt = Now;
                    }
                    break;

                case BossCoopPacket.KindState:
                    if (isHost) return;
                    HandleState(packet);
                    break;
            }
        }

        private static void ApplyGo(BossCoopPacket packet)
        {
            string scene = packet.SceneName ?? string.Empty;
            string key = packet.BossKey ?? string.Empty;
            bool isArena = key == ArenaKey;
            var entry = isArena ? null : BossCatalog.FindByKey(key);
            int percent = packet.HpPercent;

            SilksongCoopPlugin.LogInfo(
                $"{Prefix} GO key='{key}' scene='{scene}' players={packet.PlayerCount} hp={percent}% battleKey={packet.BattleKey}");

            _recentGoScene = scene;
            _recentGoKey = key;
            _recentGoAt = Now;

            if (!isArena)
            {
                _syncedPercent = (ushort)percent;
                _hasSyncedPercent = true;
                _syncedPlayers = packet.PlayerCount;
                if (entry != null)
                {
                    _activeFightKey = entry.Key;
                    _activeFightScene = scene;
                    _activeBattleKey = packet.BattleKey != 0 ? packet.BattleKey : _activeBattleKey;
                    ApplyScalingToActiveBoss(entry, percent);
                }
            }
            else if (packet.BattleKey != 0)
            {
                _activeBattleKey = packet.BattleKey;
            }

            if (_holding)
            {
                bool sameFight = string.Equals(_holdScene, scene, StringComparison.Ordinal) &&
                                 (_holdingIsWaveArena ? isArena : string.Equals(_holdKey, key, StringComparison.Ordinal));
                if (sameFight)
                {
                    ReleaseHold(percent, entry != null);
                    return;
                }
            }

            if (entry != null) NotifyStartedOnce(entry.Key, scene);
        }

        private static void HandleState(BossCoopPacket packet)
        {
            string scene = packet.SceneName ?? string.Empty;
            string key = packet.BossKey ?? string.Empty;
            byte flags = packet.Flags;
            if ((flags & BossCoopPacket.StateFlagStarted) != 0)
            {
                if (_holding && string.Equals(_holdKey, key, StringComparison.Ordinal))
                {
                    ReleaseHold(_hasSyncedPercent ? _syncedPercent : 100, false);
                }
                else if (key.Length > 0)
                {
                    NotifyStartedOnce(key, scene);
                }
            }
            if ((flags & BossCoopPacket.StateFlagWon) != 0)
            {
                if (CoopBossFight.IsFightActive && (CoopBossFight.ActiveBossKey == key || string.IsNullOrEmpty(key)))
                {
                    _activeFightKey = string.Empty;
                    _activeFightScene = string.Empty;
                    _hasSyncedPercent = false;
                    _syncedPercent = 100;
                    CoopBossFight.NotifyWon();
                    SilksongCoopPlugin.LogInfo($"{Prefix} state won key='{key}' scene='{scene}'");
                }
            }
            if ((flags & BossCoopPacket.StateFlagLost) != 0)
            {
                _activeFightKey = string.Empty;
                _activeFightScene = string.Empty;
                _hasSyncedPercent = false;
                _syncedPercent = 100;
                ClearHold();
                if (CoopBossFight.IsFightActive) CoopBossFight.NotifyLost();
                SilksongCoopPlugin.LogInfo($"{Prefix} state lost key='{key}' scene='{scene}'");
            }
        }

        private static void SendGo(string scene, string key, int players, int percent, ulong battleKey)
        {
            var packet = BossCoopPacket.Go(scene, key, players, percent, battleKey);
            SendToAllPeers(packet, "[BossCoop]");
        }

        private static void SendState(string scene, string key, byte flag)
        {
            var packet = BossCoopPacket.State(scene, key, flag, _activeBattleKey);
            SendToAllPeers(packet, "[BossCoop]");
        }

        private static void SendToAllPeers(BossCoopPacket packet, string logContext)
        {
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            var transport = plugin?.ActiveTransport;
            if (session?.IsConnected != true || transport == null) return;

            packet.Header = new PacketHeader(PacketType.BossCoop, NetworkChannels.World, ++_packetSequence, NetworkClock.NowMs);
            var diagnostics = plugin?.MenuUI?.Diagnostics;
            if (session.IsHost == true)
            {
                PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                    BossCoopPacket.MaxEncodedBytes, diagnostics, logContext);
                return;
            }

            var remote = session.RemotePeerIds;
            if (remote == null) return;
            for (int i = 0; i < remote.Count; i++)
            {
                PacketSender.SendTo(transport, remote[i], packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                    BossCoopPacket.MaxEncodedBytes, diagnostics, logContext);
            }
        }

        // ---------------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------------

        private static int CountRemote(CoopSessionState? session)
        {
            var remote = session?.RemotePeerIds;
            return remote != null ? remote.Count : 0;
        }

        private static bool AnyPeerStillInRoomNotInArena(string scene, CoopSessionState session, float now)
        {
            var remote = session.RemotePeerIds;
            if (remote == null) return false;
            for (int i = 0; i < remote.Count; i++)
            {
                var peer = remote[i];
                if (!Peers.TryGetValue(peer.Value, out var info)) continue;
                if (now - info.LastSeen > PeerPresenceStaleSeconds) continue;
                if (!string.Equals(info.SceneName, scene, StringComparison.Ordinal)) continue;
                if (!info.InArena) return true;
            }
            return false;
        }

        private static void ComputeLocalPresence(string scene, out string key, out bool inArena)
        {
            key = string.Empty;
            inArena = false;
            var entries = BossCatalog.FindAllByScene(scene);
            if (entries.Count > 0)
            {
                BossEntry? chosen = null;
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (e.Area.Kind == BossAreaKind.Room) continue;
                    if (ArenaPresenceProbe.HeroOverlapsArenaTrigger(e))
                    {
                        chosen = e;
                        break;
                    }
                }
                if (chosen == null)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i].Area.Kind == BossAreaKind.Room) { chosen = entries[i]; break; }
                    }
                }
                if (chosen == null)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i].Area.Kind == BossAreaKind.NearBoss) { chosen = entries[i]; break; }
                    }
                }
                if (chosen == null) chosen = entries[0];
                key = chosen.Key;
                inArena = ArenaPresenceProbe.IsHeroInArena(chosen, scene);
                return;
            }
            inArena = ArenaPresenceProbe.IsHeroInAnyBattleSceneTrigger();
        }

        private static void BeginHostGate(string scene, string key, bool waveArena)
        {
            _hostGateActive = true;
            _hostGateScene = scene ?? string.Empty;
            _hostGateKey = key ?? string.Empty;
            _hostGateIsWave = waveArena;
            WaitTracker.Begin(_hostGateKey);
            WaveGateHold.Reset();
        }

        private static void ClearGate()
        {
            _hostGateActive = false;
            _hostGateIsWave = false;
            _hostGateKey = string.Empty;
            _hostGateScene = string.Empty;
            WaveGateHold.Reset();
        }
    }
}
