using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>State carried between a drop-spawn prefix and its postfix (Harmony __state).</summary>
    public struct DropHookState
    {
        public bool Capture;
        public bool IsItem;
        public int PrefabKind;
        public HashSet<int>? BeforeIds;
    }

    /// <summary>
    /// Replicates the drops an enemy emits on death so both peers see the same pickups at the
    /// same places. Both peers simulate the same death, but each flings its own random drops.
    ///
    /// The peer that observed the death locally (the "source") lets its game emit the drops
    /// normally, captures the spawned currency/item objects and broadcasts their list. The
    /// partner, whose copy of the enemy died from the synced death, suppresses its own random
    /// drops and spawns replicas of the source's list instead.
    ///
    /// The drop action is usually invoked synchronously inside Die(), but corpse-based
    /// enemies fire it from Corpse.Begin a frame or two later. The capture lives per enemy
    /// until the drops have been emitted (or a short armed window expires).
    /// </summary>
    public partial class EnemySyncController
    {
        #region Enemy drop replication

        private const int MaxQueuedDropEntries = 512;
        private const float DropCaptureArmSeconds = 3f;
        private const float DropCaptureIdleSeconds = 0.15f;
        private const float DropQueueTtlSeconds = 5f;
        private const float RemoteSuppressSeconds = 8f;
        private const float PendingDropClaimTtlSeconds = 15f;
        private const int MaxPendingDropClaims = 512;

        /// <summary>
        /// Enemy-drop pickups the partner already collected before this peer spawned (or
        /// even received) the matching replica. Keyed by the stable drop key.
        /// </summary>
        private readonly Dictionary<ulong, float> _pendingDropClaims = new Dictionary<ulong, float>();
        private readonly Queue<ulong> _pendingDropClaimOrder = new Queue<ulong>();

        private sealed class LocalDropCapture
        {
            public HealthManager Owner = null!;
            public ulong Key;
            public string Scene = string.Empty;
            public float ArmedAt;
            public bool Received;
            public bool HasPotentialDrops;
            public bool Overflow;
            public readonly List<EnemyDropEntry> Entries = new List<EnemyDropEntry>(8);
        }

        /// <summary>Drop capture per locally-dying enemy (several can die in one frame).</summary>
        private static readonly Dictionary<HealthManager, LocalDropCapture> _localDropCaptures =
            new Dictionary<HealthManager, LocalDropCapture>();

        /// <summary>Deaths applied from a partner's death: the local copy must not emit drops.</summary>
        private static readonly Dictionary<HealthManager, float> _remoteDropSuppressUntil =
            new Dictionary<HealthManager, float>();

        /// <summary>Per-enemy death role: 0 = local source (rolls own drops), 1 = remote replica.</summary>
        private static readonly Dictionary<ulong, byte> _dropDeathRoles = new Dictionary<ulong, byte>();

        private static int _remoteDropApplyDepth;

        private readonly Dictionary<NetworkPeerId, Queue<(EnemyDropSyncPacket Packet, float QueuedAt)>> _pendingRemoteDrops =
            new Dictionary<NetworkPeerId, Queue<(EnemyDropSyncPacket Packet, float QueuedAt)>>();
        private readonly List<NetworkPeerId> _pendingRemoteDropPeers = new List<NetworkPeerId>();
        private float _dropReconcileAt;

        #region Capture (local death)

        /// <summary>
        /// Called from the Die prefix for a local death (non-remote): registers the enemy as
        /// the drop source and arms a capture so the drop-spawn postfixes collect what this
        /// death emits.
        /// </summary>
        public void OnLocalEnemyDrops(HealthManager healthManager)
        {
            try
            {
                if (healthManager == null) return;
                var target = healthManager.SendDamageTo ?? healthManager;
                if (IsSuppressedByRemoteDrops(healthManager) || IsSuppressedByRemoteDrops(target))
                {
                    // This death is a replica of the partner's kill: its drop list is replayed
                    // from the packet, the local random drops stay suppressed. Drop any stale
                    // capture left by an earlier non-lethal/aborted Die call on this instance.
                    _localDropCaptures.Remove(healthManager);
                    return;
                }
                if (_plugin?.SessionState?.IsConnected != true)
                {
                    _localDropCaptures.Remove(healthManager);
                    return;
                }

                ulong key;
                try { key = GetFreshKey(target); }
                catch { key = 0; }
                string scene;
                try { scene = SceneManager.GetActiveScene().name ?? string.Empty; }
                catch { scene = string.Empty; }

                var capture = new LocalDropCapture
                {
                    Owner = healthManager,
                    Key = key,
                    Scene = scene,
                    ArmedAt = Time.unscaledTime
                };
                try { capture.HasPotentialDrops = CountDefaultCurrencyDrops(target) > 0; } catch { capture.HasPotentialDrops = false; }
                _localDropCaptures[healthManager] = capture;
                if (key != 0) _dropDeathRoles[key] = 0;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] OnLocalEnemyDrops failed: {ex.Message}");
            }
        }

        /// <summary>
        /// SpawnCurrency prefix. Returns false to skip the local spawn when this death comes
        /// from the partner (its drop list provides the pickups). When a local death is being
        /// captured, snapshots the existing currency objects so the postfix can identify
        /// exactly what the call spawned.
        /// </summary>
        public bool BeginCurrencyDropSpawn(HealthManager hm, out DropHookState state)
        {
            state = default;
            try
            {
                if (hm == null) return true;
                if (_plugin?.SessionState?.IsConnected != true) return true;

                // Suppression must win over a stale capture: a remote death must never be
                // captured and broadcast back as a second drop list.
                if (IsSuppressedDeath(hm))
                {
                    _localDropCaptures.Remove(hm);
                    SyncDiagnostics.DropReplicasSuppressed++;
                    return false;
                }

                if (_localDropCaptures.TryGetValue(hm, out var capture))
                {
                    if (capture.Overflow) return true;
                    state.Capture = true;
                    state.IsItem = false;
                    state.BeforeIds = SnapshotCurrencyIds();
                    return true;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] BeginCurrencyDropSpawn failed: {ex.Message}");
            }
            return true;
        }

        /// <summary>SpawnCurrency postfix: collects the newly spawned currency objects.</summary>
        public void FinishCurrencyDropSpawn(HealthManager hm, DropHookState state)
        {
            try
            {
                if (!state.Capture || state.BeforeIds == null) return;
                if (!_localDropCaptures.TryGetValue(hm, out var capture)) return;

                var pickups = UnityEngine.Object.FindObjectsByType<CurrencyObjectBase>(FindObjectsSortMode.None);
                for (int i = 0; i < pickups.Length; i++)
                {
                    var pickup = pickups[i];
                    if (pickup == null || !pickup.gameObject.activeInHierarchy) continue;
                    if (state.BeforeIds.Contains(pickup.GetInstanceID())) continue;
                    if (!IsReplaceableDrop(pickup.gameObject)) continue;

                    if (!TryClassifyCurrencyDrop(pickup, out EnemyDropKind kind)) continue;
                    Vector2 velocity = Vector2.zero;
                    var rb = pickup.GetComponent<Rigidbody2D>();
                    if (rb != null) velocity = rb.linearVelocity;
                    int index = AddCapturedDrop(capture, kind, pickup.transform.position, velocity, false, null);
                    if (index >= 0)
                    {
                        var entry = capture.Entries[index];
                        ulong dropKey = ComputeDropKey(capture.Scene, capture.Key, index, kind, entry.PositionX, entry.PositionY);
                        DropKeyMarker.Bind(pickup.gameObject, dropKey, capture.Key, index, false);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] FinishCurrencyDropSpawn failed: {ex.Message}");
            }
        }

        /// <summary>
        /// SpawnItemDrop prefix. Returns false to skip the local spawn when this death comes
        /// from the partner; snapshots existing item pickups when capturing a local death.
        /// </summary>
        public bool BeginItemDropSpawn(HealthManager hm, CollectableItemPickup? prefab, out DropHookState state)
        {
            state = default;
            try
            {
                if (hm == null) return true;
                if (_plugin?.SessionState?.IsConnected != true) return true;

                if (IsSuppressedDeath(hm))
                {
                    _localDropCaptures.Remove(hm);
                    SyncDiagnostics.DropReplicasSuppressed++;
                    return false;
                }

                if (_localDropCaptures.TryGetValue(hm, out var capture))
                {
                    if (capture.Overflow) return true;
                    state.Capture = true;
                    state.IsItem = true;
                    EnemyDropKind kind = EnemyDropKind.ItemInstant;
                    if (prefab != null && ReferenceEquals(prefab, GlobalSettings.Gameplay.CollectableItemPickupMeatPrefab))
                        kind = EnemyDropKind.ItemMeat;
                    state.PrefabKind = (int)kind;
                    state.BeforeIds = SnapshotItemPickupIds();
                    return true;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] BeginItemDropSpawn failed: {ex.Message}");
            }
            return true;
        }

        /// <summary>SpawnItemDrop postfix: collects the newly spawned item pickups.</summary>
        public void FinishItemDropSpawn(HealthManager hm, DropHookState state)
        {
            try
            {
                if (!state.Capture || state.BeforeIds == null) return;
                if (!_localDropCaptures.TryGetValue(hm, out var capture)) return;

                var pickups = UnityEngine.Object.FindObjectsByType<CollectableItemPickup>(FindObjectsSortMode.None);
                for (int i = 0; i < pickups.Length; i++)
                {
                    var pickup = pickups[i];
                    if (pickup == null || !pickup.gameObject.activeInHierarchy) continue;
                    if (state.BeforeIds.Contains(pickup.GetInstanceID())) continue;

                    var item = pickup.Item;
                    if (item == null) continue;
                    Vector2 velocity = Vector2.zero;
                    var rb = pickup.GetComponent<Rigidbody2D>();
                    if (rb != null) velocity = rb.linearVelocity;

                    var kind = (EnemyDropKind)state.PrefabKind;
                    int index = AddCapturedDrop(capture, kind, pickup.transform.position, velocity, true, item.name);
                    if (index >= 0)
                    {
                        var entry = capture.Entries[index];
                        ulong dropKey = ComputeDropKey(capture.Scene, capture.Key, index, kind, entry.PositionX, entry.PositionY);
                        DropKeyMarker.Bind(pickup.gameObject, dropKey, capture.Key, index, true);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] FinishItemDropSpawn failed: {ex.Message}");
            }
        }

        private static int AddCapturedDrop(LocalDropCapture capture, EnemyDropKind kind, Vector3 position, Vector2 velocity,
            bool isItem, string? itemName)
        {
            if (capture == null || capture.Overflow) return -1;
            if (capture.Entries.Count >= EnemyDropSyncPacket.MaxEntries)
            {
                capture.Overflow = true;
                SyncDiagnostics.DropCaptureFailed++;
                return -1;
            }

            capture.Entries.Add(new EnemyDropEntry
            {
                Kind = kind,
                PositionX = position.x,
                PositionY = position.y,
                VelocityX = velocity.x,
                VelocityY = velocity.y,
                ItemName = isItem ? itemName ?? string.Empty : string.Empty
            });
            capture.Received = true;
            return capture.Entries.Count - 1;
        }

        /// <summary>
        /// Deterministic pickup key of one enemy-drop entry. Both the source (which captured
        /// the local pickup at this position) and the peer (which spawns the replica at the
        /// same captured position) derive the identical key, so CurrencySync claims and
        /// CollectablePickupTaken events identify the exact matching copy even after the two
        /// physics simulations drift apart.
        /// </summary>
        internal static ulong ComputeDropKey(string? scene, ulong enemyKey, int index, EnemyDropKind kind, float x, float y)
        {
            float roundedX = Mathf.Round(x * 100f) / 100f;
            float roundedY = Mathf.Round(y * 100f) / 100f;
            string raw = string.Concat(
                "drop|", scene ?? string.Empty, "|",
                enemyKey.ToString(CultureInfo.InvariantCulture), "|",
                index.ToString(CultureInfo.InvariantCulture), "|",
                ((int)kind).ToString(CultureInfo.InvariantCulture), "|",
                roundedX.ToString("F2", CultureInfo.InvariantCulture), "|",
                roundedY.ToString("F2", CultureInfo.InvariantCulture));
            ulong hash = WorldObjectKey.HashString(raw);
            ulong key = (hash & ~(VitalsSyncService.PersistentPickupBit | DropKeyMarker.DropPickupBit)) |
                        DropKeyMarker.DropPickupBit;
            return key == DropKeyMarker.DropPickupBit ? key | 1UL : key;
        }

        private static HashSet<int> SnapshotCurrencyIds()
        {
            var ids = new HashSet<int>();
            var pickups = UnityEngine.Object.FindObjectsByType<CurrencyObjectBase>(FindObjectsSortMode.None);
            for (int i = 0; i < pickups.Length; i++)
            {
                var pickup = pickups[i];
                if (pickup != null) ids.Add(pickup.GetInstanceID());
            }
            return ids;
        }

        private static HashSet<int> SnapshotItemPickupIds()
        {
            var ids = new HashSet<int>();
            var pickups = UnityEngine.Object.FindObjectsByType<CollectableItemPickup>(FindObjectsSortMode.None);
            for (int i = 0; i < pickups.Length; i++)
            {
                var pickup = pickups[i];
                if (pickup != null) ids.Add(pickup.GetInstanceID());
            }
            return ids;
        }

        private static int CountDefaultCurrencyDrops(HealthManager hm)
        {
            int small = ReadIntField(hm, "smallGeoDrops");
            int medium = ReadIntField(hm, "mediumGeoDrops");
            int large = ReadIntField(hm, "largeGeoDrops");
            int largeSmooth = ReadIntField(hm, "largeSmoothGeoDrops");
            int shards = ReadIntField(hm, "shellShardDrops");
            return Math.Max(0, small) + Math.Max(0, medium) + Math.Max(0, large) + Math.Max(0, largeSmooth) + Math.Max(0, shards);
        }

        private static int ReadIntField(object instance, string name)
        {
            try
            {
                var field = HarmonyLib.AccessTools.Field(instance.GetType(), name);
                return field != null && field.GetValue(instance) is int value ? value : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// Publishes the drop list of each armed local death once its drops have been emitted
        /// (or after a short window when the enemy is configured to drop currency).
        /// </summary>
        private void PumpLocalDropCaptures()
        {
            if (_localDropCaptures.Count == 0) return;

            float now = Time.unscaledTime;
            List<HealthManager>? ready = null;
            foreach (var pair in _localDropCaptures)
            {
                var capture = pair.Value;
                float elapsed = now - capture.ArmedAt;
                if (elapsed < DropCaptureIdleSeconds) continue;
                if (!capture.Received && elapsed < DropCaptureArmSeconds && capture.HasPotentialDrops) continue;
                (ready ??= new List<HealthManager>()).Add(pair.Key);
            }
            if (ready == null) return;

            for (int i = 0; i < ready.Count; i++)
            {
                var hm = ready[i];
                if (!_localDropCaptures.TryGetValue(hm, out var capture)) continue;
                _localDropCaptures.Remove(hm);

                var entries = capture.Entries.Count > 0 ? capture.Entries.ToArray() : Array.Empty<EnemyDropEntry>();
                if (entries.Length == 0)
                {
                    // Nothing emitted: the partner's local copy is already silenced by the
                    // death sync (ApplyEnemyState), so there is nothing to broadcast.
                    SyncDiagnostics.Note($"[DropSync] local death emitted no drops enemy={capture.Key} scene='{capture.Scene}'");
                    continue;
                }

                SyncDiagnostics.DropBatchesSent++;
                SyncDiagnostics.Note($"[DropSync] local death drops: {entries.Length} entr{(entries.Length == 1 ? "y" : "ies")} enemy={capture.Key} scene='{capture.Scene}'");
                if (_plugin?.SessionState?.IsConnected != true) continue;
                if (string.IsNullOrEmpty(capture.Scene)) continue;

                var packet = new EnemyDropSyncPacket
                {
                    EnemyKey = capture.Key,
                    SceneName = capture.Scene,
                    Drops = entries,
                    Count = entries.Length
                };
                SendDropPacket(packet);
            }
        }

        private void SendDropPacket(EnemyDropSyncPacket packet)
        {
            packet.Header = new PacketHeader(PacketType.EnemyDropSync, WorldChannel, ++_packetSequence, NetworkClock.NowMs);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                SendBuffer(buffer, writer.Position);
            }
            catch (Exception ex)
            {
                SyncDiagnostics.DropCaptureFailed++;
                SilksongCoopPlugin.LogWarn($"[DropSync] Failed sending drop packet: {ex.Message}");
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        #endregion

        #region Classification helpers

        private static bool TryClassifyCurrencyDrop(CurrencyObjectBase pickup, out EnemyDropKind kind)
        {
            kind = EnemyDropKind.SmallGeo;
            try
            {
                var go = pickup.gameObject;
                GameObject? prefab = ResolvePoolPrefab(go);

                if (pickup is ShellShard shard)
                {
                    var mid = GlobalSettings.Gameplay.ShellShardMidPrefab;
                    if (MatchesPrefab(go, prefab, mid))
                    {
                        kind = EnemyDropKind.ShellShardMid;
                        return true;
                    }
                    int value = ReadShardValue(shard);
                    int midValue = ReadShardValueFromPrefab(mid);
                    if (midValue > 0 && value >= midValue)
                    {
                        kind = EnemyDropKind.ShellShardMid;
                        return true;
                    }
                    kind = EnemyDropKind.ShellShard;
                    return true;
                }

                if (pickup is GeoControl gc)
                {
                    if (MatchesPrefab(go, prefab, GlobalSettings.Gameplay.SmallGeoPrefab)) { kind = EnemyDropKind.SmallGeo; return true; }
                    if (MatchesPrefab(go, prefab, GlobalSettings.Gameplay.MediumGeoPrefab)) { kind = EnemyDropKind.MediumGeo; return true; }
                    if (MatchesPrefab(go, prefab, GlobalSettings.Gameplay.LargeGeoPrefab)) { kind = EnemyDropKind.LargeGeo; return true; }
                    if (MatchesPrefab(go, prefab, GlobalSettings.Gameplay.LargeSmoothGeoPrefab)) { kind = EnemyDropKind.LargeSmoothGeo; return true; }

                    object? valueRef = ReadFieldValue(gc, typeof(GeoControl), "valueReference");
                    if (valueRef != null)
                    {
                        if (ReferenceEquals(valueRef, GlobalSettings.Gameplay.SmallGeoValue)) { kind = EnemyDropKind.SmallGeo; return true; }
                        if (ReferenceEquals(valueRef, GlobalSettings.Gameplay.MediumGeoValue)) { kind = EnemyDropKind.MediumGeo; return true; }
                        if (ReferenceEquals(valueRef, GlobalSettings.Gameplay.LargeGeoValue)) { kind = EnemyDropKind.LargeGeo; return true; }
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] TryClassifyCurrencyDrop failed: {ex.Message}");
            }
            return false;
        }

        private static object? ReadFieldValue(object instance, Type type, string fieldName)
        {
            try
            {
                var field = HarmonyLib.AccessTools.Field(type, fieldName);
                return field?.GetValue(instance);
            }
            catch { return null; }
        }

        private static int ReadShardValue(ShellShard shard)
        {
            object? value = ReadFieldValue(shard, typeof(ShellShard), "value");
            return value is int intValue ? intValue : 0;
        }

        private static int ReadShardValueFromPrefab(GameObject? prefab)
        {
            if (prefab == null) return 0;
            try
            {
                var comp = prefab.GetComponent<ShellShard>();
                return comp != null ? ReadShardValue(comp) : 0;
            }
            catch { return 0; }
        }

        /// <summary>Finds the pool prefab an instance was spawned from (ObjectPool keeps the map).</summary>
        private static GameObject? ResolvePoolPrefab(GameObject instance)
        {
            try
            {
                var pool = ObjectPool.instance;
                if (pool == null) return null;
                var field = typeof(ObjectPool).GetField("pooledObjects", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field?.GetValue(pool) is Dictionary<GameObject, List<GameObject>> map)
                {
                    foreach (var pair in map)
                    {
                        if (pair.Value != null && pair.Value.Contains(instance)) return pair.Key;
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool MatchesPrefab(GameObject instance, GameObject? pooledPrefab, GameObject? expected)
        {
            if (expected == null) return false;
            if (ReferenceEquals(instance, expected)) return true;
            if (pooledPrefab != null) return ReferenceEquals(pooledPrefab, expected);
            string left = NormalizeCloneName(instance.name);
            string right = NormalizeCloneName(expected.name);
            return left.Length > 0 && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeCloneName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            string result = name!;
            int clone = result.IndexOf("(Clone)", StringComparison.Ordinal);
            if (clone >= 0) result = result.Substring(0, clone);
            return result.Trim();
        }

        /// <summary>
        /// Returns true for random death drops; persistent/placed pickups (which carry a
        /// PersistentBoolItem) must never be suppressed or replayed as random death drops.
        /// </summary>
        internal static bool IsReplaceableDrop(GameObject? spawned)
        {
            try
            {
                if (spawned == null) return false;
                return spawned.GetComponentInChildren<PersistentBoolItem>(true) == null;
            }
            catch
            {
                return true;
            }
        }

        #endregion

        #region Suppression of the local copy

        /// <summary>
        /// Called from ApplyEnemyState right before a partner-driven Die(): the local copy of
        /// this death must not emit its own random drops; the partner's list provides them.
        /// </summary>
        internal void ArmRemoteDropSuppression(HealthManager target, ulong enemyKey)
        {
            try
            {
                if (target == null) return;
                _remoteDropSuppressUntil[target] = Time.unscaledTime + RemoteSuppressSeconds;
                if (enemyKey != 0) _dropDeathRoles[enemyKey] = 1;
            }
            catch { }
        }

        private static bool IsSuppressedByRemoteDrops(HealthManager hm)
        {
            if (_remoteDropApplyDepth > 0) return true;
            float now = Time.unscaledTime;
            if (_remoteDropSuppressUntil.TryGetValue(hm, out float until))
            {
                if (until >= now) return true;
                _remoteDropSuppressUntil.Remove(hm);
            }
            return false;
        }

        private static bool IsSuppressedDeath(HealthManager hm)
        {
            if (hm == null) return false;
            if (IsSuppressedByRemoteDrops(hm)) return true;
            var target = hm.SendDamageTo;
            return target != null && !ReferenceEquals(target, hm) && IsSuppressedByRemoteDrops(target);
        }

        /// <summary>
        /// Called from the CollectableItemPickup.DoPickupAction postfix when the local game
        /// applied a partner's CollectablePickupTaken event. The game only grants the item and
        /// hides its sprite; the pickup object itself stays active and could be collected a
        /// second time. Mark it taken and deactivate it so it disappears on this peer too.
        /// </summary>
        public void OnRemoteCollectablePickupApplied(CollectableItemPickup pickup)
        {
            try
            {
                if (pickup == null) return;
                pickup.SetActivation(true);
                if (pickup.gameObject.activeInHierarchy)
                    pickup.gameObject.SetActive(false);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] OnRemoteCollectablePickupApplied failed: {ex.Message}");
            }
        }

        #endregion

        #region Apply remote drops

        /// <summary>
        /// Applies a partner's death-drop list: suppresses the local copy of the death and
        /// spawns replicas. Packets for a scene this peer has not loaded are queued briefly.
        /// </summary>
        public void ApplyRemoteEnemyDrops(EnemyDropSyncPacket packet, NetworkPeerId sender)
        {
            try
            {
                if (_plugin?.SessionState?.IsConnected != true) return;
                if (string.IsNullOrEmpty(packet.SceneName)) return;

                string active = SceneManager.GetActiveScene().name;
                if (!string.Equals(active, packet.SceneName, StringComparison.Ordinal))
                {
                    EnqueueRemoteDrops(sender, packet);
                    return;
                }

                // Both peers rolled drops for this death (the kill happened on both sides
                // before the death packet arrived). Pick one winner deterministically: the
                // host's roll wins, the guest replaces its own drops with the host's list.
                if (packet.EnemyKey != 0 && _dropDeathRoles.TryGetValue(packet.EnemyKey, out byte role) && role == 0)
                {
                    if (_plugin?.SessionState?.IsHost == true)
                    {
                        SyncDiagnostics.Note($"[DropSync] ignored partner drops for enemy {packet.EnemyKey}: local host death was the source");
                        return;
                    }

                    RemoveLocalDropsForEnemy(packet.EnemyKey);
                    RemoveLocalDropCapturesForEnemy(packet.EnemyKey);
                    _dropDeathRoles[packet.EnemyKey] = 1;
                    SyncDiagnostics.Note($"[DropSync] guest adopted host drops for enemy {packet.EnemyKey}");
                    SilksongCoopPlugin.LogInfo($"[DropSync] Adopted host drop list for enemy {packet.EnemyKey} in '{active}'");
                }

                var drops = packet.Drops;
                int count = drops == null ? 0 : Math.Min(packet.Count, drops.Length);
                if (count == 0 || drops == null) return;

                float until = Time.unscaledTime + RemoteSuppressSeconds;
                HealthManager? local = null;
                if (packet.EnemyKey != 0)
                {
                    try { EnsureEnemyIndex(); _enemyIndex.TryGetValue(packet.EnemyKey, out local); } catch { local = null; }
                    if (local == null) local = FindEnemy(packet.EnemyKey, 0f, 0f, allowProximity: false);
                }
                if (local != null) _remoteDropSuppressUntil[local] = until;

                SyncDiagnostics.DropBatchesReceived++;
                int spawned = 0;
                int skippedClaimed = 0;
                _remoteDropApplyDepth++;
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        var entry = drops[i];
                        ulong dropKey = ComputeDropKey(
                            packet.SceneName, packet.EnemyKey, i, entry.Kind, entry.PositionX, entry.PositionY);
                        if (TryConsumePendingDropClaim(dropKey))
                        {
                            SyncDiagnostics.DropReplicasSuppressed++;
                            skippedClaimed++;
                            continue;
                        }
                        if ((entry.Kind == EnemyDropKind.ItemInstant || entry.Kind == EnemyDropKind.ItemMeat) &&
                            _cosmeticHistory.ContainsKey((WorldEventType.CollectablePickupTaken, dropKey)))
                        {
                            SyncDiagnostics.DropReplicasSuppressed++;
                            skippedClaimed++;
                            continue;
                        }
                        if (SpawnDropReplica(entry, dropKey, packet.EnemyKey, i))
                        {
                            SyncDiagnostics.DropReplicasSpawned++;
                            spawned++;
                        }
                    }
                }
                finally
                {
                    if (_remoteDropApplyDepth > 0) _remoteDropApplyDepth--;
                }
                SyncDiagnostics.Note($"[DropSync] spawned {spawned}/{count} replica drop(s) for enemy {packet.EnemyKey} ('{active}')" +
                                     (skippedClaimed > 0 ? $" skipped_claimed={skippedClaimed}" : string.Empty));
                if (skippedClaimed > 0)
                    SilksongCoopPlugin.LogInfo($"[DropSync] Skipped {skippedClaimed}/{count} replica drop(s) for enemy {packet.EnemyKey}: already collected by partner");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] ApplyRemoteEnemyDrops failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes this peer's local roll of a death when the host's authoritative drop list
        /// wins a simultaneous kill. Only pickups bound to the dying enemy are touched.
        /// </summary>
        private void RemoveLocalDropsForEnemy(ulong enemyKey)
        {
            int removed = 0;
            try
            {
                var currencies = UnityEngine.Object.FindObjectsByType<CurrencyObjectBase>(FindObjectsSortMode.None);
                for (int i = 0; i < currencies.Length; i++)
                {
                    var pickup = currencies[i];
                    if (pickup == null || !pickup.gameObject.activeInHierarchy) continue;
                    if (!DropKeyMarker.TryGet(pickup.gameObject, out var marker)) continue;
                    if (marker.EnemyKey != enemyKey || marker.IsItem) continue;
                    pickup.Disable(0f);
                    removed++;
                }

                var items = UnityEngine.Object.FindObjectsByType<CollectableItemPickup>(FindObjectsSortMode.None);
                for (int i = 0; i < items.Length; i++)
                {
                    var pickup = items[i];
                    if (pickup == null || !pickup.gameObject.activeInHierarchy) continue;
                    if (!DropKeyMarker.TryGet(pickup.gameObject, out var marker)) continue;
                    if (marker.EnemyKey != enemyKey || !marker.IsItem) continue;
                    pickup.SetActivation(true);
                    pickup.gameObject.SetActive(false);
                    removed++;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] RemoveLocalDropsForEnemy failed: {ex.Message}");
            }

            if (removed > 0)
                SyncDiagnostics.Note($"[DropSync] removed {removed} local drop(s) of enemy {enemyKey} in favour of host list");
        }

        /// <summary>
        /// Drops the pending local capture (and its unsent batch) of an enemy whose death is
        /// now replicated from the host's winning drop list.
        /// </summary>
        private void RemoveLocalDropCapturesForEnemy(ulong enemyKey)
        {
            if (enemyKey == 0 || _localDropCaptures.Count == 0) return;
            List<HealthManager>? stale = null;
            foreach (var pair in _localDropCaptures)
            {
                if (pair.Value.Key == enemyKey)
                    (stale ??= new List<HealthManager>()).Add(pair.Key);
            }
            if (stale == null) return;
            for (int i = 0; i < stale.Count; i++)
                _localDropCaptures.Remove(stale[i]);
        }

        private static bool SpawnDropReplica(EnemyDropEntry entry, ulong dropKey, ulong enemyKey, int entryIndex)
        {
            try
            {
                var position = new Vector3(entry.PositionX, entry.PositionY, 0f);
                var velocity = new Vector2(entry.VelocityX, entry.VelocityY);
                switch (entry.Kind)
                {
                    case EnemyDropKind.SmallGeo:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.SmallGeoPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.MediumGeo:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.MediumGeoPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.LargeGeo:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.LargeGeoPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.LargeSmoothGeo:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.LargeSmoothGeoPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.ShellShard:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.ShellShardPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.ShellShardMid:
                        return SpawnCurrencyReplica(GlobalSettings.Gameplay.ShellShardMidPrefab, position, velocity, dropKey, enemyKey, entryIndex);
                    case EnemyDropKind.ItemInstant:
                    case EnemyDropKind.ItemMeat:
                    {
                        var prefab = entry.Kind == EnemyDropKind.ItemMeat
                            ? GlobalSettings.Gameplay.CollectableItemPickupMeatPrefab
                            : GlobalSettings.Gameplay.CollectableItemPickupInstantPrefab;
                        if (prefab == null) return false;
                        if (string.IsNullOrEmpty(entry.ItemName)) return false;
                        var item = CollectableItemManager.GetItemByName(entry.ItemName);
                        if (item == null || !item.CanGetMore()) return false;
                        var pickup = UnityEngine.Object.Instantiate(prefab);
                        if (pickup == null) return false;
                        pickup.transform.position = position;
                        pickup.SetItem(item);
                        pickup.transform.SetPositionZ(UnityEngine.Random.Range(0.003f, 0.0039f));
                        var rb = pickup.GetComponent<Rigidbody2D>();
                        if (rb != null) rb.linearVelocity = velocity;
                        DropKeyMarker.Bind(pickup.gameObject, dropKey, enemyKey, entryIndex, true);
                        return true;
                    }
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[DropSync] SpawnDropReplica failed for {entry.Kind}: {ex.Message}");
                return false;
            }
        }

        private static bool SpawnCurrencyReplica(GameObject? prefab, Vector3 position, Vector2 velocity,
            ulong dropKey, ulong enemyKey, int entryIndex)
        {
            if (prefab == null) return false;
            var go = prefab.Spawn(position);
            if (go == null) return false;
            DropKeyMarker.Bind(go, dropKey, enemyKey, entryIndex, false);
            var body = go.GetComponent<Rigidbody2D>();
            if (body != null) body.linearVelocity = velocity;
            return true;
        }

        /// <returns>
        /// True when this key was not already pending, so the caller can log it once. A repeated
        /// claim for the same key only refreshes its TTL.
        /// </returns>
        private bool RememberPendingDropClaim(ulong key)
        {
            if (key == 0) return false;
            float now = Time.unscaledTime;
            PrunePendingDropClaims(now);
            bool isNew = !_pendingDropClaims.ContainsKey(key);
            if (isNew)
            {
                if (_pendingDropClaims.Count >= MaxPendingDropClaims && _pendingDropClaimOrder.Count > 0)
                {
                    ulong oldest = _pendingDropClaimOrder.Dequeue();
                    _pendingDropClaims.Remove(oldest);
                }
                _pendingDropClaimOrder.Enqueue(key);
            }
            _pendingDropClaims[key] = now + PendingDropClaimTtlSeconds;
            return isNew;
        }

        private bool TryConsumePendingDropClaim(ulong key)
        {
            if (!_pendingDropClaims.TryGetValue(key, out float expires)) return false;
            _pendingDropClaims.Remove(key);
            return expires >= Time.unscaledTime;
        }

        private void ClearPendingDropClaim(ulong key)
        {
            _pendingDropClaims.Remove(key);
        }

        private void PrunePendingDropClaims(float now)
        {
            while (_pendingDropClaimOrder.Count > 0)
            {
                ulong oldest = _pendingDropClaimOrder.Peek();
                if (_pendingDropClaims.TryGetValue(oldest, out float expires))
                {
                    if (expires > now) break;
                    _pendingDropClaims.Remove(oldest);
                }
                _pendingDropClaimOrder.Dequeue();
            }
        }

        private void ClearPendingDropClaims()
        {
            _pendingDropClaims.Clear();
            _pendingDropClaimOrder.Clear();
        }

        private void EnqueueRemoteDrops(NetworkPeerId peer, EnemyDropSyncPacket packet)
        {
            if (!_pendingRemoteDrops.TryGetValue(peer, out var queue))
            {
                queue = new Queue<(EnemyDropSyncPacket Packet, float QueuedAt)>();
                _pendingRemoteDrops[peer] = queue;
                _pendingRemoteDropPeers.Add(peer);
            }
            if (queue.Count >= MaxQueuedDropEntries) queue.Dequeue();
            queue.Enqueue((packet, Time.unscaledTime));
        }

        private void PumpRemoteDrops()
        {
            if (_pendingRemoteDrops.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _dropReconcileAt) return;
            _dropReconcileAt = now + 0.5f;

            string active = SceneManager.GetActiveScene().name;
            for (int p = _pendingRemoteDropPeers.Count - 1; p >= 0; p--)
            {
                var peer = _pendingRemoteDropPeers[p];
                if (!_pendingRemoteDrops.TryGetValue(peer, out var queue))
                {
                    _pendingRemoteDropPeers.RemoveAt(p);
                    continue;
                }
                for (int i = 0; i < 16 && queue.Count > 0; i++)
                {
                    var next = queue.Peek();
                    if (now - next.QueuedAt >= DropQueueTtlSeconds)
                    {
                        queue.Dequeue();
                        i--;
                        continue;
                    }
                    if (!string.Equals(active, next.Packet.SceneName, StringComparison.Ordinal)) break;
                    queue.Dequeue();
                    ApplyRemoteEnemyDrops(next.Packet, peer);
                }
                if (queue.Count == 0)
                {
                    _pendingRemoteDrops.Remove(peer);
                    _pendingRemoteDropPeers.RemoveAt(p);
                }
            }
        }

        /// <summary>Scene change: suppression from the previous room must not leak into the next.</summary>
        private void ClearDropSuppressionOnSceneChange()
        {
            _remoteDropSuppressUntil.Clear();
            _localDropCaptures.Clear();
            // Death roles and pending claims describe pickups of the previous room instance.
            _dropDeathRoles.Clear();
            ClearPendingDropClaims();
        }

        internal void ClearDropReplicationState()
        {
            _pendingRemoteDrops.Clear();
            _pendingRemoteDropPeers.Clear();
            _remoteDropSuppressUntil.Clear();
            _localDropCaptures.Clear();
            _dropDeathRoles.Clear();
            ClearPendingDropClaims();
            _dropReconcileAt = 0f;
            _remoteDropApplyDepth = 0;
        }

        #endregion

        #endregion
    }
}
