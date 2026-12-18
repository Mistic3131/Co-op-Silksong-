using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Replicates enemy/boss HP, permanent breakables/gates and physical pickups between the
    /// two clients. Enemy hits are applied locally by the game and then broadcast; the peer
    /// applies the same HP to its own <c>HealthManager</c>, so bosses no longer have
    /// per-player HP pools. The host also sends a 1 Hz snapshot to correct drift.
    /// </summary>
    public partial class EnemySyncController : MonoBehaviour
    {
        private sealed class KeyHolder
        {
            public ulong Key;
            // Full hierarchy fingerprint: a pooled/reparented/renamed object, or an object
            // under a renamed ancestor, must not keep returning its old key.
            public Transform[] Chain = Array.Empty<Transform>();
            public int[] SiblingIndices = Array.Empty<int>();
            public int SceneHandle = -1;
        }

        private const byte WorldChannel = NetworkChannels.World;

        private struct PendingDeadEnemy
        {
            public EnemySnapshotEntry Entry;
            public uint Timestamp;
            // A client's death claim for an enemy the host had not loaded. It carries no
            // host-simulated HP to check, so at minimum it must prove actual damage.
            public short Damage;
            public bool FromRemoteClaim;
            // Number of times applying the death was attempted on a not-yet-ready object.
            public int DeathAttempts;
        }

        /// <summary>
        /// A queued world-state packet for the catch-up replay. Replaying in one frame used
        /// to overflow the transport's reliable backlog (512) and silently lose every later
        /// packet; the queue is drained gradually instead.
        /// </summary>
        private struct ReplayItem
        {
            public bool IsPersistent;
            public WorldEventPacket World;
            public PersistentStatePacket Persistent;
        }

        private const int MaxDeadRegistry = DeadEnemyRegistry.DefaultCapacity;
        private const int MaxPendingDeadEnemies = 256;
        private const int ReplayBatchSize = 16;
        private const int ReplayBacklogThreshold = NetworkLimits.ReplayBacklogThreshold;

        private SilksongCoopPlugin? _plugin;
        private readonly EnemySyncService _service = new EnemySyncService();
        /// <summary>
        /// Local multi-peer enemy authority mapping (enemyKey -> authoritative peer).
        /// Cleared alongside _service.Reset() in ResetSession to prevent stale authority leaking.
        /// </summary>
        private readonly Dictionary<ulong, NetworkPeerId> _authorityMap = new Dictionary<ulong, NetworkPeerId>();
        private ConditionalWeakTable<HealthManager, KeyHolder> _keyCache = new ConditionalWeakTable<HealthManager, KeyHolder>();
        private struct SnapshotState
        {
            public int Hp;
            public bool Dead;
            public float X;
            public float Y;
            public uint StateHash;
        }

        private readonly Dictionary<ulong, SnapshotState> _lastSnapshot = new Dictionary<ulong, SnapshotState>();
        // Exact-key lookup index rebuilt on scene changes and at the start of each host
        // snapshot. Proximity fallback still enumerates active enemies because a freshly
        // spawned enemy may not be indexed yet.
        private readonly Dictionary<ulong, HealthManager> _enemyIndex = new Dictionary<ulong, HealthManager>();
        private bool _enemyIndexDirty = true;
        private bool _enemyIndexFailureLogged;
        private float _nextEnemyIndexRebuildAt;
        // World events are rare compared with enemy traffic, so these indexes are built
        // lazily on the first breakable/gate event of a scene. Scene name + handle guard
        // against a reload reusing names.
        private readonly Dictionary<ulong, Breakable> _breakableIndex = new Dictionary<ulong, Breakable>();
        private readonly Dictionary<ulong, Gate> _gateIndex = new Dictionary<ulong, Gate>();
        private string _worldIndexScene = string.Empty;
        private int _worldIndexSceneHandle = -1;
        private bool _worldIndexDirty = true;
        // Remote pickup claims usually arrive in a burst when several drops are collected
        // together. Reuse one scene enumeration for a short window instead of rescanning
        // every CurrencyObjectBase for each claim.
        private CurrencyObjectBase[]? _pickupCache;
        private string _pickupCacheScene = string.Empty;
        private int _pickupCacheSceneHandle = -1;
        private float _pickupCacheExpiresAt;
        private bool _pickupCacheDirty = true;
        private const float PickupCacheTtl = 0.5f;
        // Full key recomputation every 30s catches ancestor renames without paying the
        // string-getter cost on every hit.
        private float _nextKeyCacheRefreshAt;
        private readonly List<EnemySnapshotEntry> _snapshotBatch = new List<EnemySnapshotEntry>(EnemySnapshotPacket.MaxEntries);
        private readonly EnemySnapshotEntry[] _snapshotEntryBuffer = new EnemySnapshotEntry[EnemySnapshotPacket.MaxEntries];
        private readonly DeadEnemyRegistry _deadRegistry = new DeadEnemyRegistry(MaxDeadRegistry);
        // Replay registries survive a reconnect but must not leak across save slots or a
        // save reload. The tracker is seeded by the game's profile id/save singleton.
        private readonly SaveScopeTracker _saveScope = new SaveScopeTracker();
        // Transport peer IDs can change when the same player switches roles or transports.
        // Keep the revision origin stable for the lifetime of the local replay cache.
        private readonly ulong _revisionOrigin = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0) | 1UL;
        // Dead snapshot entries whose scene is not loaded yet. Applying them immediately
        // dropped bosses killed before a late joiner entered the room; retry after a load.
        private readonly Dictionary<ulong, PendingDeadEnemy> _pendingDeadEnemies =
            new Dictionary<ulong, PendingDeadEnemy>();
        private readonly LinkedList<ulong> _pendingDeadOrder = new LinkedList<ulong>();
        private readonly DeferredEnemyDamageLedger _unloadedEnemyDamage = new DeferredEnemyDamageLedger();
        private float _pendingDeadRetryAt;
        private readonly Dictionary<ulong, WorldEventPacket> _worldEvents = new Dictionary<ulong, WorldEventPacket>();
        private readonly Queue<ulong> _worldEventOrder = new Queue<ulong>();
        private readonly Dictionary<ulong, PersistentStatePacket> _persistentStates = new Dictionary<ulong, PersistentStatePacket>();
        private readonly RevisionLedger _appliedWorldRevisions = new RevisionLedger();
        private readonly RevisionLedger _appliedPersistentRevisions = new RevisionLedger();
        // Reliable packets rejected by transport backpressure are gone for good. Once the
        // backlog drains, the host replays idempotent world state instead of leaving the
        // client permanently behind.
        private long _observedDroppedReliable;
        private bool _resyncAfterBacklog;        private readonly Queue<ulong> _persistentStateOrder = new Queue<ulong>();
        private readonly Dictionary<ulong, PersistentStatePacket> _persistentLastValue = new Dictionary<ulong, PersistentStatePacket>();
        // States that arrived while their scene was not loaded. They are retried after a
        // scene change instead of being dropped; a late joiner in another room otherwise
        // never learns about doors/levers/chests the host already changed.
        private readonly Dictionary<ulong, PersistentStatePacket> _pendingPersistentStates = new Dictionary<ulong, PersistentStatePacket>();
        private readonly LinkedList<ulong> _pendingPersistentOrder = new LinkedList<ulong>();
        private readonly Dictionary<ulong, WorldEventPacket> _pendingWorldEvents = new Dictionary<ulong, WorldEventPacket>();
        private readonly LinkedList<ulong> _pendingWorldEventOrder = new LinkedList<ulong>();
        private Dictionary<ulong, PersistentItem<bool>>? _boolItems;
        private Dictionary<ulong, PersistentItem<int>>? _intItems;
        private string _persistentIndexScene = string.Empty;
        private bool _persistentIndexDirty;
        private float _pendingPersistentRetryAt;
        private float _pendingWorldRetryAt;
        private float _nextAmbiguousMatchLogAt;
        private int _suppressedAmbiguousMatchLogs;
        private float _nextEnemyLookupFailureLogAt;

        // Persistent bool/int items are polled once per second. The SaveState hook covers
        // the common path; polling catches doors/chests/lifts that mutate their value
        // without calling SaveState immediately, plus items whose script drives them.
        private float _persistentPollAt;
        private const float PersistentPollInterval = 1f;

        private static System.Reflection.FieldInfo? _tookDamageField;
        private static bool _tookDamageFieldResolved;
        private static bool _phaseNotifyFailureLogged;

        private const int MaxPendingPersistentStates = 4096;
        private const int MaxPendingWorldEvents = 1024;

        private readonly WorldReplay _worldReplay = new();
        private readonly Dictionary<NetworkPeerId, WorldReplay> _peerWorldReplays = new();
        private readonly Dictionary<NetworkPeerId, float> _peerWorldProgressAt = new();
        private bool _worldReplayPending;

        private string _sceneName = string.Empty;
        private int _sceneHandle = -1;
        private float _snapshotTimer;
        private float _cosmeticCatchUpAt;
        private uint _packetSequence;

        // Snapshots are normally change-driven. A periodic reconciliation resends every
        // damaged/dead enemy even if an earlier send was dropped by the transport, and a
        // newly connected peer requests an immediate one so it does not wait for a change.
        private const float SnapshotReconcileInterval = 10f;
        private float _snapshotReconcileAt;
        private bool _forceSnapshotReconcile;

        // Stage 1 enemy smoothing (client only). The host position is recorded per enemy and
        // LateUpdate pulls the live transform toward the extrapolated host target instead of
        // snapping it: no 4-unit hard corrections, no visible teleporting for normal drift.
        // A hard snap remains only for genuinely huge divergence (different room/desync).
        private const float RemoteEnemySmoothingSharpness = 14f;
        private const float RemoteEnemyExtrapolationMaxAge = 0.35f;
        private const float RemoteEnemySnapDistance = 8f;
        private const float RemoteEnemyTrackStaleSeconds = 1.5f;
        private const float PositionCorrectionLogInterval = 1f;
        private float _lastPositionCorrectionLogAt = -1000f;

        private struct RemoteEnemyPositionTrack
        {
            public HealthManager? Target;
            public float TargetX;
            public float TargetY;
            public float VelX;
            public float VelY;
            public float UpdatedAt;
        }

        private readonly Dictionary<ulong, RemoteEnemyPositionTrack> _remoteEnemyPositions =
            new Dictionary<ulong, RemoteEnemyPositionTrack>();
        private readonly List<ulong> _remoteEnemyPositionRemovals = new List<ulong>();

        // Change-driven snapshot cadence for the host (4 Hz instead of 1 Hz). Entries are only
        // emitted when something changed, so the extra ticks add no traffic for idle enemies.
        private const float SnapshotTickInterval = 0.25f;

        // Host-side position refresh threshold (world units): an alive, already-tracked enemy
        // that moved further than this since its last sent position is re-emitted on the
        // regular snapshot tick. Lowered from 1.5 to 0.75 for tighter mob tracking.
        private const float PositionSendThreshold = 0.75f;

        // Boss FSM state sync (phases and animations). Bosses are PlayMaker FSMs that drive
        // both phases and their tk2d animations. The host is authoritative: the hash of its
        // main FSM's active state travels with the boss snapshot entry, and the client jumps
        // its own FSM to the same state when the mismatch persists past this hysteresis.
        private const float BossStateAlignHysteresis = 0.5f;
        // Ordinary enemies change FSM states much more often than bosses; require a longer
        // persistent mismatch before jumping their state so local AI is not interrupted.
        private const float EnemyStateAlignHysteresis = 1.0f;
        private const float BossStateAlignLogInterval = 2f;
        private float _lastBossAlignLogAt = -1000f;

        private struct BossStateMismatch
        {
            public uint HostHash;
            public float Since;
        }

        private readonly Dictionary<ulong, BossStateMismatch> _bossStateMismatch = new Dictionary<ulong, BossStateMismatch>();

        // Broader boss detection for FSM relay / state-hash sync. Cached per HealthManager
        // instance (deterministic per prefab; cleared alongside the snapshot state).
        private const int BossSyncMinInitHp = 150;
        private const int BossSyncMinFsmStates = 12;
        private const float BossFsmEventDedupeWindow = 0.5f;
        private const float BossFsmEventPruneAge = 2f;
        private const int BossFsmEventPruneThreshold = 256;
        private const float BossFsmEventLogInterval = 2f;
        private const int BossFsmEventMaxStaleRecords = 1024;
        // Static: IsBossSyncTarget is static and is also called from the FSM hook.
        private static readonly Dictionary<int, bool> _bossSyncTargetCache = new Dictionary<int, bool>();
        // Main FSM selection per HealthManager instance: GetComponents allocates an array and
        // the snapshot + boss state tracker would otherwise re-scan FSMs once per second.
        private static readonly Dictionary<int, PlayMakerFSM?> _mainBossFsmCache = new Dictionary<int, PlayMakerFSM?>();
        private readonly Dictionary<(ulong, string, string), float> _recentLocalBossEvents = new Dictionary<(ulong, string, string), float>();
        private readonly List<(ulong, string, string)> _bossEventPruneKeys = new List<(ulong, string, string)>();
        private float _lastBossFsmEventLogAt = -1000f;
        private float _lastBossFsmSendWarnAt = -1000f;

        private static AccessTools.FieldRef<HealthManager, int>? _initHpRef;
        private static AccessTools.FieldRef<HealthManager, bool>? _bigEnemyDeathRef;
        private static AccessTools.FieldRef<HealthManager, bool>? _ignorePersistenceRef;
        private static bool _bossFlagRefsResolved;
        private static bool _initHpResolved;
        private static bool _bossProbeWarningLogged;

        // Edge-triggered boss-sequence tracking: sequences reuse boss hierarchy keys, so
        // death records created during one attempt must not survive into the next.
        private bool _wasInBossSequence;

        /// <summary>
        /// Binds the controller to the plugin.
        /// </summary>
        public void Initialize(SilksongCoopPlugin plugin)
        {
            _plugin = plugin;
        }

        /// <summary>
        /// Sets or updates the authority for a specific enemy.
        /// </summary>
        public void SetEnemyAuthority(ulong enemyKey, NetworkPeerId peerId)
        {
            _authorityMap[enemyKey] = peerId;
        }

        /// <summary>
        /// Attempts to get the authority for a specific enemy.
        /// </summary>
        public bool TryGetEnemyAuthority(ulong enemyKey, out NetworkPeerId peerId)
        {
            return _authorityMap.TryGetValue(enemyKey, out peerId);
        }

        /// <summary>
        /// Gets the count of tracked enemy authority entries (for diagnostics and testing).
        /// </summary>
        public int AuthorityMapCount => _authorityMap.Count;

        /// <summary>
        /// Clears all per-session state. Host snapshot timestamps restart when the host
        /// process restarts, so stale entries must not reject the new session's packets.
        /// </summary>
        public void ResetSession()
        {
            RefreshSaveScope();
            _service.Reset();
            _authorityMap.Clear();
            _keyCache = new ConditionalWeakTable<HealthManager, KeyHolder>();
            _lastSnapshot.Clear();
            _remoteEnemyPositions.Clear();
            _bossStateMismatch.Clear();
            _bossSyncTargetCache.Clear();
            _mainBossFsmCache.Clear();
            _recentLocalBossEvents.Clear();
            _enemyIndex.Clear();
            _enemyIndexDirty = true;
            ClearWorldObjectCaches();
            _snapshotTimer = 0f;
            _cosmeticCatchUpAt = 0f;
            _cosmeticReplay.Clear();
            _snapshotReconcileAt = 0f;
            _forceSnapshotReconcile = false;

            // Do NOT clear _sceneName here. Forcing a scene change on the next Update
            // used to wipe the world-event/dead-enemy catch-up registries exactly when a
            // new client connected, before they could be replayed.

            // The dead/world registries deliberately survive a reconnect: the next host
            // snapshot/world replay catches a newly connected client up.
            _worldReplay.Clear();
            _peerWorldReplays.Clear();
            _peerWorldProgressAt.Clear();
            _worldReplayPending = false;

            _pendingPersistentStates.Clear();
            _pendingPersistentOrder.Clear();
            _pendingWorldEvents.Clear();
            _pendingWorldEventOrder.Clear();
            _pendingWorldAttempts.Clear();
            ClearPendingCosmeticEvents();
            _pendingDeadEnemies.Clear();
            _pendingDeadOrder.Clear();
            _unloadedEnemyDamage.Reset();
            _pendingDeadRetryAt = 0f;
            // A new session may come from a different host whose revisions restart from a
            // lower value, so applied revisions must not carry over.
            _appliedWorldRevisions.Clear();
            _appliedPersistentRevisions.Clear();
            ClearDropReplicationState();
            ClearBattleSceneSyncState();
            ClearBossPhaseSyncState();
        }

        /// <summary>
        /// Clears replay registries when the game moved to a different save. Called on the
        /// cadence of Update and before any catch-up replay, so a switched save can never
        /// send the previous playthrough's doors, gates or boss deaths to a partner.
        /// </summary>
        private void RefreshSaveScope()
        {
            int profileId = 0;
            PlayerData? playerData = null;
            try
            {
                var gameManager = GameManager.instance;
                if (gameManager != null)
                    profileId = gameManager.profileID;

                // Only touch the PlayerData getter once a save is loaded. At the menu the
                // getter would create a default singleton as a side effect.
                if (profileId > 0)
                    playerData = PlayerData.instance;
            }
            catch
            {
                // Game singletons can disappear during teardown; keep the previous scope.
                return;
            }

            if (_saveScope.Observe(profileId, playerData))
            {
                ClearSaveScopedReplayState();
                SilksongCoopPlugin.LogInfo(
                    "[EnemySync] Save scope changed; cleared replay registries for the new playthrough");
            }
        }

        private void ClearSaveScopedReplayState()
        {
            _service.Reset();
            _authorityMap.Clear();
            _lastSnapshot.Clear();
            _remoteEnemyPositions.Clear();
            _bossStateMismatch.Clear();
            _bossSyncTargetCache.Clear();
            _mainBossFsmCache.Clear();
            _recentLocalBossEvents.Clear();
            _enemyIndex.Clear();
            _enemyIndexDirty = true;
            _deadRegistry.Clear();
            _worldEvents.Clear();
            _worldEventOrder.Clear();
            _persistentStates.Clear();
            _persistentStateOrder.Clear();
            _persistentLastValue.Clear();
            _pendingPersistentStates.Clear();
            _pendingPersistentOrder.Clear();
            _pendingWorldEvents.Clear();
            _pendingWorldEventOrder.Clear();
            _pendingWorldAttempts.Clear();
            ClearPendingCosmeticEvents();
            _pendingDeadEnemies.Clear();
            _pendingDeadOrder.Clear();
            _unloadedEnemyDamage.Reset();
            _worldReplay.Clear();
            _peerWorldReplays.Clear();
            _peerWorldProgressAt.Clear();
            _appliedWorldRevisions.Clear();
            _appliedPersistentRevisions.Clear();
            ClearWorldObjectCaches();
            ClearCosmeticHistory();
            ClearBattleSceneSyncState();
            ClearBossPhaseSyncState();
            _boolItems = null;
            _intItems = null;
            _suspendedPlatforms = null;
            _persistentIndexScene = string.Empty;
            _persistentIndexDirty = true;
            _worldReplayPending = true;
            _cosmeticCatchUpAt = 0f;
            _forceSnapshotReconcile = true;
        }

        private void Update()
        {
            // A save switch/reload invalidates every replay registry before it can be sent
            // to a new partner.
            RefreshSaveScope();

            // Repeatable boss sequences spawn the same hierarchy keys again; clear their
            // old death records as soon as the sequence ends, on both host and client.
            TrackBossSequenceTransition();

            // Track scene changes even while disconnected. Otherwise the first connection
            // looked like a scene change (empty _sceneName) and cleared dead enemies that
            // were recorded while playing solo, just before their catch-up replay.
            DetectSceneChange();

            // Poll even while solo: a change made before connecting is stored in the
            // persistent replay cache and sent to the partner on join.
            PollPersistentStateChanges();

            if (_plugin?.SessionState?.IsConnected != true) return;

            UpdateCosmeticCatchUp();
            PumpCosmeticReplay();
            PumpPendingPersistentStates();
            PumpPendingWorldEvents();
            PumpPendingCosmeticEvents();
            PumpPendingDeadEnemies();
            PumpLocalDropCaptures();
            PumpRemoteDrops();
            UpdateBattleSceneSync();
            UpdateBossPhaseSync();
            TrackReliableDrops();

            // Per-peer world replays run for both roles: a guest retries its own world
            // changes towards the host here (see SendLiveWorldChange).
            foreach (var peer in _plugin.SessionState.RemotePeerIds)
            {
                if (!_peerWorldReplays.TryGetValue(peer, out var replay)) continue;
                PumpWorldReplay(replay, peer);
                if (replay.Items.Count == 0) _peerWorldReplays.Remove(peer);
            }

            // Only the host is authoritative for periodic snapshots and world catch-up.
            if (_plugin.SessionState.IsHost != true) return;

            if (_worldReplayPending)
            {
                _worldReplayPending = false;
                QueueWorldReplay(_worldReplay);
            }

            PumpWorldReplay(_worldReplay);

            _snapshotTimer += Time.unscaledDeltaTime;

            bool reconcile = _forceSnapshotReconcile ||
                             Time.unscaledTime >= _snapshotReconcileAt;
            if (_snapshotTimer < SnapshotTickInterval && !reconcile) return;

            _snapshotTimer = 0f;
            if (reconcile)
            {
                _forceSnapshotReconcile = false;
                _snapshotReconcileAt = Time.unscaledTime + SnapshotReconcileInterval;
            }

            SendSnapshot(reconcile);
        }

        #region Enemy hits

        /// <summary>
        /// Called by the HealthManager.Hit postfix after the local player damaged an enemy.
        /// </summary>
        public void OnLocalHit(HealthManager target, HitInstance hit, int hpAfter, bool dead)
        {
            if (target == null) return;
            if (_plugin?.SessionState?.IsConnected != true) return;

            // A lethal hit is also a death record; use a fresh key so it cannot disagree
            // with OnLocalEnemyDeath (which must bypass the fingerprint cache).
            ulong key = dead ? GetFreshKey(target) : GetKey(target);
            if (key == 0) return;
            _enemyIndex[key] = target;

            // Keep the local HP baseline in the same bookkeeping as remote hits, so the
            // additive path knows the enemy was at 100 before this 10-damage hit.
            _service.NoteLocalEnemyState(key, dead ? 0 : Math.Max(0, hpAfter), dead);

            var packet = new EnemySyncPacket
            {
                Header = new PacketHeader(PacketType.EnemySync, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                EnemyKey = key,
                Hp = dead ? 0 : Math.Max(0, hpAfter),
                Damage = (short)Math.Clamp(hit.DamageDealt, 0, short.MaxValue),
                PositionX = target.transform.position.x,
                PositionY = target.transform.position.y,
                EventType = dead ? EnemySyncEventType.Death : EnemySyncEventType.Hit,
                AttackType = (byte)Math.Clamp((int)hit.AttackType, 0, 255)
            };

            SendEnemyPacket(packet);
        }

        /// <summary>
        /// Called when a local enemy dies from any source (including non-hero damage).
        /// </summary>
        public void OnLocalEnemyDeath(HealthManager healthManager)
        {
            if (healthManager == null) return;

            var target = healthManager.SendDamageTo ?? healthManager;
            if (target == null) return;

            // Death records survive scene changes and reconnect, so use a freshly computed
            // key rather than a cache entry that may predate an ancestor rename/pool reuse.
            ulong key = GetFreshKey(target);
            if (key == 0) return;
            _enemyIndex[key] = target;

            _service.NoteLocalEnemyState(key, 0, dead: true);

            // Register even before a peer connects so a later client is caught up. Bosses
            // are flagged here, while the scene is still loaded, because the registry uses
            // that flag to survive the scene change that follows a boss kill. A boss that
            // belongs to a repeatable sequence is tracked separately: it must disappear
            // from catch-up data when the sequence ends.
            ClassifyDeathRecord(target, healthManager, out bool isBoss, out bool sequenceBoss);
            _deadRegistry.Register(
                key,
                target.transform.position.x,
                target.transform.position.y,
                isBoss,
                sequenceBoss);

            if (_plugin?.SessionState?.IsConnected != true) return;

            var packet = new EnemySyncPacket
            {
                Header = new PacketHeader(PacketType.EnemySync, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                EnemyKey = key,
                Hp = 0,
                Damage = 0,
                PositionX = target.transform.position.x,
                PositionY = target.transform.position.y,
                EventType = EnemySyncEventType.Death,
                AttackType = (byte)AttackTypes.Nail
            };

            SendEnemyPacket(packet);
        }

        /// <summary>
        /// Applies a hit/death packet from the peer.
        /// </summary>
        /// <param name="packet">Hit or death event.</param>
        /// <param name="sender">
        /// Peer that sent the event. Used to prove the sender is actually in the local
        /// scene before any position-based fallback is allowed.
        /// </param>
        public void ApplyRemoteHit(EnemySyncPacket packet, NetworkPeerId sender)
        {
            bool dead = packet.EventType == EnemySyncEventType.Death;
            var session = _plugin?.SessionState;
            bool localHost = session?.IsHost == true;

            // A death must match the exact object: the packet may describe an enemy in a
            // scene this peer has not loaded, and the proximity fallback could kill an
            // unrelated enemy standing at similar coordinates in the current scene.
            // Hits keep the fallback to tolerate a hierarchy-hash drift, but only while
            // the sender is confirmed to be in this scene; otherwise a hit from another
            // room could damage a local enemy that happens to share the coordinates.
            bool sameScene = IsSenderInLocalScene(sender);
            var target = FindEnemy(
                packet.EnemyKey,
                packet.PositionX,
                packet.PositionY,
                allowProximity: !dead && sameScene);
            if (target == null)
            {
                if (!_unloadedEnemyDamage.TryRecord(packet.EnemyKey, sender.Value,
                        packet.Header.TickSequence, packet.Hp, packet.Damage,
                        NetworkClock.NowMs, out int totalClaimDamage))
                    return;

                // Cache a death for a not-yet-loaded enemy instead of recording it as
                // applied. Recording it here used to lose the kill forever and made the
                // later duplicate look like a stale packet.
                if (dead && packet.EnemyKey != 0)
                {
                    if (!localHost && session?.RemotePeerId.HasValue == true &&
                        session.RemotePeerId.Value != sender)
                        return; // Only the host can authorize an unloaded death on a client.
                    // The host is authoritative for every enemy it simulates. When the
                    // enemy is not loaded there is no host HP to merge, so a client's kill
                    // claim must at least prove that a damaging hit happened. A zero-damage
                    // claim used to be cached and then applied as an authoritative snapshot
                    // when the scene loaded, bypassing the hosted HP check entirely.
                    // Only unique events from the current, unexpired encounter prove damage.
                    if (localHost && totalClaimDamage <= 0)
                    {
                        SilksongCoopPlugin.LogWarn(
                            $"[EnemySync] Ignored deferred client death claim for {packet.EnemyKey}: no damage");
                        return;
                    }

                    CachePendingDeadEnemy(
                        new EnemySnapshotEntry
                        {
                            EnemyKey = packet.EnemyKey,
                            Hp = 0,
                            Flags = EnemySnapshotEntry.FlagDead,
                            PositionX = packet.PositionX,
                            PositionY = packet.PositionY
                        },
                        packet.Header.Timestamp,
                        (short)Math.Clamp(totalClaimDamage, 0, short.MaxValue),
                        fromRemoteClaim: true);
                }
                return;
            }

            if (!_unloadedEnemyDamage.TryObserve(sender.Value, packet.Header.TickSequence))
                return;
            _unloadedEnemyDamage.Forget(packet.EnemyKey);
            if (_pendingDeadEnemies.TryGetValue(packet.EnemyKey, out var priorClaim) && priorClaim.FromRemoteClaim)
                RemovePendingDeadEnemy(packet.EnemyKey);

            // The authority model is defined in docs/state-authority.md. While the host
            // actively simulates this enemy, its absolute HP is authoritative and every
            // other peer's hit is deferred: the host already received that hit and its
            // snapshot contains it, so applying it again would double-count the damage (or
            // let a client declare a death the host has not confirmed). The legacy
            // clamp exists only for callers that cannot determine the sender role.
            RemoteHitPolicy policy;
            if (localHost)
            {
                policy = RemoteHitPolicy.LocalHost;
            }
            else if (!_service.HasFreshHostAuthority(packet.EnemyKey))
            {
                policy = RemoteHitPolicy.NoAuthority;
            }
            else if (session?.RemotePeerId.HasValue == true &&
                     session.RemotePeerId.Value == sender)
            {
                policy = RemoteHitPolicy.Authoritative;
            }
            else
            {
                policy = RemoteHitPolicy.Deferred;
            }

            bool wasDead = target.GetIsDead();

            // The host merges every client claim into its own live HP. Seed the service
            // with the value it is actually simulating so a divergent client cannot lower
            // or kill the enemy on its own; this is not a local hit event.
            if (localHost && !wasDead)
                _service.NoteCurrentEnemyState(packet.EnemyKey, target.hp, dead: false);

            // Only mark the packet as applied once the target was found. Otherwise the
            // service would reject every retry even though nothing was applied locally.
            if (!_service.TryAcceptRemoteHit(
                    packet.EnemyKey,
                    packet.Hp,
                    dead,
                    packet.Damage,
                    sender.Value,
                    packet.Header.TickSequence,
                    policy,
                    out int appliedHp))
            {
                return;
            }

            // The service already decided whether the death is confirmed. A host that
            // downgraded a client's Death claim to ordinary damage returns HP > 0 here,
            // so `dead` must not be used directly or the host would kill itself.
            bool appliedDeath = appliedHp <= 0;
            ulong appliedKey = ApplyEnemyState(
                packet.EnemyKey, target, appliedHp, appliedDeath, authoritative: false);

            // The host resolved combined lethal damage: broadcast the death so clients that
            // clamped to 1 HP do not leave a zero-health enemy alive. Use the key of the
            // object that actually died, not a proximity-match packet key.
            if (localHost && appliedDeath && !wasDead)
            {
                var deathPacket = packet;
                if (appliedKey != 0) deathPacket.EnemyKey = appliedKey;
                deathPacket.Header = new PacketHeader(
                    PacketType.EnemySync,
                    WorldChannel,
                    ++_packetSequence,
                    NetworkClock.NowMs);
                deathPacket.Hp = 0;
                deathPacket.Damage = 0;
                deathPacket.EventType = EnemySyncEventType.Death;
                SendEnemyPacket(deathPacket);
            }
        }

        /// <returns>
        /// The key of the object that died, or 0 when the target is still alive. The host
        /// uses it to broadcast a death for the object it actually resolved.
        /// </returns>
        private ulong ApplyEnemyState(ulong enemyKey, HealthManager target, int hp, bool dead, bool authoritative, float entryX = 0f, float entryY = 0f, uint entryStateHash = 0)
        {
            if (target == null || target.GetIsDead()) return 0;

            using (RemoteApplyScope.Begin())
            {
                try
                {
                    if (dead || hp <= 0)
                    {
                        _remoteEnemyPositions.Remove(enemyKey);
                        // Prefer the target's own key over a proximity-match packet key.
                        ulong actualKey = GetFreshKey(target);
                        if (actualKey != 0) enemyKey = actualKey;
                        int hpBefore = target.hp;
                        target.hp = 0;
                        // The partner's drop list (EnemyDropSync) provides the pickups for this
                        // death; silence the local random drops that Die() would emit here.
                        ArmRemoteDropSuppression(target, enemyKey);
                        target.Die(null, AttackTypes.Nail, ignoreEvasion: true);
                        if (!target.GetIsDead())
                        {
                            // Die() early-returns when the health manager is not ready to die
                            // yet (isDead already set, object still initialising, boss FSM not
                            // started). Marking the kill in the registry while the object is
                            // alive locally is what left a "dead" boss that still needed one
                            // local hit. Restore the HP and leave the pending record for a retry.
                            target.hp = Math.Max(1, hpBefore);
                            return 0;
                        }
                        // Record the kill even when it came from a remote packet. The host
                        // that resolves a client's lethal hit must keep the death for late
                        // joiners after the enemy object disappears from the active index.
                        ClassifyDeathRecord(target, null, out bool isBoss, out bool sequenceBoss);
                        _deadRegistry.Register(
                            enemyKey,
                            target.transform.position.x,
                            target.transform.position.y,
                            isBoss,
                            sequenceBoss);
                        return enemyKey;
                    }

                    int next = authoritative ? hp : Math.Min(target.hp, hp);
                    int before = target.hp;
                    target.hp = Math.Max(1, next);

                    // A replicated hit (or a downward snapshot correction) must also drive
                    // the boss's phase FSM. Setting hp alone leaves PlayMaker bosses one
                    // phase behind: their transitions listen for the "TOOK DAMAGE" event
                    // that the local TakeDamage path emits. Re-emit the same signals
                    // without applying damage twice. Snapshots that merely confirm the
                    // current HP do not lower it, so they cannot re-trigger a phase.
                    if (target.hp < before)
                    {
                        NotifyBossTookDamage(target);
                    }

                    // Host-authoritative enemy position (client only). Record the host target;
                    // LateUpdate smoothly pulls the live transform toward it (velocity
                    // extrapolated), so mobs glide to the host's position instead of jumping.
                    if (authoritative &&
                        _plugin?.SessionState?.IsHost != true &&
                        target != null && target.hp > 0 && !target.GetIsDead() &&
                        target.gameObject != null && target.gameObject.activeInHierarchy &&
                        (entryX != 0f || entryY != 0f))
                    {
                        RecordRemoteEnemyPosition(enemyKey, target, entryX, entryY, Time.unscaledTime);
                    }

                    // Host-authoritative boss phase/animation alignment (client only).
                    // Host-authoritative FSM alignment for every enemy (bosses and regular mobs).
                    if (authoritative &&
                        _plugin?.SessionState?.IsHost != true &&
                        entryStateHash != 0 && target != null)
                    {
                        TrackBossState(enemyKey, target, entryStateHash);
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying enemy state: {ex.Message}");
                }
            }

            return 0;
        }

        /// <summary>
        /// Stores the latest authoritative host position for an enemy and estimates its
        /// velocity from consecutive snapshots (used for short extrapolation while the next
        /// snapshot is in flight).
        /// </summary>
        private void RecordRemoteEnemyPosition(ulong enemyKey, HealthManager target, float x, float y, float now)
        {
            float vx = 0f, vy = 0f;
            if (_remoteEnemyPositions.TryGetValue(enemyKey, out var previous))
            {
                float dt = now - previous.UpdatedAt;
                if (dt > 0.02f && dt <= 1.5f)
                {
                    vx = Mathf.Clamp((x - previous.TargetX) / dt, -25f, 25f);
                    vy = Mathf.Clamp((y - previous.TargetY) / dt, -25f, 25f);
                    vx = previous.VelX * 0.5f + vx * 0.5f;
                    vy = previous.VelY * 0.5f + vy * 0.5f;
                }
            }
            _remoteEnemyPositions[enemyKey] = new RemoteEnemyPositionTrack
            {
                Target = target,
                TargetX = x,
                TargetY = y,
                VelX = vx,
                VelY = vy,
                UpdatedAt = now
            };
        }

        // Runs after normal Update/physics so the smoothed position wins over AI root motion.
        private void LateUpdate()
        {
            if (_remoteEnemyPositions.Count == 0) return;
            var plugin = _plugin;
            if (plugin?.SessionState?.IsConnected != true || plugin.SessionState.IsHost == true) return;
            UpdateRemoteEnemyPositions();
        }

        private void UpdateRemoteEnemyPositions()
        {
            float now = Time.unscaledTime;
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f || dt > 0.25f) dt = 0.016f;
            float blend = 1f - Mathf.Exp(-RemoteEnemySmoothingSharpness * dt);
            _remoteEnemyPositionRemovals.Clear();

            foreach (var pair in _remoteEnemyPositions)
            {
                var track = pair.Value;
                var target = track.Target;
                if (target == null || target.gameObject == null || !target.gameObject.activeInHierarchy ||
                    target.GetIsDead() || target.hp <= 0 || now - track.UpdatedAt > RemoteEnemyTrackStaleSeconds)
                {
                    _remoteEnemyPositionRemovals.Add(pair.Key);
                    continue;
                }

                try
                {
                    var tf = target.transform;
                    float age = Mathf.Clamp(now - track.UpdatedAt, 0f, RemoteEnemyExtrapolationMaxAge);
                    float tx = track.TargetX + track.VelX * age;
                    float ty = track.TargetY + track.VelY * age;
                    float dx = tx - tf.position.x;
                    float dy = ty - tf.position.y;
                    float sqr = dx * dx + dy * dy;
                    if (sqr > RemoteEnemySnapDistance * RemoteEnemySnapDistance)
                    {
                        tf.position = new Vector3(tx, ty, tf.position.z);
                        if (now - _lastPositionCorrectionLogAt >= PositionCorrectionLogInterval)
                        {
                            _lastPositionCorrectionLogAt = now;
                            SilksongCoopPlugin.LogInfo($"[EnemySync] Snapped remote enemy {pair.Key} to host position (distance={Mathf.Sqrt(sqr):F1})".Replace(',', '.'));
                        }
                    }
                    else if (sqr > 0.0001f)
                    {
                        tf.position = new Vector3(tf.position.x + dx * blend, tf.position.y + dy * blend, tf.position.z);
                    }
                }
                catch
                {
                    _remoteEnemyPositionRemovals.Add(pair.Key);
                }
            }

            for (int i = 0; i < _remoteEnemyPositionRemovals.Count; i++)
                _remoteEnemyPositions.Remove(_remoteEnemyPositionRemovals[i]);
            _remoteEnemyPositionRemovals.Clear();
        }
        /// <summary>
        /// FNV-1a 32-bit over "fsmName\u0001stateName". 0 is reserved for "unknown".
        /// </summary>
        private static uint HashBossFsmState(string? fsmName, string? stateName)
        {
            unchecked
            {
                uint hash = 2166136261;
                string name = fsmName ?? string.Empty;
                for (int i = 0; i < name.Length; i++)
                {
                    hash ^= (byte)name[i];
                    hash *= 16777619;
                    hash ^= (byte)(name[i] >> 8);
                    hash *= 16777619;
                }
                hash ^= 1u;
                hash *= 16777619;
                string state = stateName ?? string.Empty;
                for (int i = 0; i < state.Length; i++)
                {
                    hash ^= (byte)state[i];
                    hash *= 16777619;
                    hash ^= (byte)(state[i] >> 8);
                    hash *= 16777619;
                }
                return hash == 0 ? 1u : hash;
            }
        }

        /// <summary>
        /// Deterministic pick of a boss's main PlayMaker FSM: the FSM with the most states
        /// (ties broken by FSM name), so host and client select the same one on the same
        /// prefab.
        /// </summary>
        private static PlayMakerFSM? SelectMainBossFsm(HealthManager target)
        {
            if (target == null) return null;
            try
            {
                int id = target.GetInstanceID();
                if (_mainBossFsmCache.TryGetValue(id, out var cached))
                    return cached;

                var selected = SelectMainBossFsmUncached(target);
                _mainBossFsmCache[id] = selected;
                return selected;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static PlayMakerFSM? SelectMainBossFsmUncached(HealthManager target)
        {
            try
            {
                var fsms = target.GetComponents<PlayMakerFSM>();
                PlayMakerFSM? best = null;
                int bestCount = -1;
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null || fsm.Fsm == null) continue;
                    var states = fsm.FsmStates;
                    int count = states != null ? states.Length : 0;
                    if (count == 0) continue;
                    if (count > bestCount ||
                        (count == bestCount && best != null && best.Fsm != null &&
                         string.CompareOrdinal(fsm.Fsm.Name, best.Fsm.Name) < 0))
                    {
                        best = fsm;
                        bestCount = count;
                    }
                }
                return best;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static uint ComputeBossStateHash(HealthManager target)
        {
            var fsm = SelectMainBossFsm(target);
            if (fsm == null || fsm.Fsm == null) return 0;
            string state = fsm.ActiveStateName;
            if (string.IsNullOrEmpty(state)) return 0;
            return HashBossFsmState(fsm.Fsm.Name, state);
        }

        /// <summary>
        /// Client-side boss FSM alignment. The host's active-state hash must persist for
        /// <see cref="BossStateAlignHysteresis"/> before the client jumps its own FSM to the
        /// same state (resolved by hashing our own state names — same prefab layout). This
        /// keeps boss phases and their tk2d animations in step without fighting fast local
        /// transitions.
        /// </summary>
        private void TrackBossState(ulong enemyKey, HealthManager target, uint hostHash)
        {
            if (target == null || hostHash == 0 || target.GetIsDead())
            {
                _bossStateMismatch.Remove(enemyKey);
                return;
            }

            var fsm = SelectMainBossFsm(target);
            var fsmObj = fsm != null ? fsm.Fsm : null;
            if (fsm == null || fsmObj == null)
            {
                _bossStateMismatch.Remove(enemyKey);
                return;
            }

            string localState = fsm.ActiveStateName;
            if (string.IsNullOrEmpty(localState)) return;

            string fsmName = fsmObj.Name ?? string.Empty;
            if (HashBossFsmState(fsmName, localState) == hostHash)
            {
                _bossStateMismatch.Remove(enemyKey);
                return;
            }

            // "Who is further": if our own phase is ahead of the host's on the FSM transition
            // graph, keep it — the host receives our phase report and adopts it too. Only pull
            // back to the host's state when we do not look further along.
            string? hostStateNameForOrder = ResolveBossStateName(target, hostHash);
            if (!string.IsNullOrEmpty(hostStateNameForOrder) &&
                BossPhaseOrder.IsFurther(localState, hostStateNameForOrder,
                    BuildBossPhaseGraph(SelectMainBossFsm(target))))
            {
                _bossStateMismatch.Remove(enemyKey);
                return;
            }

            float now = Time.unscaledTime;
            if (!_bossStateMismatch.TryGetValue(enemyKey, out var mismatch) || mismatch.HostHash != hostHash)
            {
                _bossStateMismatch[enemyKey] = new BossStateMismatch { HostHash = hostHash, Since = now };
                return;
            }
            float alignHysteresis = IsBossSyncTarget(target) ? BossStateAlignHysteresis : EnemyStateAlignHysteresis;
            if (now - mismatch.Since < alignHysteresis) return;

            try
            {
                if (!fsmObj.Active || fsmObj.Finished || fsmObj.IsSwitchingState) return;

                string? hostStateName = ResolveBossStateName(target, hostHash);
                if (string.IsNullOrEmpty(hostStateName) || hostStateName == localState)
                {
                    _bossStateMismatch.Remove(enemyKey);
                    return;
                }

                fsm.SetState(hostStateName!);
                _bossStateMismatch.Remove(enemyKey);
                SyncDiagnostics.BossAlignments++;
                SyncDiagnostics.LastBossAlignment = enemyKey + ": " + localState + " -> " + hostStateName;
                SyncDiagnostics.Note("[EnemySync] boss align " + enemyKey + ": " + localState + " -> " + hostStateName);
                if (now - _lastBossAlignLogAt >= BossStateAlignLogInterval)
                {
                    _lastBossAlignLogAt = now;
                    SilksongCoopPlugin.LogInfo(
                        $"[EnemySync] Aligned boss {enemyKey} state {localState} -> {hostStateName}");
                }
            }
            catch (Exception ex)
            {
                _bossStateMismatch.Remove(enemyKey);
                SilksongCoopPlugin.LogWarn($"[EnemySync] Boss state alignment failed: {ex.Message}");
            }
        }

        /// <summary>Resolves the host FSM state name from its hash using the local state list.</summary>
        private static string? ResolveBossStateName(HealthManager target, uint hostHash)
        {
            if (target == null || hostHash == 0) return null;
            try
            {
                var fsm = SelectMainBossFsm(target);
                var states = fsm?.FsmStates;
                if (states == null) return null;
                for (int i = 0; i < states.Length; i++)
                {
                    var state = states[i];
                    if (state == null) continue;
                    if (HashBossFsmState(fsm!.Fsm?.Name ?? string.Empty, state.Name) == hostHash)
                        return state.Name;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Re-emits the damage signals that <c>HealthManager.TakeDamage</c> would have
        /// produced locally: the C# <c>TookDamage</c> event and the PlayMaker
        /// <c>TOOK DAMAGE</c> event. Only called for replicated hits on bosses, where the
        /// phase state machine otherwise lags one hit behind the shared HP bar.
        /// </summary>
        private static void NotifyBossTookDamage(HealthManager target)
        {
            if (target == null || !IsBoss(target)) return;

            try
            {
                if (!_tookDamageFieldResolved)
                {
                    _tookDamageFieldResolved = true;
                    _tookDamageField = AccessTools.Field(typeof(HealthManager), "TookDamage");
                }

                if (_tookDamageField?.GetValue(target) is Action handlers)
                {
                    handlers.Invoke();
                }

                FSMUtility.SendEventToGameObject(target.gameObject, "TOOK DAMAGE");
            }
            catch (Exception ex)
            {
                if (!_phaseNotifyFailureLogged)
                {
                    _phaseNotifyFailureLogged = true;
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Boss phase notification failed: {ex.Message}");
                }
            }
        }

        private void SendEnemyPacket(EnemySyncPacket packet)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                SendBuffer(buffer, writer.Position);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending enemy packet: {ex.Message}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        #endregion

        #region Boss FSM event relay

        /// <summary>
        /// Called by the Fsm.ProcessEvent postfix on the host for every non-system event
        /// delivered to a boss-sync-target's FSM. Records the local firing time (dedupe on
        /// the client) and, on the host only, broadcasts the event to the peer(s).
        /// </summary>
        public void OnLocalBossFsmEvent(HealthManager owner, string fsmName, string eventName)
        {
            try
            {
                if (owner == null) return;
                if (string.IsNullOrEmpty(fsmName) || string.IsNullOrEmpty(eventName)) return;
                if (_plugin?.SessionState?.IsConnected != true) return;
                if (!IsBossSyncTarget(owner)) return;

                ulong key = GetKey(owner);
                if (key == 0) return;

                PruneRecentBossEvents();
                _recentLocalBossEvents[(key, fsmName, eventName)] = Time.unscaledTime;

                if (_plugin.SessionState.IsHost != true) return;

                var packet = new BossFsmEventPacket
                {
                    Header = new PacketHeader(PacketType.BossFsmEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    EnemyKey = key,
                    FsmName = fsmName,
                    EventName = eventName
                };

                bool sent = false;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(256);
                try
                {
                    var writer = new PacketWriter(buffer);
                    packet.Serialize(ref writer);
                    sent = SendBuffer(buffer, writer.Position);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }

                if (!sent && Time.unscaledTime - _lastBossFsmSendWarnAt >= 5f)
                {
                    _lastBossFsmSendWarnAt = Time.unscaledTime;
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Boss FSM event {eventName} -> {key} was refused by transport");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] OnLocalBossFsmEvent failed: {ex.Message}");
            }
        }

        private void PruneRecentBossEvents()
        {
            if (_recentLocalBossEvents.Count < BossFsmEventPruneThreshold) return;
            float now = Time.unscaledTime;
            _bossEventPruneKeys.Clear();
            foreach (var pair in _recentLocalBossEvents)
            {
                if (now - pair.Value > BossFsmEventPruneAge) _bossEventPruneKeys.Add(pair.Key);
            }
            for (int i = 0; i < _bossEventPruneKeys.Count; i++) _recentLocalBossEvents.Remove(_bossEventPruneKeys[i]);
            _bossEventPruneKeys.Clear();

            // Bounded safety net: a fight that fires many distinct events within the stale
            // window must never grow the dictionary without limit.
            if (_recentLocalBossEvents.Count >= BossFsmEventMaxStaleRecords * 2)
            {
                _bossEventPruneKeys.Clear();
                foreach (var pair in _recentLocalBossEvents)
                {
                    if (now - pair.Value > BossFsmEventDedupeWindow) _bossEventPruneKeys.Add(pair.Key);
                }
                for (int i = 0; i < _bossEventPruneKeys.Count; i++) _recentLocalBossEvents.Remove(_bossEventPruneKeys[i]);
                _bossEventPruneKeys.Clear();
            }
        }

        /// <summary>
        /// Client side: replays a host-relayed boss FSM event on the matching local boss FSM.
        /// </summary>
        public void ApplyRemoteBossFsmEvent(BossFsmEventPacket packet)
        {
            try
            {
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true || session.IsHost == true) return;
                if (packet.EnemyKey == 0 || string.IsNullOrEmpty(packet.FsmName) || string.IsNullOrEmpty(packet.EventName)) return;

                HealthManager? hm = null;
                try
                {
                    EnsureEnemyIndex();
                    _enemyIndex.TryGetValue(packet.EnemyKey, out hm);
                }
                catch { hm = null; }

                if (hm == null)
                    hm = FindEnemy(packet.EnemyKey, 0f, 0f, allowProximity: false);
                if (hm == null) return;
                if (!IsBossSyncTarget(hm)) return;
                // The local boss is already dead (snapshot death applied): replaying the host's
                // death-sequence FSM events re-runs the death/shake effects a second time and
                // leaves guests with a persistent screen shake.
                if (hm.GetIsDead()) return;

                if (_recentLocalBossEvents.TryGetValue((packet.EnemyKey, packet.FsmName, packet.EventName), out float localAt) &&
                    Time.unscaledTime - localAt <= BossFsmEventDedupeWindow)
                {
                    return;
                }

                PlayMakerFSM? targetFsm = null;
                var fsms = hm.GetComponents<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null || fsm.Fsm == null) continue;
                    if (string.Equals(fsm.Fsm.Name, packet.FsmName, StringComparison.Ordinal))
                    {
                        targetFsm = fsm;
                        break;
                    }
                }
                if (targetFsm == null) return;

                using (RemoteApplyScope.Begin())
                {
                    targetFsm.SendEvent(packet.EventName);
                }

                float now = Time.unscaledTime;
                if (now - _lastBossFsmEventLogAt >= BossFsmEventLogInterval)
                {
                    _lastBossFsmEventLogAt = now;
                    SilksongCoopPlugin.LogInfo($"[EnemySync] Boss FSM event {packet.EventName} -> {packet.EnemyKey} ({packet.FsmName})");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] ApplyRemoteBossFsmEvent failed: {ex.Message}");
            }
        }

        #endregion

        #region Snapshots

        /// <summary>
        /// Asks the host to send a full snapshot and replay past world changes to the new
        /// peer. Clearing the sent markers ensures the new peer also gets current enemy state.
        /// Existing peers merely receive idempotent repeats.
        /// </summary>
        /// <summary>
        /// Requests an immediate reconciliation snapshot on the next <c>Update</c>,
        /// bypassing the periodic reconcile timer. Intended to be called on the host.
        /// </summary>
        public void RequestForceReconcile() { _forceSnapshotReconcile = true; }

        public void BeginCatchUpForNewPeer(NetworkPeerId peer)
        {
            RefreshSaveScope();
            _lastSnapshot.Clear();
            _remoteEnemyPositions.Clear();
            _bossStateMismatch.Clear();
            _bossSyncTargetCache.Clear();
            _mainBossFsmCache.Clear();
            _recentLocalBossEvents.Clear();
            _peerWorldProgressAt.Remove(peer);
            var replay = new WorldReplay();
            QueueWorldReplay(replay);
            if (replay.Items.Count > 0) _peerWorldReplays[peer] = replay;
            _forceSnapshotReconcile = true;
        }

        /// <summary>
        /// Detects reliable packets rejected by transport backpressure and schedules an
        /// idempotent replay once the backlog has drained. Without this, a burst that fills
        /// the reliable queue leaves world state permanently behind even though the
        /// connection itself recovers.
        /// </summary>
        private void TrackReliableDrops()
        {
            if (_plugin?.ActiveTransport is not IReliableDropDiagnostics diagnostics)
                return;

            long dropped = diagnostics.DroppedReliablePackets;
            if (dropped < _observedDroppedReliable)
            {
                // A new transport instance starts its counter from zero.
                _observedDroppedReliable = dropped;
            }
            else if (dropped > _observedDroppedReliable)
            {
                _observedDroppedReliable = dropped;
                _resyncAfterBacklog = true;
            }

            if (!_resyncAfterBacklog) return;

            // Do not add more traffic while the reliable queue is still near its cap.
            if (_plugin.ActiveTransport.ReliableBacklogCount > NetworkLimits.ResyncBacklogThreshold) return;

            _resyncAfterBacklog = false;
            if (_plugin.SessionState?.IsHost != true) return;

            _worldReplayPending = true;
            _forceSnapshotReconcile = true;
            SilksongCoopPlugin.LogInfo("[EnemySync] Reliable backlog recovered; replaying world state");
        }

        private void SendSnapshot(bool reconcile)
        {
            if (reconcile) SyncDiagnostics.SnapshotsReconcile++;
            // The index is also our active-enemy enumeration, so one rebuild replaces the
            // old "copy to List<HealthManager>" and every FindEnemy scan for this snapshot.
            RebuildEnemyIndex();
            _snapshotBatch.Clear();

            foreach (var pair in _enemyIndex)
            {
                var hm = pair.Value;
                if (hm == null) continue;

                ulong key = pair.Key;
                int hp = Math.Max(0, hm.hp);
                bool dead = hm.GetIsDead();
                int initHp = Math.Max(1, GetInitHp(hm));

                bool known = _lastSnapshot.TryGetValue(key, out var last);
                bool wasDead = known && last.Dead;

                // Alive, tracked enemies whose position drifted noticeably from the last
                // position sent are refreshed on the regular tick. Dead enemies never
                // trigger position sends (death itself is sent once).
                bool moved = false;
                if (known && !dead && !wasDead)
                {
                    Vector3 currentPosition = hm.transform.position;
                    float dx = currentPosition.x - last.X;
                    float dy = currentPosition.y - last.Y;
                    moved = dx * dx + dy * dy > PositionSendThreshold * PositionSendThreshold;
                }

                // FSM state hash for every alive enemy (bosses + ordinary mobs): lets the client
                // align phases/animations even when HP and position did not change. Dead enemies keep 0.
                uint stateHash = 0;
                if (!dead)
                    stateHash = ComputeBossStateHash(hm);
                bool stateChanged = known && !dead && !wasDead && stateHash != 0 && stateHash != last.StateHash;

                // The policy is shared with Core tests: first-seen, damaged, changed,
                // moved, state-changed and newly-dead enemies are sent; a reconciliation pass
                // sends everything.
                if (!EnemySnapshotSendPolicy.ShouldSend(
                        reconcile, known, last.Hp, hp, initHp, dead, wasDead, moved, stateChanged))
                {
                    continue;
                }

                // One transform read per emitted enemy instead of two property accesses.
                Vector3 position = hm.transform.position;
                _snapshotBatch.Add(new EnemySnapshotEntry
                {
                    EnemyKey = key,
                    Hp = dead ? 0 : hp,
                    Flags = dead ? EnemySnapshotEntry.FlagDead : (byte)0,
                    PositionX = position.x,
                    PositionY = position.y,
                    StateHash = stateHash
                });

                if (_snapshotBatch.Count >= EnemySnapshotPacket.MaxEntries)
                    FlushSnapshotBatch();
            }

            // Enemies killed before the current client connected may already be gone from
            // EnumerateActiveEnemies(). Replay them from the local death registry. Boss
            // records survive scene changes, so this also covers a late joiner who enters
            // the boss room after the host has already left it.
            List<ulong>? respawnedKeys = null;
            foreach (var dead in _deadRegistry.Records)
            {
                // The same key is alive in the active scene again: the enemy respawned (arena
                // wave, or a room reload the game does not persist). Re-sending the stale dead
                // record alongside the alive entry made the guest kill the respawned enemy and
                // then refuse the alive snapshot forever.
                if (_enemyIndex.TryGetValue(dead.Key, out var live) && live != null && !live.GetIsDead())
                {
                    (respawnedKeys ??= new List<ulong>()).Add(dead.Key);
                    continue;
                }

                if (!reconcile &&
                    _lastSnapshot.TryGetValue(dead.Key, out var alreadySent) && alreadySent.Dead)
                {
                    continue;
                }

                _snapshotBatch.Add(new EnemySnapshotEntry
                {
                    EnemyKey = dead.Key,
                    Hp = 0,
                    Flags = EnemySnapshotEntry.FlagDead,
                    PositionX = dead.Value.X,
                    PositionY = dead.Value.Y
                });

                if (_snapshotBatch.Count >= EnemySnapshotPacket.MaxEntries)
                    FlushSnapshotBatch();
            }

            if (respawnedKeys != null)
            {
                for (int i = 0; i < respawnedKeys.Count; i++)
                    _deadRegistry.Remove(respawnedKeys[i]);
                SilksongCoopPlugin.LogInfo(
                    $"[EnemySync] Dropped {respawnedKeys.Count} death record(s) for enemies that respawned alive");
            }

            FlushSnapshotBatch();
        }

        private void FlushSnapshotBatch()
        {
            if (_snapshotBatch.Count == 0) return;

            if (SendSnapshotBatch(_snapshotBatch))
            {
                MarkSnapshotBatchSent(_snapshotBatch);
            }
            _snapshotBatch.Clear();
        }

        /// <summary>
        /// Records a batch as sent only after serialization and the transport call
        /// succeeded. Marking before the send meant a single failure suppressed that enemy
        /// for the rest of the session.
        /// </summary>
        private void MarkSnapshotBatchSent(List<EnemySnapshotEntry> batch)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                var entry = batch[i];
                _lastSnapshot[entry.EnemyKey] = new SnapshotState
                {
                    Hp = entry.Hp,
                    Dead = entry.IsDead,
                    X = entry.PositionX,
                    Y = entry.PositionY,
                    StateHash = entry.StateHash
                };
            }
        }

        private bool SendSnapshotBatch(List<EnemySnapshotEntry> batch)
        {
            int count = Math.Min(batch.Count, _snapshotEntryBuffer.Length);
            for (int i = 0; i < count; i++)
            {
                _snapshotEntryBuffer[i] = batch[i];
            }

            var packet = new EnemySnapshotPacket
            {
                Header = new PacketHeader(PacketType.EnemySnapshot, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                Entries = _snapshotEntryBuffer,
                Count = count
            };

            byte[] buffer = ArrayPool<byte>.Shared.Rent(1024);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                if (!SendBuffer(buffer, writer.Position, requireReliableCapacity: true)) return false;
                SyncDiagnostics.SnapshotsSent++;
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending snapshot: {ex.Message}");
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        /// <summary>
        /// Rebuilds the exact-key enemy index for the active scene. Called at the start of
        /// each host snapshot and lazily on a client when the scene changed.
        /// </summary>
        private void RebuildEnemyIndex()
        {
            RefreshKeyCacheIfNeeded();
            _enemyIndex.Clear();
            _enemyIndexDirty = true;
            try
            {
                foreach (var hm in HealthManager.EnumerateActiveEnemies())
                {
                    if (hm == null) continue;
                    ulong key = GetKey(hm);
                    if (key != 0) _enemyIndex[key] = hm;
                }
                _enemyIndexDirty = false;
                _enemyIndexFailureLogged = false;
                _nextEnemyIndexRebuildAt = Time.unscaledTime + 5f;
            }
            catch (Exception ex)
            {
                // Keep the fallback scan working and avoid rebuilding on every hit; the
                // next host snapshot retries. Log once per failure streak.
                _enemyIndex.Clear();
                _enemyIndexDirty = false;
                _nextEnemyIndexRebuildAt = Time.unscaledTime + 5f;
                if (!_enemyIndexFailureLogged)
                {
                    _enemyIndexFailureLogged = true;
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Enemy index rebuild failed: {ex.Message}");
                }
            }
        }

        private void EnsureEnemyIndex()
        {
            // Clients do not send snapshots, so periodically rebuild to drop dead/inactive
            // entries and pick up dynamically spawned enemies. Hosts also rebuild every
            // snapshot, which resets this deadline sooner.
            RefreshKeyCacheIfNeeded();
            if (_enemyIndexDirty || Time.unscaledTime >= _nextEnemyIndexRebuildAt)
            {
                RebuildEnemyIndex();
            }
        }

        /// <summary>
        /// Applies an authoritative host snapshot (client side only). Position-based
        /// matching of live entries is allowed only while the host is in the same scene,
        /// so an entry describing another room cannot correct the HP of a local enemy at
        /// the same coordinates.
        /// </summary>
        /// <param name="packet">Snapshot batch.</param>
        /// <param name="sender">Host peer that produced the snapshot.</param>
        public void ApplyRemoteSnapshot(EnemySnapshotPacket packet, NetworkPeerId sender)
        {
            // Only the host produces authoritative snapshots. A client that sends one must
            // not be able to rewrite enemy HP or mark the host authority for another peer.
            var snapshotSession = _plugin?.SessionState;
            if (snapshotSession?.IsHost == true) return;
            if (snapshotSession?.RemotePeerId.HasValue == true &&
                sender != snapshotSession.RemotePeerId.Value)
            {
                return;
            }

            if (_plugin?.SessionState?.IsHost == true) return;
            if (packet.Entries == null) return;
            SyncDiagnostics.SnapshotsReceived++;

            bool sameScene = IsSenderInLocalScene(sender);
            EnsureEnemyIndex();
            int count = Math.Min(packet.Count, packet.Entries.Length);
            for (int i = 0; i < count; i++)
            {
                var entry = packet.Entries[i];
                var target = FindEnemy(
                    entry.EnemyKey,
                    entry.PositionX,
                    entry.PositionY,
                    allowProximity: !entry.IsDead && sameScene);

                // A dead boss may belong to a scene this peer has not loaded yet. Cache the
                // death and apply it when that scene finishes loading; the snapshot itself
                // is only sent once per session, so dropping it here loses the kill forever.
                if (target == null)
                {
                    if (entry.IsDead)
                        CachePendingDeadEnemy(entry, packet.Header.Timestamp);
                    else if (_service.TryAcceptSnapshot(entry.EnemyKey, entry.Hp, entry.IsDead, packet.Header.Timestamp))
                    {
                        RemovePendingDeadEnemy(entry.EnemyKey);
                        _unloadedEnemyDamage.Forget(entry.EnemyKey);
                    }
                    continue;
                }

                // A fresh snapshot for the loaded object supersedes a cached death (for
                // example a boss-rush encounter that respawned the same boss). The local object
                // being alive again is the proof that the game respawned it under the same key.
                bool targetAlive = !target.GetIsDead();
                if (!_service.TryAcceptSnapshot(entry.EnemyKey, entry.Hp, entry.IsDead, packet.Header.Timestamp, allowRespawn: targetAlive))
                    continue;

                RemovePendingDeadEnemy(entry.EnemyKey);
                _unloadedEnemyDamage.Forget(entry.EnemyKey);
                ulong snapApplied = ApplyEnemyState(entry.EnemyKey, target, entry.Hp, entry.IsDead, authoritative: true, entryX: entry.PositionX, entryY: entry.PositionY, entryStateHash: entry.StateHash);
                if (entry.IsDead && snapApplied == 0 && target != null && !target.GetIsDead())
                {
                    // The snapshot was accepted by the service but the death did not take on
                    // the object. Cache it again so the pending pump retries when it is ready.
                    CachePendingDeadEnemy(entry, packet.Header.Timestamp);
                }
            }

            if (_pendingDeadEnemies.Count > 0)
                _pendingDeadRetryAt = Math.Min(_pendingDeadRetryAt, Time.unscaledTime + 0.25f);
        }

        #endregion

        #region Helpers

        private bool SendBuffer(byte[] buffer, int length, bool requireReliableCapacity = false,
            NetworkPeerId? target = null)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || _plugin?.SessionState?.IsConnected != true) return false;

            // A full reliable window silently refuses new packets. Avoid entering that state
            // for snapshots so the batch is retried instead of being marked as sent.
            if (requireReliableCapacity && transport.ReliableBacklogCount >= NetworkLimits.SnapshotBacklogThreshold) return false;

            if (target.HasValue)
                return transport.Send(target.Value, buffer, 0, length, DeliveryMethod.ReliableOrdered, WorldChannel);

            // Since protocol v11 SendToAll reports acceptance: false means at least one peer
            // refused (or nobody is connected). Propagate the real result so the caller keeps
            // the batch and retries, instead of suppressing those enemies until the periodic
            // reconcile. Retrying after a partial multi-peer refusal only duplicates entries
            // to the peers that already accepted, which is idempotent for snapshots.
            return transport.SendToAll(buffer, 0, length, DeliveryMethod.ReliableOrdered, WorldChannel);
        }

        /// <summary>
        /// Drops every scene-scoped world lookup cache. Called on scene changes and when a
        /// new session starts; both invalidate transform keys and object references.
        /// </summary>
        private void ClearWorldObjectCaches()
        {
            WorldObjectKey.ClearCache();

            _breakableIndex.Clear();
            _gateIndex.Clear();
            _worldIndexScene = string.Empty;
            _worldIndexSceneHandle = -1;
            _worldIndexDirty = true;

            _pickupCache = null;
            _pickupCacheScene = string.Empty;
            _pickupCacheSceneHandle = -1;
            _pickupCacheExpiresAt = 0f;
            _pickupCacheDirty = true;
        }

        private void DetectSceneChange()
        {
            var activeScene = SceneManager.GetActiveScene();
            string scene = activeScene.name;
            int sceneHandle = activeScene.handle;
            if (string.Equals(scene, _sceneName, StringComparison.Ordinal) &&
                sceneHandle == _sceneHandle)
            {
                return;
            }

            bool reloadedSameScene = _sceneHandle != -1 &&
                string.Equals(scene, _sceneName, StringComparison.Ordinal);
            if (reloadedSameScene) DiscardDeferredClaims();
            _sceneName = scene;
            _sceneHandle = sceneHandle;
            _keyCache = new ConditionalWeakTable<HealthManager, KeyHolder>();
            _lastSnapshot.Clear();
            _remoteEnemyPositions.Clear();
            _bossStateMismatch.Clear();
            _bossSyncTargetCache.Clear();
            _mainBossFsmCache.Clear();
            _recentLocalBossEvents.Clear();
            _enemyIndex.Clear();
            _enemyIndexDirty = true;
            ClearWorldObjectCaches();
            ClearDropSuppressionOnSceneChange();
            ClearBattleSceneSyncState();
            ClearBossPhaseSyncState();
            // The room instance is new: the game respawns cosmetic destructibles here, so the
            // previous room's cosmetic history must not be replayed into it.
            ClearCosmeticHistory();
            _service.Reset();
            ScheduleCosmeticCatchUp(1.0f);
            if (_plugin?.SessionState?.IsConnected == true)
                _plugin.VitalsSync?.OnPickupSceneLoaded();

            // WorldEvent records are permanent (breakables/gates survive scene loads), so
            // they intentionally survive a scene change and remain available for late-join
            // catch-up. The same is true for bosses: they do not respawn when their room is
            // reloaded, so only ordinary-enemy deaths are dropped here.
            int dropped = _deadRegistry.DropRespawnable();
            if (dropped > 0)
            {
                SilksongCoopPlugin.LogInfo(
                    $"[EnemySync] Scene changed; dropped {dropped} respawnable death record(s), kept {_deadRegistry.Count} boss record(s)");
            }

            // The scene lookup indexes are stale; the pending persistent-state cache is
            // retried once the new scene has finished loading.
            _boolItems = null;
            _intItems = null;
            _suspendedPlatforms = null;
            _persistentIndexScene = string.Empty;
            if (_pendingPersistentStates.Count > 0)
            {
                _pendingPersistentRetryAt = Math.Min(_pendingPersistentRetryAt, Time.unscaledTime + 0.25f);
            }
            if (_pendingWorldEvents.Count > 0)
            {
                _pendingWorldRetryAt = Math.Min(_pendingWorldRetryAt, Time.unscaledTime + 0.25f);
            }
            if (_pendingCosmeticEvents.Count > 0)
            {
                _pendingCosmeticRetryAt = Math.Min(_pendingCosmeticRetryAt, Time.unscaledTime + 0.25f);
            }
            if (_pendingDeadEnemies.Count > 0)
            {
                _pendingDeadRetryAt = Math.Min(_pendingDeadRetryAt, Time.unscaledTime + 0.25f);
            }
        }

        /// <summary>
        /// Caches a dead snapshot entry until its scene is loaded. The snapshot is sent once
        /// per session, so an entry dropped while the boss room is unloaded would otherwise
        /// leave the boss alive on the late joiner's screen forever.
        /// </summary>
        private void CachePendingDeadEnemy(
            EnemySnapshotEntry entry,
            uint timestamp,
            short damage = 0,
            bool fromRemoteClaim = false)
        {
            if (entry.EnemyKey == 0) return;

            if (!_pendingDeadEnemies.ContainsKey(entry.EnemyKey))
            {
                while (_pendingDeadEnemies.Count >= MaxPendingDeadEnemies &&
                       _pendingDeadOrder.Count > 0)
                {
                    ulong oldest = _pendingDeadOrder.First!.Value;
                    _pendingDeadOrder.RemoveFirst();
                    if (_pendingDeadEnemies.Remove(oldest)) break;
                }

                _pendingDeadOrder.AddLast(entry.EnemyKey);
            }

            if (!_pendingDeadEnemies.TryGetValue(entry.EnemyKey, out var existing) ||
                unchecked((int)(timestamp - existing.Timestamp)) > 0)
            {
                _pendingDeadEnemies[entry.EnemyKey] = new PendingDeadEnemy
                {
                    Entry = entry,
                    Timestamp = timestamp,
                    Damage = damage,
                    FromRemoteClaim = fromRemoteClaim
                };
            }

            _pendingDeadRetryAt = Math.Min(_pendingDeadRetryAt, Time.unscaledTime + 0.25f);
        }

        private void RemovePendingDeadEnemy(ulong key)
        {
            if (_pendingDeadEnemies.Remove(key)) _pendingDeadOrder.Remove(key);
        }

        private void DiscardDeferredClaims()
        {
            _unloadedEnemyDamage.ClearEncounters();
            List<ulong>? claims = null;
            foreach (var pair in _pendingDeadEnemies)
                if (pair.Value.FromRemoteClaim)
                    (claims ??= new List<ulong>()).Add(pair.Key);
            if (claims != null)
                foreach (ulong key in claims) RemovePendingDeadEnemy(key);
        }

        /// <summary>
        /// Gets the accumulated damage for an unloaded enemy (diagnostics/tests).
        /// </summary>
        public int GetUnloadedEnemyDamage(ulong enemyKey)
        {
            return _unloadedEnemyDamage.GetDamage(enemyKey, NetworkClock.NowMs);
        }

        /// <summary>
        /// Clears accumulated damage for an unloaded enemy (diagnostics/tests).
        /// </summary>
        public void ClearUnloadedEnemyDamage(ulong enemyKey)
        {
            _unloadedEnemyDamage.Forget(enemyKey);
        }

        private void PumpPendingDeadEnemies()
        {
            if (_pendingDeadEnemies.Count == 0) return;
            if (Time.unscaledTime < _pendingDeadRetryAt) return;

            List<ulong>? resolved = null;
            List<(ulong Key, PendingDeadEnemy Pending)>? retried = null;
            foreach (var pair in _pendingDeadEnemies)
            {
                var pending = pair.Value;
                // The live damage ledger expires its proofs after 60 s. A deferred claim
                // carries the damage it was proven with when it was cached, so a host that
                // reaches the boss room late still honours a legitimate kill instead of
                // dropping it (which left the boss alive for the host).
                int ledgerDamage = _unloadedEnemyDamage.GetDamage(pending.Entry.EnemyKey, NetworkClock.NowMs);
                int provenDamage = Math.Max(ledgerDamage, (int)pending.Damage);
                if (pending.FromRemoteClaim && _plugin?.SessionState?.IsHost == true &&
                    provenDamage <= 0)
                {
                    (resolved ??= new List<ulong>()).Add(pair.Key);
                    continue;
                }
                // Pending deaths belong to a specific enemy in a scene that was not loaded
                // when the packet arrived. Only an exact key match may apply them; the
                // proximity fallback could otherwise kill an unrelated enemy in the scene
                // the player has since entered.
                var target = FindEnemy(
                    pending.Entry.EnemyKey,
                    pending.Entry.PositionX,
                    pending.Entry.PositionY,
                    allowProximity: false);
                if (target == null) continue;

                // Defense in depth for claims cached by older code paths: the host will
                // not apply a deferred client death that carries no damage proof, nor one
                // whose damage is insufficient to kill the enemy as it is loaded now.
                if (_plugin?.SessionState?.IsHost == true &&
                    pending.FromRemoteClaim)
                {
                    int totalDamage = provenDamage;
                    bool reject = totalDamage <= 0;
                    if (!reject && target != null)
                    {
                        int currentHp = target.hp;
                        if (currentHp > 0 && totalDamage < currentHp)
                            reject = true;
                    }
                    if (reject)
                    {
                        SilksongCoopPlugin.LogWarn(
                            $"[EnemySync] Dropped deferred death claim for {pending.Entry.EnemyKey}: insufficient damage");
                        (resolved ??= new List<ulong>()).Add(pair.Key);
                        continue;
                    }
                }

                bool accepted = _service.TryAcceptSnapshot(
                        pending.Entry.EnemyKey,
                        pending.Entry.Hp,
                        pending.Entry.IsDead,
                        pending.Timestamp);
                bool needsDeath = pending.Entry.IsDead && target != null && !target.GetIsDead();
                ulong applied = 0;
                if (accepted || needsDeath)
                {
                    applied = ApplyEnemyState(pending.Entry.EnemyKey, target!, pending.Entry.Hp, pending.Entry.IsDead, authoritative: true);
                }
                if (needsDeath && applied == 0)
                {
                    // The object is not ready to die yet: keep the claim and retry shortly
                    // instead of consuming it and leaving the boss alive forever. Bound the
                    // retries so an enemy that can never die through Die() (special-death
                    // script, dead hero guard) is not re-polled every 0.25 s for the session.
                    pending.DeathAttempts++;
                    if (pending.DeathAttempts <= 40)
                    {
                        // Written back after the loop: assigning into the dictionary while
                        // enumerating it throws InvalidOperationException on some runtimes.
                        (retried ??= new List<(ulong, PendingDeadEnemy)>()).Add((pair.Key, pending));
                        continue;
                    }
                    SilksongCoopPlugin.LogWarn(
                        $"[EnemySync] Giving up deferred death for {pending.Entry.EnemyKey} after {pending.DeathAttempts} attempts");
                }
                if (pending.Entry.IsDead && accepted)
                {
                    SilksongCoopPlugin.LogInfo(
                        $"[EnemySync] Applied deferred death for {pending.Entry.EnemyKey} (appliedKey={applied})");
                }

                (resolved ??= new List<ulong>()).Add(pair.Key);
            }

            if (retried != null)
            {
                for (int i = 0; i < retried.Count; i++)
                {
                    if (_pendingDeadEnemies.ContainsKey(retried[i].Key))
                        _pendingDeadEnemies[retried[i].Key] = retried[i].Pending;
                }
            }

            if (resolved != null)
            {
                for (int i = 0; i < resolved.Count; i++)
                {
                    ulong resolvedKey = resolved[i];
                    RemovePendingDeadEnemy(resolvedKey);
                    _unloadedEnemyDamage.Forget(resolvedKey);
                }
            }

            _pendingDeadRetryAt = Time.unscaledTime +
                (_pendingDeadEnemies.Count == 0 ? 5f : 0.25f);
        }

        /// <summary>
        /// Detects the end of a repeatable boss sequence and drops the death records and
        /// per-enemy state that belonged to that attempt. Without this, the next attempt
        /// reused the same keys, sent both an alive snapshot and the old death, and the
        /// client killed the freshly spawned boss immediately.
        /// </summary>
        private void TrackBossSequenceTransition()
        {
            bool inSequence = IsInBossSequence();
            if (inSequence == _wasInBossSequence) return;
            _wasInBossSequence = inSequence;

            if (inSequence) return;

            DiscardDeferredClaims();
            var droppedKeys = _deadRegistry.DropSequenceBosses();
            if (droppedKeys.Count == 0) return;

            for (int i = 0; i < droppedKeys.Count; i++)
            {
                ulong key = droppedKeys[i];
                _service.Forget(key);
                _lastSnapshot.Remove(key);
                RemovePendingDeadEnemy(key);
                _unloadedEnemyDamage.Forget(key);
            }

            // The next periodic snapshot must resend the bosses that remain dead for the
            // save; the cleared sequence bosses are now alive again.
            _forceSnapshotReconcile = true;

            SilksongCoopPlugin.LogInfo(
                $"[EnemySync] Boss sequence ended; cleared {droppedKeys.Count} repeatable boss death record(s)");
        }

        /// <summary>
        /// Классифицирует смерть для DeadEnemyRegistry. Кроме явных боссов
        /// BossSceneController и boss sequence, боссом считается эвристический
        /// boss-like HealthManager: иначе босс в обычной сцене (например, Bell Beast)
        /// терял запись при смене сцены и не доезжал до позднего гостя через снапшот.
        /// Сцена/FSM всё равно опирается на PlayerData-флаг победы (BossProgress),
        /// поэтому это лишь дополнительный путь catch-up.
        /// </summary>
        private static void ClassifyDeathRecord(HealthManager target, HealthManager? source,
            out bool isBoss, out bool isSequenceBoss)
        {
            bool sceneBoss = IsBossSceneBoss(target) || (source != null && IsBossSceneBoss(source));
            isSequenceBoss = !sceneBoss && IsInBossSequence();
            // ignorePersistence means the game itself does not save this death: the enemy
            // respawns (BattleWave sets it for every arena wave enemy). Keeping such a kill in
            // the death registry made the host keep replaying "dead" after the respawn and
            // killed the freshly spawned enemy on the guest.
            bool bossLike = !sceneBoss && !isSequenceBoss && IsBossLikeHeuristic(target) && !IgnoresPersistence(target);
            isBoss = sceneBoss || isSequenceBoss || bossLike;
        }

        /// <summary>Whether the game respawns this enemy because its death is not persisted.</summary>
        private static bool IgnoresPersistence(HealthManager healthManager)
        {
            try
            {
                ResolveBossFlagRefs();
                return _ignorePersistenceRef != null && _ignorePersistenceRef(healthManager);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Whether this enemy is a boss that does not respawn with its scene. BossSceneController
        /// covers scripted boss rooms; a boss sequence covers Godhome-style fights where every
        /// active enemy belongs to the run.
        /// </summary>
        private static bool IsBoss(HealthManager healthManager)
            => IsBossSceneBoss(healthManager) || IsInBossSequence();

        /// <summary>
        /// Boss-state sync / FSM relay target: the exact <see cref="IsBoss"/> markers plus a
        /// deterministic prefab heuristic (initial HP >= 150 and either a large main FSM,
        /// <c>bigEnemyDeath</c> or <c>ignorePersistence</c>). Uses the prefab's initial HP, not
        /// the current one, so host and client classify the same boss identically mid-fight.
        /// Result is cached per HealthManager instance.
        /// </summary>
        private static bool IsBossSyncTarget(HealthManager healthManager)
        {
            if (healthManager == null) return false;
            if (IsBoss(healthManager)) return true;

            try
            {
                int id = healthManager.GetInstanceID();
                if (_bossSyncTargetCache.TryGetValue(id, out bool cached)) return cached;
                bool result = IsBossLikeHeuristic(healthManager);
                _bossSyncTargetCache[id] = result;
                return result;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBossLikeHeuristic(HealthManager healthManager)
        {
            ResolveBossFlagRefs();

            int initHp;
            try { initHp = GetInitHp(healthManager); }
            catch { return false; }
            if (initHp < BossSyncMinInitHp) return false;

            try
            {
                var mainFsm = SelectMainBossFsm(healthManager);
                if (mainFsm != null && mainFsm.FsmStates != null && mainFsm.FsmStates.Length >= BossSyncMinFsmStates)
                    return true;
            }
            catch { }

            try
            {
                if (_bigEnemyDeathRef != null && _bigEnemyDeathRef(healthManager)) return true;
            }
            catch { }

            try
            {
                if (_ignorePersistenceRef != null && _ignorePersistenceRef(healthManager)) return true;
            }
            catch { }

            return false;
        }

        private static void ResolveBossFlagRefs()
        {
            if (_bossFlagRefsResolved) return;
            _bossFlagRefsResolved = true;
            try { _bigEnemyDeathRef = AccessTools.FieldRefAccess<HealthManager, bool>("bigEnemyDeath"); }
            catch { _bigEnemyDeathRef = null; }
            try { _ignorePersistenceRef = AccessTools.FieldRefAccess<HealthManager, bool>("ignorePersistence"); }
            catch { _ignorePersistenceRef = null; }
        }

        /// <summary>
        /// A boss owned by the scripted boss room. These persist for the whole save.
        /// </summary>
        private static bool IsBossSceneBoss(HealthManager healthManager)
        {
            if (healthManager == null) return false;

            try
            {
                var controller = BossSceneController.Instance;
                if (controller != null)
                {
                    var bosses = controller.bosses;
                    if (bosses != null)
                    {
                        for (int i = 0; i < bosses.Length; i++)
                        {
                            if (bosses[i] == healthManager)
                                return true;
                        }
                    }

                    var lookup = controller.BossHealthLookup;
                    if (lookup != null && lookup.ContainsKey(healthManager))
                        return true;
                }
            }
            catch (Exception ex)
            {
                if (!_bossProbeWarningLogged)
                {
                    _bossProbeWarningLogged = true;
                    SilksongCoopPlugin.LogWarn(
                        $"[EnemySync] Boss detection failed ({ex.Message}); the death will be treated as a regular enemy");
                }
            }

            return false;
        }

        /// <summary>
        /// Whether a repeatable boss sequence is running. Such bosses reuse their hierarchy
        /// keys between attempts and must not keep a death record after the sequence ends.
        /// </summary>
        private static bool IsInBossSequence()
        {
            try
            {
                return BossSequenceController.IsInSequence;
            }
            catch
            {
                return false;
            }
        }

        private static bool MatchesHierarchy(KeyHolder holder, Transform transform)
        {
            // References, sibling indices and the scene handle are allocation-free.
            // Ancestor/name changes are caught by the 30s key-cache refresh.
            if (holder.Chain.Length == 0 ||
                holder.SceneHandle != transform.gameObject.scene.handle)
            {
                return false;
            }

            int index = 0;
            for (var current = transform; current != null; current = current.parent)
            {
                if (index >= holder.Chain.Length ||
                    holder.Chain[index] != current ||
                    holder.SiblingIndices[index] != current.GetSiblingIndex())
                {
                    return false;
                }
                index++;
            }

            return index == holder.Chain.Length;
        }

        private void RefreshKeyCacheIfNeeded()
        {
            if (Time.unscaledTime < _nextKeyCacheRefreshAt) return;

            _nextKeyCacheRefreshAt = Time.unscaledTime + 30f;
            _keyCache = new ConditionalWeakTable<HealthManager, KeyHolder>();
            // The hierarchy fingerprint intentionally skips names, so drop the shared key
            // cache here to keep the periodic full recompute able to catch ancestor renames.
            WorldObjectKey.ClearCache();
            _enemyIndexDirty = true;
        }

        private ulong GetKey(HealthManager healthManager)
        {
            if (healthManager == null) return 0;

            var transform = healthManager.transform;
            if (_keyCache.TryGetValue(healthManager, out var holder))
            {
                if (MatchesHierarchy(holder, transform))
                {
                    return holder.Key;
                }

                // The object or one of its ancestors was pooled/reparented/renamed.
                _keyCache.Remove(healthManager);
            }

            ulong key = WorldObjectKey.Compute(transform);
            if (key == 0) return 0;

            CacheKey(healthManager, transform, key);
            return key;
        }

        private ulong GetFreshKey(HealthManager healthManager)
        {
            if (healthManager == null) return 0;

            var transform = healthManager.transform;
            ulong key = WorldObjectKey.ComputeFresh(transform);
            if (key == 0) return 0;

            _keyCache.Remove(healthManager);
            CacheKey(healthManager, transform, key);
            return key;
        }

        private void CacheKey(HealthManager healthManager, Transform transform, ulong key)
        {
            var chain = new List<Transform>();
            var siblings = new List<int>();
            for (var current = transform; current != null; current = current.parent)
            {
                chain.Add(current);
                siblings.Add(current.GetSiblingIndex());
            }

            _keyCache.Add(healthManager, new KeyHolder
            {
                Key = key,
                Chain = chain.ToArray(),
                SiblingIndices = siblings.ToArray(),
                SceneHandle = transform.gameObject.scene.handle
            });
        }

        /// <summary>
        /// True when the remote peer is known to be in the local scene. The clone spawner
        /// tracks this from transform packets and explicit scene-transition packets; an
        /// unknown/absent state is treated as "not in this scene" so the safe exact-key
        /// path is used.
        /// </summary>
        private bool IsSenderInLocalScene(NetworkPeerId sender)
        {
            try
            {
                return _plugin?.CloneSpawner?.IsRemoteInSameScene(sender) == true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Scene presence check failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Logs a dropped position-based match at most once every five seconds. A busy fight
        /// can hit this path many times per second, and an unthrottled warning would both
        /// flood BepInEx's log and hide the first, most useful occurrence.
        /// </summary>
        private void LogAmbiguousMatch(string detail)
        {
            if (Time.unscaledTime < _nextAmbiguousMatchLogAt)
            {
                _suppressedAmbiguousMatchLogs++;
                return;
            }

            int suppressed = _suppressedAmbiguousMatchLogs;
            _suppressedAmbiguousMatchLogs = 0;
            _nextAmbiguousMatchLogAt = Time.unscaledTime + 5f;

            string suffix = suppressed > 0 ? $" ({suppressed} similar match(es) suppressed)" : string.Empty;
            SilksongCoopPlugin.LogWarn(
                $"[EnemySync] Proximity match skipped: {detail}; falling back to the exact key only{suffix}");
        }

        private HealthManager? FindEnemy(ulong key, float x, float y, bool allowProximity = true)
        {
            EnsureEnemyIndex();
            if (_enemyIndex.TryGetValue(key, out var indexed))
            {
                if (indexed == null || !indexed.gameObject.activeInHierarchy)
                {
                    _enemyIndex.Remove(key);
                }
                else
                {
                    // An active object is not enough: it may have been reparented/reused.
                    // Only return it if its current key still matches the requested key.
                    ulong currentKey = GetKey(indexed);
                    if (currentKey == key)
                    {
                        return indexed;
                    }

                    _enemyIndex.Remove(key);
                    if (currentKey != 0) _enemyIndex[currentKey] = indexed;
                }
            }

            HealthManager? nearest = null;
            const float radiusSq = 2.5f * 2.5f;
            float nearestSq = radiusSq;
            int nearby = 0;

            try
            {
                foreach (var hm in HealthManager.EnumerateActiveEnemies())
                {
                    if (hm == null) continue;

                    if (GetKey(hm) == key)
                    {
                        _enemyIndex[key] = hm;
                        return hm;
                    }

                    if (!allowProximity) continue;
                    if (hm.GetIsDead()) continue;
                    if (float.IsNaN(x) || float.IsNaN(y)) continue;

                    float dx = hm.transform.position.x - x;
                    float dy = hm.transform.position.y - y;
                    float distanceSq = dx * dx + dy * dy;
                    if (distanceSq > radiusSq) continue;

                    nearby++;
                    if (distanceSq < nearestSq)
                    {
                        nearestSq = distanceSq;
                        nearest = hm;
                    }
                }
            }
            catch (Exception ex)
            {
                if (Time.unscaledTime >= _nextEnemyLookupFailureLogAt)
                {
                    _nextEnemyLookupFailureLogAt = Time.unscaledTime + 5f;
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Enemy lookup failed: {ex.Message}");
                }
            }

            // Never guess between two enemies in the same radius: applying a hit to the
            // wrong one is worse than dropping a fallback match, and the host snapshot
            // still corrects real drift later.
            if (nearby > 1)
            {
                LogAmbiguousMatch($"Enemy: {nearby} live candidates within 2.5 units");
                return null;
            }

            return nearby == 1 ? nearest : null;
        }

        private static int GetInitHp(HealthManager healthManager)
        {
            if (!_initHpResolved)
            {
                _initHpResolved = true;
                try
                {
                    _initHpRef = AccessTools.FieldRefAccess<HealthManager, int>("initHp");
                }
                catch
                {
                    _initHpRef = null;
                }
            }

            if (_initHpRef != null)
            {
                try
                {
                    int value = _initHpRef(healthManager);
                    if (value > 0) return value;
                }
                catch
                {
                    // Fall back to the current HP below.
                }
            }

            return Math.Max(1, healthManager.hp);
        }

        #endregion
    }
}
