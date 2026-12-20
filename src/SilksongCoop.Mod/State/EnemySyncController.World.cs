using System;
using System.Buffers;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        #region World events

        private const int MaxWorldReplayEvents = 1024;
        private const int MaxPersistentReplayStates = 2048;

        private sealed class WorldReplay
        {
            public readonly Queue<(bool IsPersistent, ulong Key)> Order = new();
            public readonly Dictionary<(bool, ulong), ReplayItem> Items = new();
            public float NextSendTime;

            public void Enqueue(ReplayItem item)
            {
                var key = (item.IsPersistent, item.IsPersistent ? item.Persistent.ItemKey : item.World.ObjectKey);
                if (!Items.ContainsKey(key)) Order.Enqueue(key);
                Items[key] = item;
            }

            public void Clear()
            {
                Order.Clear();
                Items.Clear();
                NextSendTime = 0f;
            }
        }

        internal bool HasPendingWorldReplay(NetworkPeerId peer) => _peerWorldReplays.ContainsKey(peer);
        internal float GetWorldReplayProgressAt(NetworkPeerId peer) =>
            _peerWorldProgressAt.TryGetValue(peer, out float progress) ? progress : 0f;
        internal void RemoveWorldReplay(NetworkPeerId peer)
        {
            _peerWorldReplays.Remove(peer);
            _peerWorldProgressAt.Remove(peer);
        }

        /// <summary>
        /// Re-queues the whole world registry (world events + persistent states) for delivery
        /// to all connected peers on the next host update. Used after a detected desync so
        /// the guest gets another chance at anything it missed.
        /// </summary>
        public void RequestWorldReplayForAllPeers()
        {
            _worldReplayPending = true;
        }

        // Failed application attempts per pending world event. A replay re-sends the whole
        // registry on every host scene change; without a cap, events for objects that are
        // already gone (broken breakables, gates deactivated from the scene) would stay in
        // the pending list forever and force a scene rescan every few seconds.
        private readonly Dictionary<ulong, int> _pendingWorldAttempts = new Dictionary<ulong, int>();
        private const int MaxPendingWorldAttempts = 6;

        // Geo rocks keep their hit counter in SceneData.geoRocks (not PersistentIntItem) and
        // multi-hit breakable counters are private fields; both get their own lookup tables.
        private Dictionary<ulong, GeoRock>? _geoRocks;
        private Dictionary<ulong, PersistentEnemyItemDrop>? _enemyDrops;
        private Dictionary<ulong, SuspendedPlatformBase>? _suspendedPlatforms;
        // Throttle for forced persistent-index rebuilds: PendingPump sets the dirty flag
        // every retry, and the 1 Hz poll would otherwise re-scan the whole scene (four
        // FindObjectsByType passes) once per second while any pending entry is stuck.
        private const float MinDirtyPersistentIndexRebuildInterval = 2f;
        private float _lastPersistentIndexRebuildAt = -1000f;
        private static readonly System.Reflection.FieldInfo BreakableHitsLeftField =
            AccessTools.Field(typeof(Breakable), "hitsLeft");
        private static readonly System.Reflection.FieldInfo EnemyDropItemDataField =
            AccessTools.Field(typeof(PersistentEnemyItemDrop), "enemyItemData");
        private static readonly System.Reflection.FieldInfo EnemyDropDroppedIdField =
            AccessTools.Field(typeof(PersistentEnemyItemDrop), "droppedItemID");

        // Cached private-ish serialized fields of Breakable used to replay the harmless hit
        // feedback (wobble, shake, sound) that Breakable.Hit produces on a non-final hit.
        private static readonly System.Reflection.FieldInfo BreakableHitJitterField =
            AccessTools.Field(typeof(Breakable), "hitJitter");
        private static readonly System.Reflection.FieldInfo BreakableHitShakeField =
            AccessTools.Field(typeof(Breakable), "hitShake");
        private static readonly System.Reflection.FieldInfo BreakableHitAudioEventField =
            AccessTools.Field(typeof(Breakable), "hitAudioEvent");

        /// <summary>
        /// Broadcasts a permanent world change (breakable wall / opened gate).
        /// </summary>
        public void OnLocalWorldEvent(WorldEventType eventType, Transform? transform)
        {
            if (transform == null) return;

            // World events are permanent replay records; use a fresh key so a rename within
            // the cache window cannot create a key that peers can never resolve.
            ulong key = WorldObjectKey.ComputeFresh(transform);
            if (key == 0) return;

            var packet = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ObjectKey = key,
                OriginScene = transform.gameObject.scene.name,
                EventType = eventType,
                PositionX = transform.position.x,
                PositionY = transform.position.y,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            // Register even before a peer connects so a later client is caught up.
            RecordWorldEventForReplay(packet);

            SendLiveWorldChange(new ReplayItem { World = packet });
        }

        /// <summary>
        /// Stores a world event for late-join replay. Used both for local events and for
        /// events the host applied on behalf of another peer, so a third player who joins
        /// later still receives the opened gate/breakable.
        /// </summary>
        /// <summary>
        /// Host: after applying a world change that originated from a guest, forward it live to every
        /// other connected peer (the origin peer ignores it via IsOwnOrigin) and keep it in the replay
        /// registry so a late joiner still receives it. Without this a third player only saw the
        /// change at the next replay (scene change / resync).
        /// </summary>
        private void RelayGuestWorldChangeOnHost(WorldEventPacket packet)
        {
            if (_plugin?.SessionState?.IsHost != true) return;
            RecordWorldEventForReplay(packet);
            SendLiveWorldChange(new ReplayItem { World = packet });
        }

        /// <summary>Host: live-forward a guest-originated persistent state to every other peer.</summary>
        private void RelayGuestPersistentStateOnHost(PersistentStatePacket packet)
        {
            if (_plugin?.SessionState?.IsHost != true) return;
            RecordPersistentStateForReplay(packet);
            SendLiveWorldChange(new ReplayItem { IsPersistent = true, Persistent = packet });
        }

        /// <summary>
        /// Host: forwards a guest-originated cosmetic world change to the other connected
        /// peers. Guests only accept world packets from the host, so a direct guest-to-guest
        /// packet is rejected (and single-peer transports only reach the host). The origin
        /// peer ignores its own event via <see cref="IsOwnOrigin"/>.
        /// </summary>
        private void RelayGuestCosmeticWorldChangeOnHost(WorldEventPacket packet)
        {
            var session = _plugin?.SessionState;
            if (session?.IsHost != true || session.IsConnected != true) return;
            if (IsOwnOrigin(packet.OriginPeerId)) return;
            // A persistent lever activation is also a permanent room record: keep it for
            // late joiners / reconnects even after the host changes scenes.
            if (packet.EventType == WorldEventType.LeverActivated && !packet.IsNonHistoryLeverEvent &&
                FindPersistentLeverTarget(packet) != null)
                RecordWorldEventForReplay(packet);
            if (session.RemotePeerIds.Count < 2) return;

            var relay = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ObjectKey = packet.ObjectKey,
                OriginScene = packet.OriginScene,
                EventType = packet.EventType,
                PositionX = packet.PositionX,
                PositionY = packet.PositionY,
                StateRevision = packet.StateRevision,
                OriginPeerId = packet.OriginPeerId
            };
            SendCosmeticPacket(relay);
        }

        private void RecordWorldEventForReplay(WorldEventPacket packet)
        {
            if (packet.ObjectKey == 0) return;

            if (!_worldEvents.ContainsKey(packet.ObjectKey))
            {
                while (_worldEvents.Count >= MaxWorldReplayEvents && _worldEventOrder.Count > 0)
                {
                    ulong oldest = _worldEventOrder.Dequeue();
                    if (_worldEvents.Remove(oldest)) break;
                }
                _worldEventOrder.Enqueue(packet.ObjectKey);
            }
            _worldEvents[packet.ObjectKey] = packet;
        }

        /// <summary>
        /// Snapshots the current world registries into the replay queue. The queue is sent
        /// gradually by <see cref="PumpWorldReplay"/> so a late joiner can never overflow
        /// the sender's reliable window.
        /// </summary>
        private void QueueWorldReplay(WorldReplay replay)
        {
            replay.Clear();

            foreach (var stored in _worldEvents.Values)
            {
                replay.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }

            foreach (var stored in _persistentStates.Values)
            {
                replay.Enqueue(new ReplayItem { IsPersistent = true, Persistent = stored });
            }
        }

        private void SendLiveWorldChange(ReplayItem item)
        {
            var session = _plugin?.SessionState;
            if (session?.IsConnected != true) return;

            // Both directions: the host broadcasts to every peer, and a guest sends its own
            // world changes (lever, gate, breakable, persistent value) to the host, which
            // applies them and records them for catch-up replay. Before this, every world
            // change made by a guest stayed local to that guest.
            var recipients = new List<NetworkPeerId>();
            if (session.IsHost)
            {
                for (int i = 0; i < session.RemotePeerIds.Count; i++)
                    recipients.Add(session.RemotePeerIds[i]);
            }
            else if (session.RemotePeerId.HasValue)
            {
                recipients.Add(session.RemotePeerId.Value);
            }
            else
            {
                return;
            }

            foreach (var peer in recipients)
            {
                if (!_peerWorldReplays.TryGetValue(peer, out var replay))
                {
                    bool sent = item.IsPersistent ? SendPersistentPacket(item.Persistent, peer) : SendWorldPacket(item.World, peer);
                    if (sent) continue;
                    _peerWorldReplays[peer] = replay = new WorldReplay { NextSendTime = Time.unscaledTime + 0.05f };
                }

                var key = (item.IsPersistent, item.IsPersistent ? item.Persistent.ItemKey : item.World.ObjectKey);
                if (replay.Items.Count >= MaxWorldReplayEvents + MaxPersistentReplayStates && !replay.Items.ContainsKey(key))
                {
                    if (_plugin?.ActiveTransport is SteamP2PTransport steam) steam.FailReliablePeer(peer);
                    else
                    {
                        _plugin?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                        return;
                    }
                    continue;
                }
                replay.Enqueue(item);
            }
        }

        /// <summary>
        /// Sends a bounded batch of queued world-state packets, pausing while the transport
        /// still has many unacknowledged reliable packets. This keeps the stream contiguous
        /// (the transport drops new reliable packets once its 512-packet window is full).
        /// </summary>
        private void PumpWorldReplay(WorldReplay replay, NetworkPeerId? target = null)
        {
            if (replay.Items.Count == 0) return;
            if (Time.unscaledTime < replay.NextSendTime) return;

            var transport = _plugin?.ActiveTransport;
            if (transport == null) return;

            int Backlog() => target.HasValue && transport is SteamP2PTransport steam
                ? steam.GetReliableBacklog(target.Value)
                : transport.ReliableBacklogCount;

            if (Backlog() >= ReplayBacklogThreshold)
            {
                replay.NextSendTime = Time.unscaledTime + 0.05f;
                return;
            }

            for (int i = 0; i < ReplayBatchSize && replay.Items.Count > 0; i++)
            {
                // Peek, then dequeue only after the transport accepted the packet. A refused
                // send previously lost the item for this replay pass; pausing keeps it for
                // the next pump (and _worldReplayPending still re-queues everything after a
                // reconnect or a detected reliable drop).
                var key = replay.Order.Peek();
                var item = replay.Items[key];
                bool sent;
                if (item.IsPersistent)
                {
                    var stored = item.Persistent;
                    sent = SendPersistentPacket(new PersistentStatePacket
                    {
                        Header = new PacketHeader(PacketType.PersistentState, WorldChannel, 0, NetworkClock.NowMs),
                        ItemKey = stored.ItemKey,
                        ValueType = stored.ValueType,
                        Value = stored.Value,
                        StateRevision = stored.StateRevision,
                        OriginPeerId = stored.OriginPeerId
                    }, target);
                }
                else
                {
                    var stored = item.World;
                    sent = SendWorldPacket(new WorldEventPacket
                    {
                        Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                        ObjectKey = stored.ObjectKey,
                        OriginScene = stored.OriginScene,
                        EventType = stored.EventType,
                        PositionX = stored.PositionX,
                        PositionY = stored.PositionY,
                        StateRevision = stored.StateRevision,
                        OriginPeerId = stored.OriginPeerId
                    }, target);
                }

                if (!sent)
                {
                    // Backpressure or a refused send: retry this batch shortly instead of
                    // advancing past unsent state.
                    replay.NextSendTime = Time.unscaledTime + 0.05f;
                    return;
                }
                replay.Order.Dequeue();
                replay.Items.Remove(key);
                if (target.HasValue) _peerWorldProgressAt[target.Value] = Time.unscaledTime;

                if (Backlog() >= ReplayBacklogThreshold)
                    break;
            }

            // ~16 packets every 20 ms: fast enough for a late join, slow enough that the
            // receiver's rate limiter and the sender's retransmit window are not flooded.
            replay.NextSendTime = Time.unscaledTime + 0.02f;
        }

        /// <summary>
        /// True when the origin id identifies this controller: either the in-memory marker
        /// every local packet is created with, or the wire id this transport stamps on its
        /// own packets (the host relays recorded guest events back to their origin peer, so
        /// the wire value has to be recognised as well).
        /// </summary>
        private bool IsOwnOrigin(ulong origin)
        {
            if (origin == _revisionOrigin) return true;
            ulong local = _plugin?.ActiveTransport?.LocalPeerId.Value ?? 0UL;
            return local != 0UL && origin == local;
        }

        /// <summary>True when the transport accepted the packet for delivery.</summary>
        private bool SendWorldPacket(WorldEventPacket packet, NetworkPeerId? target = null)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null) return false;
            bool ownOrigin = packet.OriginPeerId == _revisionOrigin;
            // Only the originator may send its own event, or the host replaying a recorded
            // event that originated from a guest (its origin id is kept on the wire).
            if (!ownOrigin && _plugin?.SessionState?.IsHost != true) return false;
            if (ownOrigin) packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position, target: target);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending world event: {ex.Message}");
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        /// <summary>
        /// Applies a permanent world change from the peer. If the object lives in a scene that
        /// is not loaded right now, the event is cached and retried after the next transition.
        /// </summary>
        /// <param name="packet">World event to apply.</param>
        // ---- Cosmetically destructible trigger objects (vines, cuttable foliage, infected sacs) ----
        // BreakableInfectedVine / BreakableObject / InfectedBurstSmall / InfectedBurstLarge are not
        // Breakable components: the game pops them inside OnTriggerEnter2D on nail/spell/super-dash.
        // The sender broadcasts one WorldEventPacket with a cosmetic EventType to every connected
        // peer (Steam is a full mesh); receivers mirror the visual pop locally. These events are
        // intentionally NOT stored in the replay registry: the game itself respawns them when the
        // room is reloaded.

        private static bool IsCosmeticWorldEvent(WorldEventType eventType) =>
            eventType == WorldEventType.InfectedVinePopped ||
            eventType == WorldEventType.BreakableObjectCut ||
            eventType == WorldEventType.InfectedBurstSmallPopped ||
            eventType == WorldEventType.InfectedBurstLargePopped ||
            eventType == WorldEventType.LeverActivated ||
            eventType == WorldEventType.CollectablePickupTaken ||
            eventType == WorldEventType.PressurePlateActivated ||
            eventType == WorldEventType.GateClosed ||
            eventType == WorldEventType.GrassCutDone ||
            eventType == WorldEventType.SuspendedPlatformCut;

        /// <summary>Broadcasts a local pop of a non-persistent destructible trigger to all peers.</summary>
        public void OnLocalCosmeticWorldEvent(WorldEventType eventType, Transform? transform, bool transient = false)
        {
            try
            {
                if (transform == null) return;
                ulong key = WorldObjectKey.ComputeFresh(transform);
                if (key == 0) return;
                // One-shot lever pulses (Lever.doesNotActivate, e.g. Trapdoor levers) never
                // set activated, are repeatable, and must not be deduplicated against or
                // replayed from the room history. Marked in the existing StateRevision field
                // (see WorldEventPacket.IsTransientLeverPulse) so protocol v15 stays intact.
                bool transientPulse = transient && eventType == WorldEventType.LeverActivated;
                uint pulseToken = transientPulse ? ++_leverPulseToken : 0u;

                var packet = new WorldEventPacket
                {
                    Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    ObjectKey = key,
                    OriginScene = transform.gameObject.scene.name,
                    EventType = eventType,
                    PositionX = transform.position.x,
                    PositionY = transform.position.y,
                    StateRevision = transientPulse ? WorldEventPacket.EncodeLeverPulseRevision(pulseToken) : 0u,
                    OriginPeerId = _plugin?.ActiveTransport?.LocalPeerId.Value ?? 0UL
                };

                // Remember the event for the room: a newcomer entering this scene later must
                // also learn about objects that no longer exist (cut grass) and states that are
                // not enumerable anymore. Recorded even while solo, so changes made before the
                // first peer connects still reach them on join. One-shot lever pulses are
                // transient and must not be replayed when the room is re-entered.
                // GateClosed is a repeatable state: a gate can close, open and close again, so it
                // must not be deduplicated against the one-shot room history.
                bool repeatableCosmetic = transientPulse || eventType == WorldEventType.GateClosed;
                if (!repeatableCosmetic) RecordCosmeticHistory(packet);
                // A persistent lever activation (backed by PersistentBoolItem / PlayerData
                // bool, so the game itself keeps it across reloads) is also a permanent
                // record: keep it in the world-event replay registry so a peer who joins or
                // reconnects after the sender changes rooms still receives it. Non-persistent
                // levers respawn on room reload, so recording them would leak stale state.
                if (eventType == WorldEventType.LeverActivated && !transientPulse &&
                    IsPersistentLeverTarget(transform))
                    RecordWorldEventForReplay(packet);
                // One-shot pulses (doesNotActivate levers, e.g. every Lever in Greymoor) are
                // kept per scene so a peer entering the room later still receives the pull.
                if (transientPulse) RememberLeverPulse(packet);

                if (_plugin?.SessionState?.IsConnected != true) return;
                if (packet.OriginPeerId == 0UL) return;
                // A refused send (reliable window/backlog) must not silently lose the lever:
                // retry it through the paced cosmetic replay queue.
                if (!SendCosmeticPacket(packet)) _cosmeticReplay.Enqueue(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending cosmetic world event {eventType}: {ex.Message}");
            }
        }

        /// <summary>True when this lever GameObject persists its activated state in the save.</summary>
        private static bool IsPersistentLeverTarget(Transform? transform)
        {
            if (transform == null) return false;
            try
            {
                var lever = transform.GetComponent<Lever>();
                if (lever != null)
                {
                    if (transform.GetComponent<PersistentBoolItem>() != null) return true;
                    string? pd = LeverPlayerDataBoolField?.GetValue(lever) as string;
                    return !string.IsNullOrEmpty(pd);
                }
                var tk2d = transform.GetComponent<Lever_tk2d>();
                if (tk2d != null)
                {
                    if (transform.GetComponent<PersistentBoolItem>() != null) return true;
                    string? pd = LeverTk2dSetBoolField?.GetValue(tk2d) as string;
                    return !string.IsNullOrEmpty(pd);
                }
                var bridge = transform.GetComponent<BridgeLever>();
                if (bridge != null)
                {
                    string? pd = BridgeLeverPlayerDataBoolField?.GetValue(bridge) as string;
                    return !string.IsNullOrEmpty(pd);
                }
            }
            catch { /* ignore */ }
            return false;
        }

        private static Transform? FindPersistentLeverTarget(WorldEventPacket packet)
        {
            var lever = FindCosmeticTarget<Lever>(packet, exactOnly: true);
            if (lever != null)
                return IsPersistentLeverTarget(lever.transform) ? lever.transform : null;
            var tk2d = FindCosmeticTarget<Lever_tk2d>(packet, exactOnly: true);
            if (tk2d != null)
                return IsPersistentLeverTarget(tk2d.transform) ? tk2d.transform : null;
            var bridge = FindCosmeticTarget<BridgeLever>(packet, exactOnly: true);
            if (bridge != null)
                return IsPersistentLeverTarget(bridge.transform) ? bridge.transform : null;
            return null;
        }

        /// <summary>
        /// Broadcasts a scripted lever state change (Lever.SetActivatedInert* or a
        /// JoinedLevers group method) that the game invoked from a PlayMaker FSM /
        /// UnityEvent rather than from a nail hit. The action is encoded in StateRevision
        /// of LeverActivated so the packet layout/protocol stay unchanged; state actions
        /// are replaceable room state (latest pending value is applied on room entry),
        /// never history-deduped pulses.
        /// </summary>
        public void OnLocalLeverStateEvent(Transform? transform, uint revision)
        {
            try
            {
                if (transform == null) return;
                if (revision < WorldEventPacket.LeverInertOnRevision ||
                    revision > WorldEventPacket.LeverSetActivatedRevision)
                    return;

                ulong key = WorldObjectKey.ComputeFresh(transform);
                if (key == 0) return;
                var packet = new WorldEventPacket
                {
                    Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    ObjectKey = key,
                    OriginScene = transform.gameObject.scene.name,
                    EventType = WorldEventType.LeverActivated,
                    PositionX = transform.position.x,
                    PositionY = transform.position.y,
                    StateRevision = revision,
                    OriginPeerId = _plugin?.ActiveTransport?.LocalPeerId.Value ?? 0UL
                };

                // Replaceable room state: keep the latest action per lever/group so a peer
                // entering the room later receives it (state replay / catch-up).
                RememberLeverStateAction(packet);

                if (_plugin?.SessionState?.IsConnected != true) return;
                if (packet.OriginPeerId == 0UL) return;
                if (!SendCosmeticPacket(packet)) _cosmeticReplay.Enqueue(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending lever state action {revision}: {ex.Message}");
            }
        }

        /// <summary>
        /// Broadcasts a generic world-activator action (unlockable Open, trapdoor, temp gate,
        /// simple button, temp/trap pressure plate, binary switcher, harpoon ring, crank plat,
        /// bell shrine group/gate lock, trap bridge, cog cylinder, dial door, boss statue lever).
        /// Same packet as lever state actions: code in the low byte of StateRevision, optional
        /// argument in bits 8..23. Lasting states are recorded per object/scene for room
        /// catch-up; transient states (press/hit pulses) are sent live only.
        /// </summary>
        public void OnLocalActivatorStateEvent(Transform? transform, uint revision, uint arg = 0,
            bool recordForReplay = true)
        {
            try
            {
                if (transform == null) return;
                if (revision < WorldEventPacket.UnlockableOpenRevision ||
                    revision > WorldEventPacket.MaxWorldActionRevision)
                    return;

                ulong key = WorldObjectKey.ComputeFresh(transform);
                if (key == 0) return;
                var packet = new WorldEventPacket
                {
                    Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    ObjectKey = key,
                    OriginScene = transform.gameObject.scene.name,
                    EventType = WorldEventType.LeverActivated,
                    PositionX = transform.position.x,
                    PositionY = transform.position.y,
                    StateRevision = WorldEventPacket.EncodeWorldActionRevision(revision, arg),
                    OriginPeerId = _plugin?.ActiveTransport?.LocalPeerId.Value ?? 0UL
                };

                if (recordForReplay) RememberLeverStateAction(packet);

                if (_plugin?.SessionState?.IsConnected != true) return;
                if (packet.OriginPeerId == 0UL) return;
                if (!SendCosmeticPacket(packet)) _cosmeticReplay.Enqueue(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending activator action {revision}: {ex.Message}");
            }
        }

        // ── Replayable one-shot lever pulses and scripted lever state actions ────────────
        // Lever.doesNotActivate levers (every Lever in the Greymoor scenes and the Trapdoor
        // levers) never set `activated`, so the catch-up scan cannot see them and their pulse
        // used to be lost whenever the peer was not in the room. The records below keep the
        // latest pulse per object and are re-sent on room catch-up and per-peer room replay.
        // The pulse token in StateRevision keeps replays idempotent (applied at most once per
        // origin+token).
        private const int MaxReplayableLeverRecords = 256;
        private const int MaxAppliedLeverPulseTokens = 1024;
        private const int MaxPendingLeverPulseAttempts = 40;
        private uint _leverPulseToken;
        private readonly Dictionary<(string Scene, ulong Key), WorldEventPacket> _leverPulses =
            new Dictionary<(string, ulong), WorldEventPacket>();
        private readonly Queue<(string Scene, ulong Key)> _leverPulseOrder = new Queue<(string, ulong)>();
        private readonly Dictionary<(string Scene, ulong Key), WorldEventPacket> _leverStateActions =
            new Dictionary<(string, ulong), WorldEventPacket>();
        private readonly Queue<(string Scene, ulong Key)> _leverStateActionOrder = new Queue<(string, ulong)>();
        private readonly HashSet<(ulong Origin, uint Token)> _appliedLeverPulseTokens =
            new HashSet<(ulong, uint)>();
        private readonly Queue<(ulong Origin, uint Token)> _appliedLeverPulseTokenOrder =
            new Queue<(ulong, uint)>();

        private void RememberLeverPulse(WorldEventPacket packet)
        {
            if (packet.ObjectKey == 0 || packet.OriginPeerId == 0) return;
            RememberReplayableLeverRecord(_leverPulses, _leverPulseOrder, packet);
        }

        private void RememberLeverStateAction(WorldEventPacket packet)
        {
            if (packet.ObjectKey == 0) return;
            RememberReplayableLeverRecord(_leverStateActions, _leverStateActionOrder, packet);
        }

        private static void RememberReplayableLeverRecord(
            Dictionary<(string Scene, ulong Key), WorldEventPacket> records,
            Queue<(string Scene, ulong Key)> order, WorldEventPacket packet)
        {
            var key = (packet.OriginScene ?? string.Empty, packet.ObjectKey);
            if (!records.ContainsKey(key))
            {
                while (records.Count >= MaxReplayableLeverRecords && order.Count > 0)
                {
                    var oldest = order.Dequeue();
                    if (records.Remove(oldest)) break;
                }
                order.Enqueue(key);
            }
            records[key] = packet;
        }

        private bool IsLeverPulseTokenApplied(WorldEventPacket packet) =>
            _appliedLeverPulseTokens.Contains((packet.OriginPeerId, packet.LeverPulseToken));

        private void RememberAppliedLeverPulse(WorldEventPacket packet)
        {
            var token = (packet.OriginPeerId, packet.LeverPulseToken);
            if (!_appliedLeverPulseTokens.Add(token)) return;
            _appliedLeverPulseTokenOrder.Enqueue(token);
            while (_appliedLeverPulseTokenOrder.Count > MaxAppliedLeverPulseTokens)
                _appliedLeverPulseTokens.Remove(_appliedLeverPulseTokenOrder.Dequeue());
        }

        private bool SendCosmeticPacket(WorldEventPacket packet)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        // ---- Paced catch-up replay of the current room's cosmetic history ----
        // Sending the whole room history synchronously from UpdateCosmeticCatchUp fired one
        // reliable packet per recorded cut (grass alone can be hundreds). The transport
        // silently drops reliable packets past its 512 window, losing part of the replay.
        // The queue is drained a few packets per tick while the backlog is low, like
        // PumpWorldReplay does for permanent world events.

        private sealed class CosmeticReplay
        {
            public readonly Queue<(WorldEventType EventType, ulong ObjectKey)> Order = new();
            public readonly Dictionary<(WorldEventType, ulong), WorldEventPacket> Items = new();
            public float NextSendTime;

            public void Enqueue(WorldEventPacket packet)
            {
                var key = (packet.EventType, packet.ObjectKey);
                if (!Items.ContainsKey(key)) Order.Enqueue(key);
                Items[key] = packet;
            }

            public void Clear()
            {
                Order.Clear();
                Items.Clear();
                NextSendTime = 0f;
            }
        }

        private readonly CosmeticReplay _cosmeticReplay = new();

        private void PumpCosmeticReplay()
        {
            if (_cosmeticReplay.Items.Count == 0) return;
            if (Time.unscaledTime < _cosmeticReplay.NextSendTime) return;

            var transport = _plugin?.ActiveTransport;
            if (transport == null) return;

            if (transport.ReliableBacklogCount >= ReplayBacklogThreshold)
            {
                _cosmeticReplay.NextSendTime = Time.unscaledTime + 0.05f;
                return;
            }

            for (int i = 0; i < ReplayBatchSize && _cosmeticReplay.Items.Count > 0; i++)
            {
                var key = _cosmeticReplay.Order.Peek();
                var stored = _cosmeticReplay.Items[key];
                var packet = new WorldEventPacket
                {
                    Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    ObjectKey = stored.ObjectKey,
                    OriginScene = stored.OriginScene,
                    EventType = stored.EventType,
                    PositionX = stored.PositionX,
                    PositionY = stored.PositionY,
                    // Keep the lever revision/token of a retried pulse or state action.
                    StateRevision = stored.StateRevision,
                    OriginPeerId = stored.OriginPeerId
                };

                if (!SendCosmeticPacket(packet))
                {
                    // Backpressure or a refused send: keep the item and retry shortly.
                    _cosmeticReplay.NextSendTime = Time.unscaledTime + 0.05f;
                    return;
                }

                _cosmeticReplay.Order.Dequeue();
                _cosmeticReplay.Items.Remove(key);

                if (transport.ReliableBacklogCount >= ReplayBacklogThreshold)
                    break;
            }

            _cosmeticReplay.NextSendTime = Time.unscaledTime + 0.02f;
        }

        // ---- Cosmetic replay history (per current room instance) ----
        // Cleared whenever the local player (re)loads a scene and on a save switch: the game
        // respawns cosmetic destructibles on room reload, so the history only describes the
        // live instance of the room the local player is currently in.

        private const int MaxCosmeticHistory = 2048;
        private readonly Dictionary<(WorldEventType, ulong), WorldEventPacket> _cosmeticHistory =
            new Dictionary<(WorldEventType, ulong), WorldEventPacket>();
        private readonly Queue<(WorldEventType, ulong)> _cosmeticHistoryOrder =
            new Queue<(WorldEventType, ulong)>();

        private void RecordCosmeticHistory(WorldEventPacket packet)
        {
            var key = (packet.EventType, packet.ObjectKey);
            if (!_cosmeticHistory.ContainsKey(key))
            {
                while (_cosmeticHistory.Count >= MaxCosmeticHistory && _cosmeticHistoryOrder.Count > 0)
                {
                    var oldest = _cosmeticHistoryOrder.Dequeue();
                    if (_cosmeticHistory.Remove(oldest)) break;
                }
                _cosmeticHistoryOrder.Enqueue(key);
            }
            _cosmeticHistory[key] = packet;
        }

        private void ClearCosmeticHistory()
        {
            _cosmeticHistory.Clear();
            _cosmeticHistoryOrder.Clear();
            _cosmeticReplay.Clear();
        }

        /// <summary>
        /// Drops the replayable lever pulse/state records and applied-pulse tokens (session
        /// reset). Room changes deliberately keep them: they are what lets a peer entering
        /// the room later receive the lever pull.
        /// </summary>
        private void ClearReplayableLeverRecords()
        {
            _leverPulses.Clear();
            _leverPulseOrder.Clear();
            _leverStateActions.Clear();
            _leverStateActionOrder.Clear();
            _appliedLeverPulseTokens.Clear();
            _appliedLeverPulseTokenOrder.Clear();
        }

        // Cosmetic events received while the sender's room is not loaded locally (for
        // example the host pulled a lever in a room the guest has not entered yet). They
        // are replayed once the local player enters OriginScene instead of being dropped.
        private const int MaxPendingCosmeticEvents = 512;
        // Cosmetic events in their own room get only a couple of retries: the object is
        // normally there immediately, and if it is not it was already used up (the component
        // is destroyed or disabled after the first cut/pickup).
        private const int MaxPendingCosmeticAttempts = 3;
        private readonly Dictionary<(WorldEventType, ulong), WorldEventPacket> _pendingCosmeticEvents =
            new Dictionary<(WorldEventType, ulong), WorldEventPacket>();
        private readonly Queue<(WorldEventType, ulong)> _pendingCosmeticOrder =
            new Queue<(WorldEventType, ulong)>();
        private readonly Dictionary<(WorldEventType, ulong), int> _pendingCosmeticAttempts =
            new Dictionary<(WorldEventType, ulong), int>();
        private float _pendingCosmeticRetryAt;

        private void CachePendingCosmeticEvent(WorldEventPacket packet)
        {
            var key = (packet.EventType, packet.ObjectKey);
            if (!_pendingCosmeticEvents.ContainsKey(key))
            {
                while (_pendingCosmeticEvents.Count >= MaxPendingCosmeticEvents &&
                       _pendingCosmeticOrder.Count > 0)
                {
                    var oldest = _pendingCosmeticOrder.Dequeue();
                    if (_pendingCosmeticEvents.Remove(oldest))
                    {
                        _pendingCosmeticAttempts.Remove(oldest);
                        break;
                    }
                }
                _pendingCosmeticOrder.Enqueue(key);
                _pendingCosmeticAttempts.Remove(key);
            }
            _pendingCosmeticEvents[key] = packet;
            _pendingCosmeticRetryAt = Math.Min(_pendingCosmeticRetryAt, Time.unscaledTime + 0.25f);
        }

        private void ClearPendingCosmeticEvents()
        {
            _pendingCosmeticEvents.Clear();
            _pendingCosmeticOrder.Clear();
            _pendingCosmeticAttempts.Clear();
            _pendingCosmeticRetryAt = 0f;
        }

        private void PumpPendingCosmeticEvents()
        {
            if (_pendingCosmeticEvents.Count == 0) return;
            if (Time.unscaledTime < _pendingCosmeticRetryAt) return;

            string activeScene = SceneManager.GetActiveScene().name;
            List<(WorldEventType, ulong)>? applied = null;
            List<(WorldEventType, ulong)>? dropped = null;
            foreach (var pair in _pendingCosmeticEvents)
            {
                if (!pair.Value.TargetsScene(activeScene)) continue;

                if (TryApplyCosmeticWorldEvent(pair.Value))
                {
                    if (!pair.Value.IsNonHistoryLeverEvent) RecordCosmeticHistory(pair.Value);
                    if (pair.Value.IsTransientLeverPulse)
                    {
                        RememberAppliedLeverPulse(pair.Value);
                        if (_plugin?.SessionState?.IsHost == true) RememberLeverPulse(pair.Value);
                    }
                    else if (pair.Value.IsLeverStateAction && _plugin?.SessionState?.IsHost == true)
                    {
                        RememberLeverStateAction(pair.Value);
                    }
                    if (_plugin?.SessionState?.IsHost == true && !IsOwnOrigin(pair.Value.OriginPeerId))
                        RelayGuestCosmeticWorldChangeOnHost(pair.Value);
                    (applied ??= new List<(WorldEventType, ulong)>()).Add(pair.Key);
                    continue;
                }

                _pendingCosmeticAttempts.TryGetValue(pair.Key, out int attempts);
                attempts++;
                // A one-shot lever pulse waits for its room/object much longer than the other
                // cosmetic events: nobody knows when the peer enters the room it belongs to,
                // and dropping it after three tries (~0.75 s) lost the lever for good.
                int attemptLimit = pair.Value.IsTransientLeverPulse
                    ? MaxPendingLeverPulseAttempts
                    : MaxPendingCosmeticAttempts;
                if (attempts > attemptLimit)
                {
                    // The object is not in the scene the event belongs to: it was already cut,
                    // taken or destroyed. Remember the event so a repeated catch-up replay of
                    // the same room history does not scan the scene for it again.
                    if (!pair.Value.IsNonHistoryLeverEvent) RecordCosmeticHistory(pair.Value);
                    (dropped ??= new List<(WorldEventType, ulong)>()).Add(pair.Key);
                    SilksongCoopPlugin.LogInfo(
                        $"[EnemySync] Dropping pending cosmetic event {pair.Value.EventType}:{pair.Value.ObjectKey} after {attempts} attempts (object not present)");
                }
                else
                {
                    _pendingCosmeticAttempts[pair.Key] = attempts;
                }
            }

            if (applied != null)
            {
                for (int i = 0; i < applied.Count; i++)
                {
                    _pendingCosmeticEvents.Remove(applied[i]);
                    _pendingCosmeticAttempts.Remove(applied[i]);
                }
            }
            if (dropped != null)
            {
                for (int i = 0; i < dropped.Count; i++)
                {
                    _pendingCosmeticEvents.Remove(dropped[i]);
                    _pendingCosmeticAttempts.Remove(dropped[i]);
                }
            }
            if (_pendingCosmeticEvents.Count == 0) ClearPendingCosmeticEvents();
            else if (applied == null && dropped == null) _pendingCosmeticRetryAt = Time.unscaledTime + 1f;
            else _pendingCosmeticRetryAt = Time.unscaledTime + 0.25f;
        }

        private static readonly System.Reflection.FieldInfo? GateIsClosedField =
            AccessTools.Field(typeof(Gate), "isClosed");

        /// <summary>
        /// A remote peer just entered the local scene: immediately re-sync the room for them.
        /// Re-broadcasts the local room's cosmetic state (levers, vines, sacs, plates, closed
        /// gates, recorded cuts — see <see cref="UpdateCosmeticCatchUp"/>), and on the host also
        /// re-sends this scene's recorded permanent world events to that peer and forces an enemy
        /// snapshot reconcile. This is the "late into the room" path (the old catch-up only ran
        /// when the local player changed scenes or a peer connected).
        /// </summary>
        public void OnRemotePeerEnteredLocalScene(NetworkPeerId peer)
        {
            try
            {
                if (_plugin?.SessionState?.IsConnected != true) return;

                ScheduleCosmeticCatchUp(0.25f);

                if (_plugin.SessionState.IsHost == true)
                {
                    string scene = SceneManager.GetActiveScene().name;
                    QueueSceneWorldReplayForPeer(peer, scene);
                    SendScenePersistentStateToPeer(peer, scene);
                    RequestForceReconcile();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] OnRemotePeerEnteredLocalScene failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Host: queues the recorded permanent world events (broken breakables, opened gates) that
        /// belong to <paramref name="sceneName"/> for one peer. Permanent events received while the
        /// peer was in another room may have been dropped from its pending queue, so a late room
        /// entry re-sends the scene's records; the receiver's revision ledger ignores duplicates.
        /// </summary>
        private void QueueSceneWorldReplayForPeer(NetworkPeerId peer, string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return;

            WorldReplay? replay = null;
            void EnsureReplay()
            {
                if (replay != null) return;
                if (!_peerWorldReplays.TryGetValue(peer, out replay))
                {
                    replay = new WorldReplay { NextSendTime = Time.unscaledTime + 0.05f };
                    _peerWorldReplays[peer] = replay;
                }
                else
                {
                    replay.NextSendTime = Math.Min(replay.NextSendTime, Time.unscaledTime + 0.05f);
                }
            }

            foreach (var stored in _worldEvents.Values)
            {
                if (!string.Equals(stored.OriginScene, sceneName, StringComparison.Ordinal)) continue;
                EnsureReplay();
                replay!.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }
            // One-shot lever pulses (doesNotActivate levers, e.g. every Greymoor Lever) and
            // scripted lever state actions are not in _worldEvents: resend this room's records
            // to the peer entering it. The receiver dedupes pulses by their token.
            foreach (var stored in _leverPulses.Values)
            {
                if (!string.Equals(stored.OriginScene, sceneName, StringComparison.Ordinal)) continue;
                EnsureReplay();
                replay!.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }
            foreach (var stored in _leverStateActions.Values)
            {
                if (!string.Equals(stored.OriginScene, sceneName, StringComparison.Ordinal)) continue;
                EnsureReplay();
                replay!.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }
        }

        /// <summary>
        /// Host: sends the already-activated persistent items of the current room to one
        /// peer. Without this, levers/doors the host had already used before the co-op
        /// session (or before the guest entered the room) were never replicated because
        /// the 1 Hz poll seeds their values silently.
        /// </summary>
        private void SendScenePersistentStateToPeer(NetworkPeerId peer, string sceneName)
        {
            try
            {
                EnsurePersistentIndex();
                if (_boolItems != null)
                {
                    foreach (var pair in _boolItems)
                    {
                        var item = pair.Value;
                        if (item == null || !item.HasLoadedValue || !item.GetCurrentValue()) continue;
                        var packet = new PersistentStatePacket
                        {
                            Header = new PacketHeader(PacketType.PersistentState, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                            ItemKey = pair.Key,
                            ValueType = PersistentValueType.Bool,
                            Value = 1,
                            StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                            OriginPeerId = _revisionOrigin
                        };
                        SendPersistentPacket(packet, target: peer);
                    }
                }
                if (_intItems != null)
                {
                    foreach (var pair in _intItems)
                    {
                        var item = pair.Value;
                        if (item == null || !item.HasLoadedValue) continue;
                        int value = item.GetCurrentValue();
                        if (value == 0) continue;
                        var packet = new PersistentStatePacket
                        {
                            Header = new PacketHeader(PacketType.PersistentState, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                            ItemKey = pair.Key,
                            ValueType = PersistentValueType.Int,
                            Value = value,
                            StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                            OriginPeerId = _revisionOrigin
                        };
                        SendPersistentPacket(packet, target: peer);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] SendScenePersistentStateToPeer failed for '{sceneName}': {ex.Message}");
            }
        }

        /// <summary>Schedules a one-shot broadcast of already-popped cosmetic objects in the current scene.</summary>
        public void ScheduleCosmeticCatchUp(float delay = 1.0f)
        {
            float due = Time.unscaledTime + Mathf.Max(0f, delay);
            if (_cosmeticCatchUpAt <= 0f || due < _cosmeticCatchUpAt) _cosmeticCatchUpAt = due;
        }

        private void UpdateCosmeticCatchUp()
        {
            if (_cosmeticCatchUpAt <= 0f || Time.unscaledTime < _cosmeticCatchUpAt) return;
            _cosmeticCatchUpAt = 0f;
            if (_plugin?.SessionState?.IsConnected != true) return;
            try
            {
                // Late joiners / players entering a room where a lever was already pulled or a
                // vine/sac already popped: replay the current active state of this scene.
                //
                // One-shot lever pulses (doesNotActivate) and scripted lever state actions never
                // show up in the activated scan below, so resend this room's records too. The
                // receiving side dedupes pulses by their token and state actions are replaceable.
                string recordedScene = SceneManager.GetActiveScene().name;
                foreach (var pair in _leverPulses)
                {
                    if (string.Equals(pair.Key.Scene, recordedScene, StringComparison.Ordinal))
                        SendCosmeticPacket(pair.Value);
                }
                foreach (var pair in _leverStateActions)
                {
                    if (string.Equals(pair.Key.Scene, recordedScene, StringComparison.Ordinal))
                        SendCosmeticPacket(pair.Value);
                }

                Lever[] levers;
                try { levers = UnityEngine.Object.FindObjectsByType<Lever>(FindObjectsSortMode.None); } catch { levers = Array.Empty<Lever>(); }
                for (int i = 0; i < levers.Length; i++)
                {
                    var lever = levers[i];
                    if (lever == null || !lever.gameObject.activeInHierarchy) continue;
                    if (AccessTools.Field(typeof(Lever), "activated")?.GetValue(lever) is bool active && active)
                        OnLocalCosmeticWorldEvent(WorldEventType.LeverActivated, lever.transform);
                }

                Lever_tk2d[] tk2dLevers;
                try { tk2dLevers = UnityEngine.Object.FindObjectsByType<Lever_tk2d>(FindObjectsSortMode.None); } catch { tk2dLevers = Array.Empty<Lever_tk2d>(); }
                for (int i = 0; i < tk2dLevers.Length; i++)
                {
                    var lever = tk2dLevers[i];
                    if (lever == null || !lever.gameObject.activeInHierarchy) continue;
                    if (ReadBoolComponentField(lever, typeof(Lever_tk2d), "activated"))
                        OnLocalCosmeticWorldEvent(WorldEventType.LeverActivated, lever.transform);
                }

                BridgeLever[] bridgeLevers;
                try { bridgeLevers = UnityEngine.Object.FindObjectsByType<BridgeLever>(FindObjectsSortMode.None); } catch { bridgeLevers = Array.Empty<BridgeLever>(); }
                for (int i = 0; i < bridgeLevers.Length; i++)
                {
                    var lever = bridgeLevers[i];
                    if (lever == null || !lever.gameObject.activeInHierarchy) continue;
                    if (ReadBoolComponentField(lever, typeof(BridgeLever), "activated"))
                        OnLocalCosmeticWorldEvent(WorldEventType.LeverActivated, lever.transform);
                }

                BreakableInfectedVine[] vines;
                try { vines = UnityEngine.Object.FindObjectsByType<BreakableInfectedVine>(FindObjectsSortMode.None); } catch { vines = Array.Empty<BreakableInfectedVine>(); }
                for (int i = 0; i < vines.Length; i++)
                {
                    var vine = vines[i];
                    if (vine == null || !vine.gameObject.activeInHierarchy) continue;
                    if (AccessTools.Field(typeof(BreakableInfectedVine), "activated")?.GetValue(vine) is bool active && active)
                        OnLocalCosmeticWorldEvent(WorldEventType.InfectedVinePopped, vine.transform);
                }

                BreakableObject[] objects;
                try { objects = UnityEngine.Object.FindObjectsByType<BreakableObject>(FindObjectsSortMode.None); } catch { objects = Array.Empty<BreakableObject>(); }
                for (int i = 0; i < objects.Length; i++)
                {
                    var obj = objects[i];
                    if (obj == null || !obj.gameObject.activeInHierarchy) continue;
                    if (AccessTools.Field(typeof(BreakableObject), "activated")?.GetValue(obj) is bool active && active)
                        OnLocalCosmeticWorldEvent(WorldEventType.BreakableObjectCut, obj.transform);
                }

                // Cut vine platforms: after Cut() disables its visuals the component may sit
                // on an inactive object, so include inactive objects in the scan.
                SuspendedPlatformCut[] platformCuts;
                try { platformCuts = UnityEngine.Object.FindObjectsByType<SuspendedPlatformCut>(FindObjectsInactive.Include, FindObjectsSortMode.None); }
                catch { platformCuts = Array.Empty<SuspendedPlatformCut>(); }
                for (int i = 0; i < platformCuts.Length; i++)
                {
                    var cut = platformCuts[i];
                    if (cut == null) continue;
                    if (SuspendedPlatformCutActivatedField?.GetValue(cut) is bool active && active)
                        OnLocalCosmeticWorldEvent(WorldEventType.SuspendedPlatformCut, cut.transform);
                }

                PersistentPressurePlate[] plates;
                try { plates = UnityEngine.Object.FindObjectsByType<PersistentPressurePlate>(FindObjectsSortMode.None); } catch { plates = Array.Empty<PersistentPressurePlate>(); }
                for (int i = 0; i < plates.Length; i++)
                {
                    var plate = plates[i];
                    if (plate == null || !plate.gameObject.activeInHierarchy) continue;
                    if (AccessTools.Field(typeof(PersistentPressurePlate), "activated")?.GetValue(plate) is bool plateActive && plateActive)
                        OnLocalCosmeticWorldEvent(WorldEventType.PressurePlateActivated, plate.transform);
                }

                InfectedBurstSmall[] smalls;
                try { smalls = UnityEngine.Object.FindObjectsByType<InfectedBurstSmall>(FindObjectsSortMode.None); } catch { smalls = Array.Empty<InfectedBurstSmall>(); }
                for (int i = 0; i < smalls.Length; i++)
                {
                    var burst = smalls[i];
                    if (burst == null || !burst.gameObject.activeInHierarchy) continue;
                    if (burst.circleCollider != null && !burst.circleCollider.enabled)
                        OnLocalCosmeticWorldEvent(WorldEventType.InfectedBurstSmallPopped, burst.transform);
                }

                InfectedBurstLarge[] larges;
                try { larges = UnityEngine.Object.FindObjectsByType<InfectedBurstLarge>(FindObjectsSortMode.None); } catch { larges = Array.Empty<InfectedBurstLarge>(); }
                for (int i = 0; i < larges.Length; i++)
                {
                    var burst = larges[i];
                    if (burst == null || !burst.gameObject.activeInHierarchy) continue;
                    if (burst.circleCollider != null && !burst.circleCollider.enabled)
                        OnLocalCosmeticWorldEvent(WorldEventType.InfectedBurstLargePopped, burst.transform);
                }

                Gate[] gates;
                try { gates = UnityEngine.Object.FindObjectsByType<Gate>(FindObjectsSortMode.None); } catch { gates = Array.Empty<Gate>(); }
                for (int i = 0; i < gates.Length; i++)
                {
                    var gate = gates[i];
                    if (gate == null || !gate.gameObject.activeInHierarchy) continue;
                    if (GateIsClosedField?.GetValue(gate) is bool closed && closed)
                        OnLocalCosmeticWorldEvent(WorldEventType.GateClosed, gate.transform);
                }

                // Replay the room's recorded history: covers states that cannot be enumerated
                // anymore because the object is gone or changed (cut grass, one-shot pickups/
                // pops). Gate closes are skipped here: the current gate state is enumerated
                // above via isClosed, and replaying an old close could fight a newer open.
                // The history is queued and paced by PumpCosmeticReplay: sending it all at
                // once overflowed the reliable window in rooms with many recorded cuts.
                string activeSceneName = SceneManager.GetActiveScene().name;
                if (_cosmeticHistory.Count > 0)
                {
                    ulong localPeer = _plugin.ActiveTransport?.LocalPeerId.Value ?? 0UL;
                    if (localPeer != 0UL)
                    {
                        foreach (var stored in _cosmeticHistory.Values)
                        {
                            if (stored.EventType == WorldEventType.GateClosed) continue;
                            if (!string.Equals(stored.OriginScene, activeSceneName, StringComparison.Ordinal)) continue;
                            _cosmeticReplay.Enqueue(new WorldEventPacket
                            {
                                ObjectKey = stored.ObjectKey,
                                OriginScene = stored.OriginScene,
                                EventType = stored.EventType,
                                PositionX = stored.PositionX,
                                PositionY = stored.PositionY,
                                StateRevision = 0,
                                OriginPeerId = localPeer
                            });
                        }
                        if (_cosmeticReplay.NextSendTime <= 0f)
                            _cosmeticReplay.NextSendTime = Time.unscaledTime;
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Cosmetic catch-up failed: {ex.Message}");
            }
        }
        private bool TryApplyCosmeticWorldEvent(WorldEventPacket packet)
        {
            try
            {
                if (!packet.TargetsScene(SceneManager.GetActiveScene().name)) return false;
                switch (packet.EventType)
                {
                    case WorldEventType.InfectedVinePopped:
                        return ApplyInfectedVinePop(packet);
                    case WorldEventType.BreakableObjectCut:
                        return ApplyBreakableObjectCut(packet);
                    case WorldEventType.InfectedBurstSmallPopped:
                        return ApplyInfectedBurstSmallPop(packet);
                    case WorldEventType.InfectedBurstLargePopped:
                        return ApplyInfectedBurstLargePop(packet);
                    case WorldEventType.LeverActivated:
                        return ApplyLeverActivated(packet);
                    case WorldEventType.CollectablePickupTaken:
                        return ApplyCollectablePickupTaken(packet);
                    case WorldEventType.PressurePlateActivated:
                        return ApplyPressurePlateActivated(packet);
                    case WorldEventType.GateClosed:
                        return ApplyGateClosed(packet);
                    case WorldEventType.GrassCutDone:
                        return ApplyGrassCut(packet);
                    case WorldEventType.SuspendedPlatformCut:
                        return ApplySuspendedPlatformCut(packet);
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying cosmetic world event {packet.EventType}: {ex.Message}");
                return false;
            }
        }

        private static readonly System.Reflection.MethodInfo? PressurePlateActivateMethod =
            AccessTools.Method(typeof(PersistentPressurePlate), "Activate", Type.EmptyTypes);
        private static readonly System.Reflection.FieldInfo? GateActivatedField =
            AccessTools.Field(typeof(Gate), "activated");

        private bool ApplyPressurePlateActivated(WorldEventPacket packet)
        {
            var plate = FindCosmeticTarget<PersistentPressurePlate>(packet);
            if (plate == null) return false;
            if (AccessTools.Field(typeof(PersistentPressurePlate), "activated")?.GetValue(plate) is bool already && already) return true;
            if (PressurePlateActivateMethod == null) return false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    // Run the game's own Activate(): opens connected gates, sends OPEN to fsmGates,
                    // saves persistent state/persists the playerDataBool and fires OnActivate.
                    PressurePlateActivateMethod.Invoke(plate, null);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying remote pressure plate: {ex.Message}");
                return false;
            }
            return true;
        }

        private bool ApplyGateClosed(WorldEventPacket packet)
        {
            var gate = FindCosmeticTarget<Gate>(packet);
            if (gate == null) return false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    // Close() -> DoClose() only closes an activated gate and clears `activated`;
                    // do the same directly so a plain ForceClose caller is mirrored too.
                    GateActivatedField?.SetValue(gate, false);
                    gate.ForceClose();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying remote gate close: {ex.Message}");
                return false;
            }
            return true;
        }
        private static readonly System.Reflection.MethodInfo? CollectableDoPickupActionMethod =
            AccessTools.Method(typeof(CollectableItemPickup), "DoPickupAction", new[] { typeof(bool) });

        private bool ApplyCollectablePickupTaken(WorldEventPacket packet)
        {
            if ((_plugin?.SessionSaveSharing & SilksongCoop.Core.Protocol.Packets.SaveSharing.Inventory) == 0) return true;
            var pickup = FindCosmeticTarget<CollectableItemPickup>(packet);
            if (pickup == null) return false;
            if (CollectableDoPickupActionMethod == null) return false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    // Mirrors the local pickup: grants the item (shared inventory) and hides the
                    // pickup visuals without broadcasting it back (RemoteApplyScope is active).
                    CollectableDoPickupActionMethod.Invoke(pickup, new object[] { false });
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying remote pickup {packet.ObjectKey}: {ex.Message}");
                return false;
            }
            return true;
        }
        private static readonly System.Reflection.FieldInfo? LeverPlayerDataBoolField =
            AccessTools.Field(typeof(Lever), "playerDataBool");
        private static readonly System.Reflection.FieldInfo? LeverTk2dActivatedField =
            AccessTools.Field(typeof(Lever_tk2d), "activated");
        private static readonly System.Reflection.FieldInfo? LeverTk2dSetBoolField =
            AccessTools.Field(typeof(Lever_tk2d), "setPlayerDataBool");
        private static readonly System.Reflection.FieldInfo? LeverTk2dConnectedGatesField =
            AccessTools.Field(typeof(Lever_tk2d), "connectedGates");
        private static readonly System.Reflection.FieldInfo? LeverTk2dFsmGatesField =
            AccessTools.Field(typeof(Lever_tk2d), "fsmGates");
        private static readonly System.Reflection.FieldInfo? LeverTk2dFsmActivateEventField =
            AccessTools.Field(typeof(Lever_tk2d), "fsmActivateEvent");
        private static readonly System.Reflection.FieldInfo? LeverTk2dCamLocksField =
            AccessTools.Field(typeof(Lever_tk2d), "camLocks");
        private static readonly System.Reflection.FieldInfo? LeverTk2dActivatedTinkerField =
            AccessTools.Field(typeof(Lever_tk2d), "activatedTinker");
        private static readonly System.Reflection.FieldInfo? LeverTk2dActiveColliderField =
            AccessTools.Field(typeof(Lever_tk2d), "activeCollider");
        private static readonly System.Reflection.FieldInfo? LeverTk2dEffectsField =
            AccessTools.Field(typeof(Lever_tk2d), "effects");
        private static readonly System.Reflection.FieldInfo? LeverTk2dCustomGateActivatedField =
            AccessTools.Field(typeof(Lever_tk2d), "CustomGateActivated");
        private static readonly System.Reflection.FieldInfo? BridgeLeverActivatedField =
            AccessTools.Field(typeof(BridgeLever), "activated");
        private static readonly System.Reflection.FieldInfo? BridgeLeverPlayerDataBoolField =
            AccessTools.Field(typeof(BridgeLever), "playerDataBool");
        private static readonly System.Reflection.FieldInfo? BridgeLeverBridgeColliderField =
            AccessTools.Field(typeof(BridgeLever), "bridgeCollider");
        private static readonly System.Reflection.FieldInfo? BridgeLeverSectionsField =
            AccessTools.Field(typeof(BridgeLever), "sections");
        private static readonly System.Reflection.FieldInfo? BridgeLeverAnimField =
            AccessTools.Field(typeof(BridgeLever), "anim");
        private static readonly System.Reflection.FieldInfo? LeverCanHitTriggerField =
            AccessTools.Field(typeof(Lever), "canHitTrigger");
        private static readonly System.Reflection.FieldInfo? LeverTk2dCanHitTriggerField =
            AccessTools.Field(typeof(Lever_tk2d), "canHitTrigger");
        private static readonly System.Reflection.MethodInfo? LeverExecuteMethod =
            AccessTools.Method(typeof(Lever), "Execute", Type.EmptyTypes);
        private static readonly System.Reflection.MethodInfo? LeverTk2dExecuteMethod =
            AccessTools.Method(typeof(Lever_tk2d), "Execute", Type.EmptyTypes);

        private static bool ReadBoolComponentField(object instance, Type type, string fieldName)
        {
            try
            {
                var field = AccessTools.Field(type, fieldName);
                return field != null && field.GetValue(instance) is bool value && value;
            }
            catch { return false; }
        }

        private static string? ReadStringComponentField(object instance, Type type, string fieldName)
        {
            try { return AccessTools.Field(type, fieldName)?.GetValue(instance) as string; }
            catch { return null; }
        }

        private bool ApplyLeverActivated(WorldEventPacket packet)
        {
            if (packet.IsLeverStateAction) return ApplyLeverStateAction(packet);
            // Exact object-key match first, then the proximity fallback shared with the
            // other cosmetic events. Lever_tk2d/BridgeLever are separate components that
            // the original Lever-only handler never resolved (so those events were lost).
            var lever = FindCosmeticTarget<Lever>(packet, exactOnly: true);
            if (lever != null) { ActivateLever(lever); return true; }
            var tk2d = FindCosmeticTarget<Lever_tk2d>(packet, exactOnly: true);
            if (tk2d != null) { ActivateLeverTk2d(tk2d); return true; }
            var bridge = FindCosmeticTarget<BridgeLever>(packet, exactOnly: true);
            if (bridge != null) { ActivateBridgeLever(bridge); return true; }

            lever = FindCosmeticTarget<Lever>(packet);
            if (lever != null) { ActivateLever(lever); return true; }
            tk2d = FindCosmeticTarget<Lever_tk2d>(packet);
            if (tk2d != null) { ActivateLeverTk2d(tk2d); return true; }
            bridge = FindCosmeticTarget<BridgeLever>(packet);
            if (bridge != null) { ActivateBridgeLever(bridge); return true; }
            return false;
        }

        /// <summary>
        /// Applies a scripted lever/lever-group state action transported in StateRevision
        /// of LeverActivated (Lever.SetActivatedInert*, JoinedLevers group methods).
        /// Mirrors the local call inside RemoteApplyScope so the local hook does not echo.
        /// </summary>
        private bool ApplyLeverStateAction(WorldEventPacket packet)
        {
            try
            {
                uint revision = packet.LeverRevisionCode;
                if (revision == WorldEventPacket.LeverSetActivatedRevision)
                {
                    var scripted = FindCosmeticTarget<Lever>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<Lever>(packet);
                    if (scripted == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        scripted.SetActivated();
                    }
                    return true;
                }
                if (revision >= WorldEventPacket.LeverInertOnRevision &&
                    revision <= WorldEventPacket.LeverInertAnimOffRevision)
                {
                    var lever = FindCosmeticTarget<Lever>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<Lever>(packet);
                    if (lever == null) return false;
                    bool value = revision == WorldEventPacket.LeverInertOnRevision ||
                                 revision == WorldEventPacket.LeverInertAnimOnRevision;
                    bool withAnim = revision == WorldEventPacket.LeverInertAnimOnRevision ||
                                    revision == WorldEventPacket.LeverInertAnimOffRevision;
                    using (RemoteApplyScope.Begin())
                    {
                        if (withAnim) lever.SetActivatedInertWithAnim(value);
                        else lever.SetActivatedInert(value);
                    }
                    return true;
                }

                if (revision >= WorldEventPacket.JoinedLeversActivateRevision &&
                    revision <= WorldEventPacket.JoinedLeversPlayHitAnimRevision)
                {
                    var group = FindCosmeticTarget<JoinedLevers>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<JoinedLevers>(packet);
                    if (group == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        switch (revision)
                        {
                            case WorldEventPacket.JoinedLeversActivateRevision:
                                group.SetLeversActivated();
                                break;
                            case WorldEventPacket.JoinedLeversForceActivateRevision:
                                group.ForceActivateLevers();
                                break;
                            case WorldEventPacket.JoinedLeversResetRevision:
                                group.ResetLevers();
                                break;
                            case WorldEventPacket.JoinedLeversForceResetRevision:
                                group.ForceResetLevers();
                                break;
                            case WorldEventPacket.JoinedLeversPlayHitAnimRevision:
                                group.PlayHitAnim();
                                break;
                            default:
                                return false;
                        }
                    }
                    return true;
                }

                if (revision >= WorldEventPacket.UnlockableOpenRevision)
                    return ApplyWorldActivatorAction(packet, revision);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying lever state action {packet.StateRevision}: {ex.Message}");
            }
            return false;
        }

        /// <summary>
        /// Applies a generic world-activator action (unlockable Open/Opened, ActivatingBase,
        /// trapdoor, temp gate, persistent activator, simple button, pressure plates, binary
        /// switcher, harpoon ring, crank plat, bell shrine group/gate lock, trap bridge, cog
        /// cylinder, dial door bridge, boss statue lever) through the game's own method inside
        /// RemoteApplyScope so the local hooks do not echo it back.
        /// </summary>
        private bool ApplyWorldActivatorAction(WorldEventPacket packet, uint revision)
        {
            uint arg = packet.WorldActionArg;
            switch (revision)
            {
                case WorldEventPacket.UnlockableOpenRevision:
                case WorldEventPacket.UnlockableOpenedRevision:
                {
                    var unlockable = FindCosmeticTarget<UnlockablePropBase>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<UnlockablePropBase>(packet);
                    if (unlockable == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if (revision == WorldEventPacket.UnlockableOpenRevision) unlockable.Open();
                        else unlockable.Opened();
                    }
                    return true;
                }
                case WorldEventPacket.ActivatingBaseSetActiveRevision:
                {
                    var activating = FindCosmeticTarget<ActivatingBase>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<ActivatingBase>(packet);
                    if (activating == null) return false;
                    bool value = (arg & 1u) != 0;
                    bool isInstant = (arg & 2u) != 0;
                    using (RemoteApplyScope.Begin()) activating.SetActive(value, isInstant);
                    return true;
                }
                case WorldEventPacket.TrapdoorOpenRevision:
                case WorldEventPacket.TrapdoorCloseRevision:
                {
                    var trapdoor = FindCosmeticTarget<Trapdoor>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<Trapdoor>(packet);
                    if (trapdoor == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if (revision == WorldEventPacket.TrapdoorCloseRevision)
                        {
                            trapdoor.CloseDoorCustom();
                        }
                        else
                        {
                            int direction = (int)(arg & 0xFFu) - 128;
                            bool custom = (arg & 0x100u) != 0;
                            bool silent = (arg & 0x200u) != 0;
                            if (custom) trapdoor.OpenDoorCustom(direction);
                            else if (silent) trapdoor.OpenDoorCustomSilent(direction);
                            else trapdoor.OpenDoor(direction);
                        }
                    }
                    return true;
                }
                case WorldEventPacket.TempGateBrokenRevision:
                {
                    var tempGate = FindCosmeticTarget<TempGate>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<TempGate>(packet);
                    if (tempGate == null) return false;
                    using (RemoteApplyScope.Begin()) tempGate.SetBroken();
                    return true;
                }
                case WorldEventPacket.PersistentActivatorActivateRevision:
                {
                    var activator = FindCosmeticTarget<PersistentActivator>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<PersistentActivator>(packet);
                    if (activator == null) return false;
                    using (RemoteApplyScope.Begin()) activator.Activate();
                    return true;
                }
                case WorldEventPacket.SimpleButtonDepressedRevision:
                case WorldEventPacket.SimpleButtonUnlockActivateRevision:
                {
                    var button = FindCosmeticTarget<SimpleButton>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<SimpleButton>(packet);
                    if (button == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if (revision == WorldEventPacket.SimpleButtonUnlockActivateRevision)
                        {
                            button.UnlockActivate();
                        }
                        else
                        {
                            bool value = (arg & 1u) != 0;
                            AccessTools.Method(typeof(SimpleButton), "SetDepressed", new[] { typeof(bool) })
                                ?.Invoke(button, new object[] { value });
                        }
                    }
                    return true;
                }
                case WorldEventPacket.TempPressurePlatePressRevision:
                case WorldEventPacket.TempPressurePlateRaiseRevision:
                {
                    bool press = revision == WorldEventPacket.TempPressurePlatePressRevision;
                    var tempPlate = FindCosmeticTarget<TempPressurePlate>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<TempPressurePlate>(packet);
                    if (tempPlate != null)
                    {
                        using (RemoteApplyScope.Begin())
                        {
                            if (press)
                            {
                                // StartDrop(true) plays the drop animation, calls Activate()
                                // (fires the Activated event: connected TempGates open) and
                                // the received-event callbacks, exactly like a local press.
                                AccessTools.Method(typeof(PressurePlateBase), "StartDrop", new[] { typeof(bool) })
                                    ?.Invoke(tempPlate, new object[] { true });
                            }
                            else
                            {
                                tempPlate.Deactivate(0f);
                            }
                        }
                        return true;
                    }
                    var trapPlate = FindCosmeticTarget<TrapPressurePlate>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<TrapPressurePlate>(packet);
                    if (trapPlate == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        AccessTools.Method(typeof(TrapPressurePlate), "OnInsideStateChanged", new[] { typeof(bool) })
                            ?.Invoke(trapPlate, new object[] { press });
                    }
                    return true;
                }
                case WorldEventPacket.BinarySwitcherToggleRevision:
                {
                    var switcher = FindCosmeticTarget<PressurePlateBinarySwitcher>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<PressurePlateBinarySwitcher>(packet);
                    if (switcher == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        AccessTools.Method(typeof(PressurePlateBinarySwitcher), "SetPlatesActivated", new[] { typeof(bool) })
                            ?.Invoke(switcher, new object[] { (arg & 1u) != 0 });
                    }
                    return true;
                }
                case WorldEventPacket.HarpoonSlideLockHeroOnRingRevision:
                {
                    var slideLock = FindCosmeticTarget<HarpoonRingSlideLock>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<HarpoonRingSlideLock>(packet);
                    if (slideLock == null) return false;
                    if (ReadBoolComponentField(slideLock, typeof(HarpoonRingSlideLock), "isComplete")) return true;
                    using (RemoteApplyScope.Begin()) slideLock.HeroOnRing();
                    return true;
                }
                case WorldEventPacket.HarpoonSliderActivateRingRevision:
                {
                    var slider = FindCosmeticTarget<HarpoonRingSlider>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<HarpoonRingSlider>(packet);
                    if (slider == null) return false;
                    using (RemoteApplyScope.Begin()) slider.ActivateRing();
                    return true;
                }
                case WorldEventPacket.CrankPlatDoHitRevision:
                case WorldEventPacket.CrankPlatCompleteRevision:
                {
                    var crank = FindCosmeticTarget<CrankPlat>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<CrankPlat>(packet);
                    if (crank == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if (revision == WorldEventPacket.CrankPlatDoHitRevision)
                        {
                            crank.DoHit();
                        }
                        else
                        {
                            AccessTools.Method(typeof(CrankPlat), "SetComplete", Type.EmptyTypes)?.Invoke(crank, null);
                            AccessTools.Method(typeof(CrankPlat), "UpdatePos", Type.EmptyTypes)?.Invoke(crank, null);
                        }
                    }
                    return true;
                }
                case WorldEventPacket.BellShrineGroupActivationRevision:
                case WorldEventPacket.BellShrineGroupCompletionRevision:
                {
                    var group = FindCosmeticTarget<BellShrineTuningForkGroup>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<BellShrineTuningForkGroup>(packet);
                    if (group == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if (revision == WorldEventPacket.BellShrineGroupActivationRevision) group.DoActivation();
                        else group.DoCompletion();
                    }
                    return true;
                }
                case WorldEventPacket.BellShrineGatePlayRevision:
                {
                    var gateLock = FindCosmeticTarget<BellShrineGateLock>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<BellShrineGateLock>(packet);
                    if (gateLock == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        if ((arg & 1u) != 0) gateLock.StartedPlaying();
                        else gateLock.StoppedPlaying();
                    }
                    return true;
                }
                case WorldEventPacket.TrapBridgeOpenRevision:
                {
                    var bridge = FindCosmeticTarget<TrapBridge>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<TrapBridge>(packet);
                    if (bridge == null) return false;
                    using (RemoteApplyScope.Begin()) bridge.Open();
                    return true;
                }
                case WorldEventPacket.TrapBridgeFlipReportOpenedRevision:
                {
                    var flip = FindCosmeticTarget<TrapBridgeFlip>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<TrapBridgeFlip>(packet);
                    if (flip == null) return false;
                    using (RemoteApplyScope.Begin()) flip.ReportOpened();
                    return true;
                }
                case WorldEventPacket.CogCylinderCompleteRevision:
                {
                    var puzzle = FindCosmeticTarget<CogCylinderPuzzle>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<CogCylinderPuzzle>(packet);
                    if (puzzle == null) return false;
                    using (RemoteApplyScope.Begin()) puzzle.SetComplete();
                    return true;
                }
                case WorldEventPacket.DialDoorBridgeLeverHitRevision:
                {
                    var dial = FindCosmeticTarget<DialDoorBridge>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<DialDoorBridge>(packet);
                    if (dial == null) return false;
                    float direction = (arg & 1u) != 0 ? 1f : -1f;
                    using (RemoteApplyScope.Begin())
                    {
                        AccessTools.Method(typeof(DialDoorBridge), "OnLeverHitDelayed", new[] { typeof(float) })
                            ?.Invoke(dial, new object[] { direction });
                    }
                    return true;
                }
                case WorldEventPacket.BossStatueLeverToggleRevision:
                {
                    var lever = FindCosmeticTarget<BossStatueLever>(packet, exactOnly: true)
                        ?? FindCosmeticTarget<BossStatueLever>(packet);
                    if (lever == null) return false;
                    var statue = AccessTools.Field(typeof(BossStatueLever), "bossStatue")?.GetValue(lever) as BossStatue;
                    if (statue == null) return false;
                    using (RemoteApplyScope.Begin())
                    {
                        statue.SetDreamVersion(!statue.UsingDreamVersion, true);
                        AccessTools.Field(typeof(BossStatueLever), "canToggle")?.SetValue(lever, false);
                    }
                    return true;
                }
            }
            return false;
        }

        private static HitInstance CreateSyntheticNailHit()
        {
            // Same shape as a first nail hit from the hero: passes Lever/Lever_tk2d
            // IsFirstHit/IsNailDamage guards (IsNailTag=true makes IsNailDamage true for any
            // AttackType) and picks the Right branch (flag=true), which avoids touching
            // HeroController.instance.cState when no hero is near. AttackType is Generic,
            // not Nail: Lever.Hit calls HeroController.instance.RecoilLeft/Right when
            // recoilHero && AttackType == Nail, and the receiving player's hero must not be
            // knocked back by a lever hit that happened on the partner's machine.
            return new HitInstance
            {
                IsFirstHit = true,
                AttackType = AttackTypes.Generic,
                IsHeroDamage = true,
                IsNailTag = true,
                Direction = 0f,
                MagnitudeMultiplier = 1f
            };
        }

        /// <summary>
        /// Replays the local nail hit on the remote lever through the game's own
        /// <c>Lever.Hit</c>. This reproduces OnHit, the hit animation, the delayed Execute
        /// coroutine (unlockables.Open + fsmGates "OPEN" + OnActivated) and doesNotActivate
        /// levers (Trapdoor levers) whose <c>activated</c> stays false. The hit is called
        /// while canHitTrigger is temporarily cleared: the partner's hero is not standing
        /// next to the lever on the receiving machine.
        /// </summary>
        private static bool TryReplayLeverHit(Lever lever)
        {
            if (lever == null) return false;
            object? savedTrigger = null;
            bool swapped = false;
            try
            {
                if (LeverCanHitTriggerField != null)
                {
                    savedTrigger = LeverCanHitTriggerField.GetValue(lever);
                    if (savedTrigger != null)
                    {
                        LeverCanHitTriggerField.SetValue(lever, null);
                        swapped = true;
                    }
                }
                var result = lever.Hit(CreateSyntheticNailHit());
                return result.response != IHitResponder.Response.None;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever.Hit replay failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (swapped)
                {
                    try { LeverCanHitTriggerField!.SetValue(lever, savedTrigger); } catch { /* ignore */ }
                }
            }
        }

        private static bool TryReplayLeverTk2dHit(Lever_tk2d lever)
        {
            if (lever == null) return false;
            object? savedTrigger = null;
            bool swapped = false;
            try
            {
                if (LeverTk2dCanHitTriggerField != null)
                {
                    savedTrigger = LeverTk2dCanHitTriggerField.GetValue(lever);
                    if (savedTrigger != null)
                    {
                        LeverTk2dCanHitTriggerField.SetValue(lever, null);
                        swapped = true;
                    }
                }
                var result = lever.Hit(CreateSyntheticNailHit());
                return result.response != IHitResponder.Response.None;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever_tk2d.Hit replay failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (swapped)
                {
                    try { LeverTk2dCanHitTriggerField!.SetValue(lever, savedTrigger); } catch { /* ignore */ }
                }
            }
        }

        private static void TryStartLeverExecute(Lever lever, System.Reflection.MethodInfo? executeMethod)
        {
            if (lever == null || executeMethod == null) return;
            try
            {
                if (executeMethod.Invoke(lever, null) is System.Collections.IEnumerator routine)
                    lever.StartCoroutine(routine);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever Execute replay failed: {ex.Message}");
            }
        }

        private void ActivateLever(Lever lever)
        {
            bool already = ReadBoolComponentField(lever, typeof(Lever), "activated");
            using (RemoteApplyScope.Begin())
            {
                if (already)
                {
                    ApplyLeverPlayerDataBool(lever, LeverPlayerDataBoolField);
                    PersistLeverState(lever.gameObject);
                    return;
                }
                // Play the game's own hit path. The old manual path called SetActivated()
                // (Opened/"ACTIVATE") instead of Hit's Execute() (Open/"OPEN") and never
                // worked for doesNotActivate levers used by Trapdoor mechanisms.
                if (!TryReplayLeverHit(lever))
                {
                    bool activatedNow = ReadBoolComponentField(lever, typeof(Lever), "activated");
                    if (!activatedNow)
                    {
                        bool doesNotActivate = ReadBoolComponentField(lever, typeof(Lever), "doesNotActivate");
                        if (!doesNotActivate) ApplyLeverPlayerDataBool(lever, LeverPlayerDataBoolField);
                        try { lever.OnHit?.Invoke(); }
                        catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote lever OnHit failed: {ex.Message}"); }
                        if (!doesNotActivate)
                        {
                            try { lever.SetActivated(); }
                            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote lever SetActivated failed: {ex.Message}"); }
                        }
                        else
                        {
                            TryStartLeverExecute(lever, LeverExecuteMethod);
                        }
                    }
                }
                // One-shot doesNotActivate levers stay persistent=false; only a lever that
                // actually ended activated is written to its PersistentBoolItem.
                if (ReadBoolComponentField(lever, typeof(Lever), "activated"))
                    PersistLeverState(lever.gameObject);
            }
        }

        private void ActivateLeverTk2d(Lever_tk2d lever)
        {
            bool already = ReadBoolComponentField(lever, typeof(Lever_tk2d), "activated");
            using (RemoteApplyScope.Begin())
            {
                if (already)
                {
                    ApplyLeverPlayerDataBool(lever, LeverTk2dSetBoolField);
                    PersistLeverState(lever.gameObject);
                    return;
                }
                if (!TryReplayLeverTk2dHit(lever))
                {
                    ApplyLeverPlayerDataBool(lever, LeverTk2dSetBoolField);
                    if (!ReadBoolComponentField(lever, typeof(Lever_tk2d), "activated"))
                    {
                        LeverTk2dActivatedField?.SetValue(lever, true);
                        try
                        {
                            var animator = lever.GetComponent<tk2dSpriteAnimator>();
                            if (animator != null) animator.Play("Activated");
                        }
                        catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever_tk2d anim failed: {ex.Message}"); }

                        // Mirror the hit path (Lever_tk2d.Execute): gates play their Open()
                        // sequence and FSM gates receive "OPEN". The old fallback used the
                        // load path (Opened() + fsmActivateEvent "ACTIVATE"), which snapped
                        // gates open with no animation and never opened FSM gates waiting for
                        // "OPEN".
                        if (LeverTk2dConnectedGatesField?.GetValue(lever) is UnlockablePropBase[] gates)
                        {
                            for (int i = 0; i < gates.Length; i++)
                            {
                                if (gates[i] != null) gates[i].Open();
                            }
                        }

                        if (LeverTk2dFsmGatesField?.GetValue(lever) is PlayMakerFSM[] fsmGates)
                        {
                            for (int i = 0; i < fsmGates.Length; i++)
                            {
                                if (fsmGates[i] == null) continue;
                                try { fsmGates[i].SendEvent("OPEN"); }
                                catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever_tk2d FSM failed: {ex.Message}"); }
                            }
                        }

                        if (LeverTk2dCamLocksField?.GetValue(lever) is GameObject[] camLocks)
                        {
                            for (int i = 0; i < camLocks.Length; i++)
                                if (camLocks[i] != null) camLocks[i].SetActive(false);
                        }
                        if (LeverTk2dActiveColliderField?.GetValue(lever) is Collider2D collider)
                            collider.enabled = false;
                        if (LeverTk2dEffectsField?.GetValue(lever) is GameObject effects)
                            effects.SetActive(true);
                        if (LeverTk2dActivatedTinkerField?.GetValue(lever) is GameObject tinker)
                            tinker.SetActive(true);
                        if (LeverTk2dCustomGateActivatedField?.GetValue(lever) is UnityEngine.Events.UnityEvent activatedEvent)
                        {
                            try { activatedEvent.Invoke(); }
                            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote Lever_tk2d event failed: {ex.Message}"); }
                        }
                    }
                }
                PersistLeverState(lever.gameObject);
            }
        }

        private void ActivateBridgeLever(BridgeLever lever)
        {
            bool already = ReadBoolComponentField(lever, typeof(BridgeLever), "activated");
            using (RemoteApplyScope.Begin())
            {
                string? boolName = ReadStringComponentField(lever, typeof(BridgeLever), "playerDataBool");
                ApplyPlayerDataBool(boolName);
                if (already) return;

                BridgeLeverActivatedField?.SetValue(lever, true);
                if (BridgeLeverBridgeColliderField?.GetValue(lever) is Collider2D bridgeCollider)
                    bridgeCollider.enabled = true;
                try
                {
                    if (BridgeLeverAnimField?.GetValue(lever) is tk2dSpriteAnimator anim)
                        anim.Play("Lever Hit");
                }
                catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote BridgeLever anim failed: {ex.Message}"); }
                if (BridgeLeverSectionsField?.GetValue(lever) is BridgeSection[] sections)
                {
                    for (int i = 0; i < sections.Length; i++)
                    {
                        if (sections[i] == null) continue;
                        try { sections[i].Open(lever, playAnim: true); }
                        catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Remote BridgeLever section failed: {ex.Message}"); }
                    }
                }
            }
        }

        private static void ApplyLeverPlayerDataBool(object lever, System.Reflection.FieldInfo? field)
        {
            string? boolName = field?.GetValue(lever) as string;
            ApplyPlayerDataBool(boolName);
        }

        private static void ApplyPlayerDataBool(string? boolName)
        {
            if (string.IsNullOrEmpty(boolName) || boolName!.Length > 64) return;
            for (int i = 0; i < boolName.Length; i++)
            {
                char c = boolName[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return;
            }
            try
            {
                var field = typeof(PlayerData).GetField(boolName);
                if (field != null && field.FieldType == typeof(bool))
                    PlayerData.instance.SetBool(boolName, true);
            }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying lever PlayerData bool: {ex.Message}"); }
        }

        /// <summary>
        /// Marks the lever's own PersistentBoolItem as activated too, so the lever stays
        /// active after a room reload even when the host's SaveState packet has not
        /// arrived yet. Caller holds RemoteApplyScope.
        /// </summary>
        private void PersistLeverState(GameObject gameObject)
        {
            if (gameObject == null) return;
            var item = gameObject.GetComponent<PersistentBoolItem>();
            if (item == null || !item.HasLoadedValue) return;
            try
            {
                // Write unconditionally: after a replayed Hit() the live activated flag is
                // already true, so GetCurrentValue() would report true while SceneData still
                // holds the old false and the lever would reset on the next room load.
                item.SetValueOverride(true);
                item.SaveState();
                ulong key = WorldObjectKey.ComputePersistent(item.GetSceneName(), item.GetId(), (int)PersistentValueType.Bool);
                RememberPersistentValue(key, PersistentValueType.Bool, 1);
            }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Failed persisting remote lever: {ex.Message}"); }
        }

        private static T? FindCosmeticTarget<T>(WorldEventPacket packet, bool exactOnly = false, bool includeInactive = false) where T : Component
        {
            T[] all;
            try
            {
                all = includeInactive
                    ? UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    : UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None);
            }
            catch { return null; }
            if (all == null || all.Length == 0) return null;

            T? nearest = null;
            float bestSqr = 9f; // proximity fallback radius: 3 world units
            for (int i = 0; i < all.Length; i++)
            {
                var candidate = all[i];
                if (candidate == null) continue;
                var tf = candidate.transform;
                if (tf == null) continue;
                bool active = tf.gameObject.activeInHierarchy;
                if (!active && !includeInactive) continue;
                if (WorldObjectKey.ComputeFresh(tf) == packet.ObjectKey) return candidate;
                // Inactive objects and exact-only lookups never use the proximity fallback:
                // an unrelated disabled component nearby must not be mistaken for the target.
                if (exactOnly || !active) continue;
                float dx = tf.position.x - packet.PositionX;
                float dy = tf.position.y - packet.PositionY;
                float sqr = dx * dx + dy * dy;
                if (sqr <= bestSqr)
                {
                    bestSqr = sqr;
                    nearest = candidate;
                }
            }
            return nearest;
        }

        private static readonly System.Reflection.FieldInfo? CosmeticVineActivatedField =
            AccessTools.Field(typeof(BreakableInfectedVine), "activated");
        private static readonly System.Reflection.FieldInfo? CosmeticVineSourceField =
            AccessTools.Field(typeof(BreakableInfectedVine), "source");
        private static readonly System.Reflection.FieldInfo? CosmeticBreakableObjectActivatedField =
            AccessTools.Field(typeof(BreakableObject), "activated");
        private static readonly System.Reflection.FieldInfo? CosmeticBreakableObjectSourceField =
            AccessTools.Field(typeof(BreakableObject), "source");
        private static readonly System.Reflection.FieldInfo? SuspendedPlatformCutActivatedField =
            AccessTools.Field(typeof(SuspendedPlatformCut), "activated");
        private static readonly System.Reflection.MethodInfo? SuspendedPlatformCutMethod =
            AccessTools.Method(typeof(SuspendedPlatformCut), "Cut", Type.EmptyTypes);
        private static readonly System.Reflection.FieldInfo? SuspendedPlatformBaseActivatedField =
            AccessTools.Field(typeof(SuspendedPlatformBase), "activated");
        private static readonly System.Reflection.FieldInfo? SuspendedPlatformPersistentField =
            AccessTools.Field(typeof(SuspendedPlatformBase), "persistent");

        private bool ApplyInfectedVinePop(WorldEventPacket packet)
        {
            var vine = FindCosmeticTarget<BreakableInfectedVine>(packet);
            if (vine == null) return false;
            if (CosmeticVineActivatedField?.GetValue(vine) is bool already && already) return true;

            using (RemoteApplyScope.Begin())
            {
                if (vine.blobs != null)
                {
                    for (int i = 0; i < vine.blobs.Length; i++)
                    {
                        var blob = vine.blobs[i];
                        if (blob != null) blob.SetActive(false);
                    }
                }
                if (vine.effects != null)
                {
                    for (int i = 0; i < vine.effects.Length; i++)
                    {
                        var effect = vine.effects[i];
                        if (effect != null) effect.SetActive(true);
                    }
                }
                var source = CosmeticVineSourceField?.GetValue(vine) as AudioSource;
                if (source != null)
                {
                    source.pitch = UnityEngine.Random.Range(vine.audioPitchMin, vine.audioPitchMax);
                    source.Play();
                }
                CosmeticVineActivatedField?.SetValue(vine, true);
            }
            return true;
        }

        private bool ApplyBreakableObjectCut(WorldEventPacket packet)
        {
            var obj = FindCosmeticTarget<BreakableObject>(packet);
            if (obj == null) return false;
            if (CosmeticBreakableObjectActivatedField?.GetValue(obj) is bool already && already) return true;

            using (RemoteApplyScope.Begin())
            {
                CosmeticBreakableObjectActivatedField?.SetValue(obj, true);
                var spriteRenderer = obj.GetComponent<SpriteRenderer>();
                if (spriteRenderer != null) spriteRenderer.enabled = false;
                if (obj.flingDebris != null)
                {
                    for (int i = 0; i < obj.flingDebris.Length; i++)
                    {
                        var debris = obj.flingDebris[i];
                        if (debris == null) continue;
                        debris.SetActive(true);
                        var body = debris.GetComponent<Rigidbody2D>();
                        if (body != null)
                        {
                            body.AddForce(
                                new Vector2(UnityEngine.Random.Range(-4f, 4f), UnityEngine.Random.Range(2f, 6f)),
                                ForceMode2D.Impulse);
                        }
                    }
                }
                var source = CosmeticBreakableObjectSourceField?.GetValue(obj) as AudioSource;
                if (source != null && obj.cutSound != null && obj.cutSound.Length > 0)
                {
                    source.clip = obj.cutSound[UnityEngine.Random.Range(0, obj.cutSound.Length)];
                    source.pitch = UnityEngine.Random.Range(obj.pitchMin, obj.pitchMax);
                    source.Play();
                }
            }
            return true;
        }

        private bool ApplySuspendedPlatformCut(WorldEventPacket packet)
        {
            // After Cut() the component usually sits on an object that is no longer active
            // (SuspendedPlatform.OnStartActivated deactivates it when the persistent state is
            // applied), so the lookup must include inactive objects as well.
            var cut = FindCosmeticTarget<SuspendedPlatformCut>(packet, includeInactive: true);
            if (cut == null) return false;
            if (SuspendedPlatformCutActivatedField?.GetValue(cut) is bool already && already) return true;
            if (SuspendedPlatformCutMethod == null) return false;

            try
            {
                using (RemoteApplyScope.Begin())
                {
                    // The game's own Cut(): cuts the vine, drops the platform and disables the
                    // cut-point visuals/audio exactly as a local cut does.
                    SuspendedPlatformCutMethod.Invoke(cut, null);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying remote suspended platform cut: {ex.Message}");
                return false;
            }
            return true;
        }

        private bool ApplyInfectedBurstSmallPop(WorldEventPacket packet)
        {
            var burst = FindCosmeticTarget<InfectedBurstSmall>(packet);
            if (burst == null) return false;
            if (burst.circleCollider != null && !burst.circleCollider.enabled) return true;

            using (RemoteApplyScope.Begin())
            {
                if (burst.effects != null) burst.effects.SetActive(true);
                if (burst.audioSource != null) burst.audioSource.Play();
                if (burst.spriteRenderer != null) burst.spriteRenderer.enabled = false;
                if (burst.animator != null) burst.animator.enabled = false;
                if (burst.circleCollider != null) burst.circleCollider.enabled = false;
            }
            return true;
        }

        private bool ApplyInfectedBurstLargePop(WorldEventPacket packet)
        {
            var burst = FindCosmeticTarget<InfectedBurstLarge>(packet);
            if (burst == null) return false;
            if (burst.circleCollider != null && !burst.circleCollider.enabled) return true;

            using (RemoteApplyScope.Begin())
            {
                if (burst.effects != null) burst.effects.SetActive(true);
                if (burst.audioSource != null) burst.audioSource.Play();
                if (burst.spriteRenderer != null) burst.spriteRenderer.enabled = false;
                if (burst.animator != null) burst.animator.enabled = false;
                if (burst.circleCollider != null) burst.circleCollider.enabled = false;
            }
            return true;
        }
        private static readonly System.Reflection.MethodInfo? GrassCutDoCutMethod =
            AccessTools.Method(typeof(GrassCut), "DoCut", new[] { typeof(UnityEngine.Collider2D) });

        private bool ApplyGrassCut(WorldEventPacket packet)
        {
            var grass = FindCosmeticTarget<GrassCut>(packet);
            if (grass == null) return false;
            if (GrassCutDoCutMethod == null) return false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    // Exactly what the game's BreakSelf/BreakFromBreaker do: DoCut(null) cuts this
                    // patch (and its children when callOnChildren is set). CutReact handles a null
                    // collision with a random push direction, and Cut destroys the component so the
                    // event is naturally idempotent (a second lookup finds nothing).
                    GrassCutDoCutMethod.Invoke(grass, new object?[] { null });
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying remote grass cut: {ex.Message}");
                return false;
            }
            return true;
        }
        public void ApplyRemoteWorldEvent(WorldEventPacket packet)
        {
            if (RemoteApplyScope.IsActive) return;
            if (packet.ObjectKey == 0 || IsOwnOrigin(packet.OriginPeerId)) return;

            // Cosmetically destructible trigger objects (vines / cuttable foliage / infected sacs)
            // are local visual state, not persisted world records: apply once, no revision ledger.
            if (IsCosmeticWorldEvent(packet.EventType))
            {
                bool transient = packet.IsTransientLeverPulse;
                // A replayed one-shot pulse carries the token of the original hit: apply it once.
                if (transient && IsLeverPulseTokenApplied(packet)) return;
                // GateClosed repeats (close -> open -> close): never dedupe it against the history.
                bool repeatable = transient || packet.EventType == WorldEventType.GateClosed;
                // Scripted lever state changes (SetActivatedInert*, JoinedLevers group
                // methods, SetActivated) are replaceable state: apply immediately when in the
                // room, otherwise keep the latest one pending until the room loads. They never
                // enter the history dictionary and are never skipped as duplicates.
                if (packet.IsLeverStateAction)
                {
                    if (packet.TargetsScene(SceneManager.GetActiveScene().name) &&
                        TryApplyCosmeticWorldEvent(packet))
                    {
                        if (_plugin?.SessionState?.IsHost == true) RememberLeverStateAction(packet);
                    }
                    else
                    {
                        CachePendingCosmeticEvent(packet);
                    }
                    RelayGuestCosmeticWorldChangeOnHost(packet);
                    return;
                }
                // The room history already contains this event: either it was applied earlier
                // or it was dropped after the object turned out to be gone. Catch-up replays
                // repeat the whole room history on every room entry, so skipping here avoids
                // rescanning the scene for objects that no longer exist (cut grass destroys its
                // component, taken pickups and cut platforms disappear). One-shot lever pulses
                // are repeatable and never enter the history, so they always re-apply.
                if (!repeatable && _cosmeticHistory.ContainsKey((packet.EventType, packet.ObjectKey)))
                {
                    RelayGuestCosmeticWorldChangeOnHost(packet);
                    return;
                }

                if (packet.TargetsScene(SceneManager.GetActiveScene().name) && TryApplyCosmeticWorldEvent(packet))
                {
                    if (transient)
                    {
                        RememberAppliedLeverPulse(packet);
                        // The host keeps guest-originated pulses so late joiners still get them.
                        if (_plugin?.SessionState?.IsHost == true) RememberLeverPulse(packet);
                    }
                    else if (!repeatable) RecordCosmeticHistory(packet);
                }
                else if (transient || !repeatable)
                {
                    // A transient lever pulse is cached like any other event of a room this
                    // peer is not in yet; the pulse token makes its later application idempotent.
                    CachePendingCosmeticEvent(packet);
                }
                RelayGuestCosmeticWorldChangeOnHost(packet);
                return;
            }

            // Idempotency: drop stale or duplicate revisions. A revision is only meaningful
            // together with its origin, and revision 0 means "unversioned" (legacy sender).
            if (_appliedWorldRevisions.IsStale(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId))
                return;

            if (!TryApplyWorldEvent(packet))
            {
                CachePendingWorldEvent(packet);
            }
            else
            {
                _appliedWorldRevisions.Record(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId);
                // The host keeps a guest-originated change in the replay registry so a peer
                // that enters that scene later still receives the opened gate / lever.
                RelayGuestWorldChangeOnHost(packet);
            }
        }

        private bool TryApplyWorldEvent(WorldEventPacket packet)
        {
            if (!packet.TargetsScene(SceneManager.GetActiveScene().name)) return false;

            try
            {
                EnsureWorldIndexes();

                using (RemoteApplyScope.Begin())
                {
                    switch (packet.EventType)
                    {
                        case WorldEventType.BreakableBroken:
                            var breakable = FindIndexedWorldObject(_breakableIndex, packet.ObjectKey, packet.PositionX, packet.PositionY);
                            if (breakable == null)
                            {
                                // Index miss: preserve the full exact-key/proximity/ambiguity
                                // behavior by checking current scene objects.
                                breakable = FindObjectByKey<Breakable>(
                                    packet.ObjectKey, packet.PositionX, packet.PositionY);
                            }
                            if (breakable == null) return false;
                            breakable.BreakSelf();
                            return true;

                        case WorldEventType.GateOpened:
                            var gate = FindIndexedWorldObject(_gateIndex, packet.ObjectKey, packet.PositionX, packet.PositionY);
                            if (gate == null)
                            {
                                gate = FindObjectByKey<Gate>(
                                    packet.ObjectKey, packet.PositionX, packet.PositionY);
                            }
                            if (gate == null) return false;
                            gate.Open();
                            return true;
                    }
                }

                // Unknown event types are validated away by PacketValidator; drop safely.
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying world event: {ex.Message}");
                return false;
            }
        }

        private void CachePendingWorldEvent(WorldEventPacket packet)
        {
            if (!_pendingWorldEvents.ContainsKey(packet.ObjectKey))
            {
                while (_pendingWorldEvents.Count >= MaxPendingWorldEvents &&
                       _pendingWorldEventOrder.Count > 0)
                {
                    ulong oldest = _pendingWorldEventOrder.First!.Value;
                    _pendingWorldEventOrder.RemoveFirst();
                    if (_pendingWorldEvents.Remove(oldest))
                    {
                        _pendingWorldAttempts.Remove(oldest);
                        break;
                    }
                }

                // A fresh pending entry starts with a clean failure counter.
                _pendingWorldAttempts.Remove(packet.ObjectKey);
                _pendingWorldEventOrder.AddLast(packet.ObjectKey);
            }

            // Later events for the same object supersede earlier ones, but only if their
            // revision is newer (idempotency guard). Revisions from different origins are
            // not comparable, so an update from another peer must replace the cached one.
            if (!_pendingWorldEvents.TryGetValue(packet.ObjectKey, out var cached) ||
                cached.StateRevision == 0 || packet.StateRevision == 0 ||
                cached.OriginPeerId != packet.OriginPeerId ||
                RevisionLedger.IsNewer(packet.StateRevision, cached.StateRevision))
            {
                _pendingWorldEvents[packet.ObjectKey] = packet;
            }
            _pendingWorldRetryAt = Math.Min(_pendingWorldRetryAt, Time.unscaledTime + 0.25f);
        }

        private void PumpPendingWorldEvents()
        {
            if (_pendingWorldEvents.Count == 0) return;
            if (Time.unscaledTime < _pendingWorldRetryAt) return;

            List<ulong>? applied = null;
            List<ulong>? stale = null;
            List<ulong>? dropped = null;
            foreach (var pair in _pendingWorldEvents)
            {
                // A newer revision for the same object may have been applied directly while
                // this event was queued (the object was not loaded when it arrived). Applying
                // the older cached value now would roll the world state back.
                if (_appliedWorldRevisions.IsStale(
                        pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId))
                {
                    (stale ??= new List<ulong>()).Add(pair.Key);
                    continue;
                }

                // The event belongs to a room this peer has not loaded (the two players
                // are in different scenes most of the time). Waiting here must not burn
                // the object-not-present budget: the event stays pending until the room
                // loads, otherwise the host drops every guest gate/breakable after ~35 s.
                if (!pair.Value.TargetsScene(SceneManager.GetActiveScene().name))
                    continue;

                if (!TryApplyWorldEvent(pair.Value))
                {
                    _pendingWorldAttempts.TryGetValue(pair.Key, out int attempts);
                    attempts++;
                    if (attempts > MaxPendingWorldAttempts)
                    {
                        (dropped ??= new List<ulong>()).Add(pair.Key);
                        SilksongCoopPlugin.LogInfo(
                            $"[EnemySync] Dropping pending world event for {pair.Key} after {attempts} attempts (object not present)");
                    }
                    else
                    {
                        _pendingWorldAttempts[pair.Key] = attempts;
                    }
                    continue;
                }
                _pendingWorldAttempts.Remove(pair.Key);
                _appliedWorldRevisions.Record(pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId);
                if (_plugin?.SessionState?.IsHost == true) RelayGuestWorldChangeOnHost(pair.Value);
                (applied ??= new List<ulong>()).Add(pair.Key);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    _pendingWorldEvents.Remove(stale[i]);
                    _pendingWorldEventOrder.Remove(stale[i]);
                    _pendingWorldAttempts.Remove(stale[i]);
                }
            }

            if (dropped != null)
            {
                for (int i = 0; i < dropped.Count; i++)
                {
                    _pendingWorldEvents.Remove(dropped[i]);
                    _pendingWorldEventOrder.Remove(dropped[i]);
                    _pendingWorldAttempts.Remove(dropped[i]);
                }
            }

            if (applied != null || stale != null || dropped != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                    {
                        _pendingWorldEvents.Remove(applied[i]);
                        _pendingWorldEventOrder.Remove(applied[i]);
                        _pendingWorldAttempts.Remove(applied[i]);
                    }
                }

                _pendingWorldRetryAt = Time.unscaledTime + 0.5f;
            }
            else
            {
                // Keep retrying at a slower cadence. The target may simply not be active
                // yet (lazy room load), so giving up after a few attempts loses state.
                _pendingWorldRetryAt = Time.unscaledTime + 5f;
            }

        }

        /// <summary>
        /// Called after a local persistent world item (door, lever, chest, cache) saves its
        /// value. Registers the state for catch-up and broadcasts it when connected.
        /// </summary>
        public void OnLocalPersistentState(string sceneName, string itemId, PersistentValueType valueType, int value)
        {
            ulong key = WorldObjectKey.ComputePersistent(sceneName, itemId, (int)valueType);
            if (key == 0) return;

            if (_persistentLastValue.TryGetValue(key, out var last) &&
                last.ValueType == valueType && last.Value == value)
            {
                return;
            }

            var packet = new PersistentStatePacket
            {
                Header = new PacketHeader(PacketType.PersistentState, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ItemKey = key,
                ValueType = valueType,
                Value = value,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            RecordPersistentStateForReplay(packet);

            SendLiveWorldChange(new ReplayItem { IsPersistent = true, Persistent = packet });
        }

        /// <summary>
        /// Stores a persistent object value for late-join replay. Called for local changes
        /// and for remote changes the host applied, so a third player sees them too.
        /// </summary>
        private void RecordPersistentStateForReplay(PersistentStatePacket packet)
        {
            if (packet.ItemKey == 0) return;

            if (!_persistentStates.ContainsKey(packet.ItemKey))
            {
                while (_persistentStates.Count >= MaxPersistentReplayStates && _persistentStateOrder.Count > 0)
                {
                    ulong oldest = _persistentStateOrder.Dequeue();
                    if (_persistentStates.Remove(oldest))
                    {
                        _persistentLastValue.Remove(oldest);
                        break;
                    }
                }
                _persistentStateOrder.Enqueue(packet.ItemKey);
            }

            _persistentStates[packet.ItemKey] = packet;
            _persistentLastValue[packet.ItemKey] = packet;
        }

        /// <summary>
        /// Fires the same callbacks PersistentItem.Start() runs after loading from SceneData:
        /// the OnSetSaveState event (levers/gates/plates activate, disableIfActivated hides
        /// the object) and SetValueOnFSM for FSM-driven persistent objects. Runs inside
        /// RemoteApplyScope so nested SaveState/SetVariable calls do not echo back.
        /// </summary>
        private static void NotifyPersistentItemApplied<T>(PersistentItem<T> item, T value)
            where T : IEquatable<T>
        {
            try
            {
                var baseType = typeof(PersistentItem<T>);
                var handlerField = baseType.GetField("OnSetSaveState", BindingFlags.Instance | BindingFlags.NonPublic);
                if (handlerField?.GetValue(item) is PersistentItem<T>.SetValueEvent handler)
                {
                    foreach (PersistentItem<T>.SetValueEvent single in handler.GetInvocationList())
                    {
                        try { single(value); }
                        catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[EnemySync] Persistent OnSetSaveState failed: {ex.Message}"); }
                    }
                }

                var fsmField = baseType.GetField("fsm", BindingFlags.Instance | BindingFlags.NonPublic);
                var fsm = fsmField?.GetValue(item) as PlayMakerFSM;
                if (fsm == null)
                {
                    var lookFor = baseType.GetMethod("LookForMyFSM", BindingFlags.Instance | BindingFlags.NonPublic);
                    fsm = lookFor?.Invoke(item, null) as PlayMakerFSM;
                    if (fsm != null && fsmField != null) fsmField.SetValue(item, fsm);
                }
                if (fsm != null)
                {
                    var setOnFsm = baseType.GetMethod("SetValueOnFSM", BindingFlags.Instance | BindingFlags.NonPublic);
                    setOnFsm?.Invoke(item, new object?[] { fsm, value });
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed notifying persistent item: {ex.Message}");
            }
        }

        /// <summary>
        /// Mirrors a persisted bool into the loaded <c>SuspendedPlatformBase</c> bound to the
        /// same persistent item (hung vine/moss platform). Only the "cut" transition is
        /// meaningful: cut platforms never come back within a room instance.
        /// </summary>
        private void ApplySuspendedPlatformPersistentState(ulong key, bool value)
        {
            if (!value) return;
            if (_suspendedPlatforms == null || !_suspendedPlatforms.TryGetValue(key, out var platform) || platform == null)
                return;
            if (SuspendedPlatformBaseActivatedField?.GetValue(platform) is bool alreadyActive && alreadyActive)
                return;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    SuspendedPlatformBaseActivatedField?.SetValue(platform, true);
                    var onStartActivated = AccessTools.Method(platform.GetType(), "OnStartActivated", Type.EmptyTypes);
                    onStartActivated?.Invoke(platform, null);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying suspended platform state: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies a persistent world value from the peer.
        /// </summary>
        public void ApplyRemotePersistentState(PersistentStatePacket packet)
        {
            if (RemoteApplyScope.IsActive) return;
            if (packet.ItemKey == 0 || IsStalePersistentState(packet)) return;

            EnsurePersistentIndex();

            bool applied;
            try
            {
                applied = TryApplyPersistentState(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying persistent state: {ex.Message}");
                CachePendingPersistentState(packet);
                return;
            }

            if (!applied)
            {
                // The object lives in a scene that is not loaded right now. Keep the packet
                // and retry after the next scene change instead of silently dropping it.
                CachePendingPersistentState(packet);
            }
            else
            {
                _appliedPersistentRevisions.Record(packet.ItemKey, packet.StateRevision, packet.OriginPeerId);
                RelayGuestPersistentStateOnHost(packet);
            }
        }

        private bool IsStalePersistentState(PersistentStatePacket packet)
        {
            if (IsOwnOrigin(packet.OriginPeerId)) return true;
            if (_appliedPersistentRevisions.IsStale(packet.ItemKey, packet.StateRevision, packet.OriginPeerId))
                return true;

            return false;
        }

        /// <summary>
        /// Applies one persistent value using the current scene's lookup index.
        /// Returns false when the object is not present in the loaded scene.
        /// </summary>
        private bool TryApplyPersistentState(PersistentStatePacket packet)
        {
            try
            {
                if (packet.ValueType == PersistentValueType.GeoRockHits)
                    return TryApplyGeoRockHits(packet);

                if (packet.ValueType == PersistentValueType.BreakableHits)
                    return TryApplyBreakableHits(packet);

                if (packet.ValueType == PersistentValueType.Bool)
                {
                    if (_boolItems == null || !_boolItems.TryGetValue(packet.ItemKey, out var item) || item == null)
                    {
                        // Records written straight into SceneData.PersistentBools (enemy item
                        // drops) have no PersistentBoolItem component bound to them, so the
                        // item index cannot find or write them. Resolve the owning drop
                        // component of this scene and write the SceneData record directly.
                        return TryApplyDirectBoolRecord(packet);
                    }
                    // Note: a PersistentBoolItem whose save has no record yet (a room or item this
                    // peer never collected — e.g. a mask shard the host took first) reports
                    // HasLoadedValue == false until its own SaveState runs. The component is
                    // right here in the scene: apply the value anyway (SetValueOverride +
                    // SaveState sets HasLoadedValue and saves the record) instead of dropping
                    // the packet as pending forever.

                    bool value = packet.Value != 0;
                    if (!value &&
                        _suspendedPlatforms != null &&
                        _suspendedPlatforms.TryGetValue(packet.ItemKey, out var cutPlatform) &&
                        cutPlatform != null &&
                        SuspendedPlatformBaseActivatedField?.GetValue(cutPlatform) is bool platformCut &&
                        platformCut)
                    {
                        // Suspended platforms are cut one-way. An uncut peer's stale "false"
                        // from a room save must not roll back a vine that is already cut here.
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, 1);
                        return true;
                    }

                    if (item.GetCurrentValue() == value)
                    {
                        ApplySuspendedPlatformPersistentState(packet.ItemKey, value);
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    // A live lever whose "on" value arrives from the partner plays its own hit
                    // (sound, animation, delayed gates) instead of the load path, which jumps
                    // its gates open with none of the opening sequence (Silkbound
                    // PersistentApply.ForLever / LeverHit.Play).
                    if (value && TryApplyArrivedLeverValue(item))
                    {
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    // A gate whose own lever is already on here keeps that lever's delayed
                    // opening sequence: loading the gate value would open it early with no
                    // animation (Silkbound PersistentApply.LeftToItsLever).
                    if (value && IsGateLeftToItsLever(item))
                    {
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    using (RemoteApplyScope.Begin())
                    {
                        item.SetValueOverride(value);
                        item.SaveState();
                        // PersistentItem.SetValueOverride/SaveState update SceneData but never
                        // raise OnSetSaveState or push the value into the item's FSM. Without
                        // this notification a remote lever/gate/door stays closed/inactive
                        // until the room is reloaded.
                        NotifyPersistentItemApplied(item, value);
                        // Saved objects whose FSM checks the Activated bool once as the room
                        // loads (a moss berry taken by the partner) stay in their wait state
                        // after the value reaches their FSM variable; the FSM is sent along
                        // the check's done event after a short grace (Silkbound DoneState).
                        if (value) ScheduleDoneFsmCheck(item);
                    }
                    // Mirror the value into a loaded suspended platform so the cut vine does
                    // not stay intact until the room reloads.
                    ApplySuspendedPlatformPersistentState(packet.ItemKey, value);
                    // The SaveState postfix is suppressed under RemoteApplyScope, so update
                    // the local heartbeat cache explicitly; otherwise the 1 Hz poll would
                    // re-broadcast the peer's own value back to it.
                    RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                    return true;
                }

                if (packet.ValueType == PersistentValueType.Int)
                {
                    if (_intItems == null || !_intItems.TryGetValue(packet.ItemKey, out var item) || item == null)
                        return false;
                    // Same as the Bool branch: a PersistentIntItem whose save has no record yet
                    // (a cache/sequence this peer never touched) reports HasLoadedValue == false
                    // until its own SaveState; the component is here, apply the value anyway.

                    if (item.GetCurrentValue() == packet.Value)
                    {
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    // A live StateChangeSequence (bell shrine and similar staged objects) behind
                    // an arriving int plays its states forward the way the acting player's game
                    // entered them. Loading the value through OnSetSaveState sends it through the
                    // returning paths, or jumps to the last state when the complete bool is
                    // already set (Silkbound PersistentApply.ForSequence).
                    var sequence = item.GetComponent<StateChangeSequence>();
                    if (sequence != null)
                    {
                        int currentState = ReadIntComponentField(sequence, typeof(StateChangeSequence), "stateValue");
                        switch (PersistentArrivalPolicy.ForSequence(packet.Value, currentState, sequence.isActiveAndEnabled))
                        {
                            case SequenceArrival.Nothing:
                                RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                                return true;
                            case SequenceArrival.Play:
                                if (TryPlayStateChangeSequence(item, sequence, packet.Value))
                                {
                                    RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                                    return true;
                                }
                                break;
                        }
                    }

                    using (RemoteApplyScope.Begin())
                    {
                        item.SetValueOverride(packet.Value);
                        item.SaveState();
                        NotifyPersistentItemApplied(item, packet.Value);
                    }
                    RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                    return true;
                }

                // Unknown value type: acknowledged and discarded (the validator rejects new ones).
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying persistent state: {ex.Message}");
                return false;
            }
        }

        #region Persistent arrival behaviour (levers, gates, sequences, done FSMs)

        // Arrival rules ported from Silkbound (Dahshan228/silkbound, PersistentApply /
        // LeverHit): an arriving persistent value for an object already live in this room
        // must play the object's own animation/sequence where loading the value would
        // jump it to its end state.

        private const float DoneFsmGraceSeconds = 1f;
        private readonly List<(PlayMakerFSM Fsm, float DueAt)> _pendingDoneFsm =
            new List<(PlayMakerFSM, float)>();

        private static readonly System.Reflection.FieldInfo? LeverUnlockablesField =
            AccessTools.Field(typeof(Lever), "unlockables");
        private static readonly System.Reflection.FieldInfo? LeverFsmGatesField =
            AccessTools.Field(typeof(Lever), "fsmGates");
        private static readonly System.Reflection.MethodInfo? StateChangeSequenceSetStateMethod =
            AccessTools.Method(typeof(StateChangeSequence), "SetState", new[] { typeof(int) });

        private static int ReadIntComponentField(object instance, Type type, string fieldName)
        {
            try
            {
                var field = AccessTools.Field(type, fieldName);
                return field != null && field.GetValue(instance) is int value ? value : -1;
            }
            catch { return -1; }
        }

        /// <summary>
        /// Applies an arriving "true" persistent bool to a live lever in the current room:
        /// the lever's own hit is replayed while it is off, or the value is only persisted
        /// when the lever is on already. Returns false when the object is not a lever.
        /// </summary>
        private bool TryApplyArrivedLeverValue(PersistentItem<bool> item)
        {
            if (item == null) return false;
            var go = item.gameObject;
            if (go == null) return false;

            var tk2d = go.GetComponent<Lever_tk2d>();
            if (tk2d != null)
            {
                bool activated = ReadBoolComponentField(tk2d, typeof(Lever_tk2d), "activated");
                switch (PersistentArrivalPolicy.ForLever(arriving: true, activated))
                {
                    case LeverArrival.Hit:
                        SilksongCoopPlugin.LogInfo($"[EnemySync] Arrived lever value plays Lever_tk2d hit '{go.name}'");
                        ActivateLeverTk2d(tk2d);
                        return true;
                    case LeverArrival.Nothing:
                        using (RemoteApplyScope.Begin()) PersistLeverState(go);
                        return true;
                }
            }

            var lever = go.GetComponent<Lever>();
            if (lever != null)
            {
                bool activated = ReadBoolComponentField(lever, typeof(Lever), "activated");
                switch (PersistentArrivalPolicy.ForLever(arriving: true, activated))
                {
                    case LeverArrival.Hit:
                        SilksongCoopPlugin.LogInfo($"[EnemySync] Arrived lever value plays Lever hit '{go.name}'");
                        ActivateLever(lever);
                        return true;
                    case LeverArrival.Nothing:
                        using (RemoteApplyScope.Begin()) PersistLeverState(go);
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when the persistent bool object is a gate (<c>UnlockablePropBase</c>) that a
        /// live lever in this room already switched on: that lever's own sequence opens the
        /// gate after its delay, so the arriving gate value must be left alone.
        /// </summary>
        private bool IsGateLeftToItsLever(PersistentItem<bool> item)
        {
            if (item == null) return false;
            var go = item.gameObject;
            if (go == null || go.GetComponent<UnlockablePropBase>() == null) return false;
            try
            {
                var tk2ds = UnityEngine.Object.FindObjectsByType<Lever_tk2d>(FindObjectsSortMode.None);
                for (int i = 0; i < tk2ds.Length; i++)
                {
                    var lever = tk2ds[i];
                    if (lever == null || !lever.isActiveAndEnabled) continue;
                    if (!ReadBoolComponentField(lever, typeof(Lever_tk2d), "activated")) continue;
                    if (!GateArraysContain(LeverTk2dConnectedGatesField?.GetValue(lever) as UnlockablePropBase[],
                            LeverTk2dFsmGatesField?.GetValue(lever) as PlayMakerFSM[], go))
                        continue;
                    if (PersistentArrivalPolicy.LeftToItsLever(arriving: true, leverOn: true)) return true;
                }

                var levers = UnityEngine.Object.FindObjectsByType<Lever>(FindObjectsSortMode.None);
                for (int i = 0; i < levers.Length; i++)
                {
                    var lever = levers[i];
                    if (lever == null || !lever.isActiveAndEnabled) continue;
                    if (!ReadBoolComponentField(lever, typeof(Lever), "activated")) continue;
                    if (!GateArraysContain(LeverUnlockablesField?.GetValue(lever) as UnlockablePropBase[],
                            LeverFsmGatesField?.GetValue(lever) as PlayMakerFSM[], go))
                        continue;
                    if (PersistentArrivalPolicy.LeftToItsLever(arriving: true, leverOn: true)) return true;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Gate-to-lever lookup failed: {ex.Message}");
            }
            return false;
        }

        private static bool GateArraysContain(UnlockablePropBase[]? props, PlayMakerFSM[]? fsms, GameObject go)
        {
            if (props != null)
            {
                for (int i = 0; i < props.Length; i++)
                {
                    var prop = props[i];
                    if (prop != null && prop.gameObject == go) return true;
                }
            }
            if (fsms != null)
            {
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm != null && fsm.gameObject == go) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Plays a live <c>StateChangeSequence</c> forward to the arriving value with the
        /// game's own non-returning <c>SetState(int)</c> so its OnEnter events run as the
        /// acting player's game ran them.
        /// </summary>
        private bool TryPlayStateChangeSequence(PersistentItem<int> item, StateChangeSequence sequence, int value)
        {
            if (item == null || sequence == null || StateChangeSequenceSetStateMethod == null) return false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    StateChangeSequenceSetStateMethod.Invoke(sequence, new object[] { value });
                    // SaveState reads stateValue through OnGetSaveState (the item is not value-
                    // overridden here), so SceneData holds the value this game reached too.
                    item.SaveState();
                }
                SilksongCoopPlugin.LogInfo(
                    $"[EnemySync] Arrived StateChangeSequence value {value} played on '{sequence.gameObject.name}'");
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed playing state change sequence: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Queues the one-second-later check of a saved object's FSM after a "done" value
        /// arrived (Silkbound PersistentApply.DoneState): the check runs once the value had
        /// time to play locally; a FSM busy with the local player's own interaction is left
        /// alone.
        /// </summary>
        private void ScheduleDoneFsmCheck(PersistentItem<bool> item)
        {
            try
            {
                var go = item?.gameObject;
                if (go == null) return;
                // Enemies are owned by enemy sync: their FSMs run their own death paths.
                if (go.GetComponent<HealthManager>() != null) return;
                var fsms = go.GetComponents<PlayMakerFSM>();
                if (fsms == null || fsms.Length == 0) return;
                var fsm = FSMUtility.FindFSMWithPersistentBool(fsms);
                if (fsm == null || fsm.Fsm == null) return;
                _pendingDoneFsm.Add((fsm, Time.unscaledTime + DoneFsmGraceSeconds));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed scheduling done FSM check: {ex.Message}");
            }
        }

        private void PumpPendingDoneFsms()
        {
            if (_pendingDoneFsm.Count == 0) return;
            float now = Time.unscaledTime;
            for (int i = _pendingDoneFsm.Count - 1; i >= 0; i--)
            {
                var entry = _pendingDoneFsm[i];
                if (entry.Fsm == null)
                {
                    _pendingDoneFsm.RemoveAt(i);
                    continue;
                }
                if (now < entry.DueAt) continue;
                _pendingDoneFsm.RemoveAt(i);
                try
                {
                    var states = BuildDoneChecks(entry.Fsm);
                    if (states == null) continue;
                    string? done = PersistentArrivalPolicy.DoneState(entry.Fsm.ActiveStateName, states);
                    if (done == null) continue;
                    SilksongCoopPlugin.LogInfo(
                        $"[EnemySync] Arrived done sends '{entry.Fsm.gameObject.name}' / {entry.Fsm.FsmName} from '{entry.Fsm.ActiveStateName}' to '{done}'");
                    CutsceneFollower.SetStateSafe(entry.Fsm, done);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Done FSM check failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Reduces a PlayMaker FSM to what <see cref="PersistentArrivalPolicy.DoneState"/>
        /// needs: for every state its name, the event its <c>BoolTest</c> of the
        /// <c>Activated</c> bool sends when true, and its transitions by event. Returns null
        /// when no state tests the Activated bool.
        /// </summary>
        private static List<PersistentFsmState>? BuildDoneChecks(PlayMakerFSM fsm)
        {
            var fsmStates = fsm?.FsmStates;
            if (fsmStates == null || fsmStates.Length == 0) return null;

            var result = new List<PersistentFsmState>(fsmStates.Length);
            bool anyCheck = false;
            for (int i = 0; i < fsmStates.Length; i++)
            {
                var state = fsmStates[i];
                if (state == null) continue;

                string? doneEvent = null;
                var actions = state.Actions;
                if (actions != null)
                {
                    for (int a = 0; a < actions.Length; a++)
                    {
                        if (actions[a] is HutongGames.PlayMaker.Actions.BoolTest test &&
                            test.boolVariable != null && test.boolVariable.Name == "Activated")
                        {
                            doneEvent = test.isTrue != null ? test.isTrue.Name : null;
                            if (doneEvent != null) break;
                        }
                    }
                }

                var transitions = new Dictionary<string, string>(StringComparer.Ordinal);
                var raw = state.Transitions;
                if (raw != null)
                {
                    for (int t = 0; t < raw.Length; t++)
                    {
                        var tr = raw[t];
                        if (tr == null) continue;
                        if (string.IsNullOrEmpty(tr.EventName) || string.IsNullOrEmpty(tr.ToState)) continue;
                        if (!transitions.ContainsKey(tr.EventName)) transitions[tr.EventName] = tr.ToState;
                    }
                }

                if (doneEvent != null) anyCheck = true;
                result.Add(new PersistentFsmState(state.Name, doneEvent, transitions));
            }
            return anyCheck ? result : null;
        }

        #endregion

        /// <summary>
        /// Applies the remaining hit count of a geo rock: updates the live FSM variable so
        /// later local hits decrement from the host's value, drives the rock's own damage
        /// FSM when the host already broke it, and mirrors the value into SceneData.geoRocks
        /// so saves and future scene loads agree. Returns false when the rock is not in the
        /// loaded scene (the caller keeps the packet pending).
        /// </summary>
        private bool TryApplyGeoRockHits(PersistentStatePacket packet)
        {
            EnsurePersistentIndex();
            if (_geoRocks == null || !_geoRocks.TryGetValue(packet.ItemKey, out var rock) || rock == null)
                return false;

            int targetHits = Math.Max(0, packet.Value);
            try
            {
                var data = rock.geoRockData;
                var fsm = rock.GetComponent<PlayMakerFSM>();
                var hitsVar = fsm != null ? fsm.FsmVariables?.GetFsmInt("Hits") : null;
                int current = hitsVar != null ? hitsVar.Value : (data != null ? data.hitsLeft : 0);

                // Reset the recoil direction before every "TAKE DAMAGE", matching
                // GeoRock.HitFromBreaker; Recoil reads "Attack Direction" from the FSM.
                var attackDirVar = fsm?.FsmVariables?.GetFsmFloat("Attack Direction");

                using (RemoteApplyScope.Begin())
                {
                    if (targetHits <= 0 && current > 0)
                    {
                        // Leave one hit on the FSM counter and send the same event a breaker
                        // hit sends: the FSM decrements to zero and plays its own break.
                        if (attackDirVar != null) attackDirVar.Value = 0f;
                        if (hitsVar != null) hitsVar.Value = 1;
                        if (data != null) data.hitsLeft = 0;
                        if (fsm != null && fsm.Active) fsm.SendEvent("TAKE DAMAGE");
                        // If the event was not consumed (FSM inactive/in a state without the
                        // transition), do not leave the counter one above the host value: the
                        // 1 Hz poll would read it back and echo the wrong count.
                        if (hitsVar != null && hitsVar.Value == 1) hitsVar.Value = 0;
                    }
                    else if (targetHits < current && targetHits > 0 && hitsVar != null && fsm != null)
                    {
                        // The host lost one hit: the FSM decrements "Hits" itself on
                        // "TAKE DAMAGE", so seed it one above the target and let the rock play
                        // its own hit behaviour (same path as HitFromBreaker).
                        if (attackDirVar != null) attackDirVar.Value = 0f;
                        hitsVar.Value = targetHits + 1;
                        if (fsm.Active) fsm.SendEvent("TAKE DAMAGE");
                        if (data != null) data.hitsLeft = targetHits;
                        if (hitsVar.Value == targetHits + 1) hitsVar.Value = targetHits;
                    }
                    else
                    {
                        if (hitsVar != null) hitsVar.Value = targetHits;
                        if (data != null) data.hitsLeft = targetHits;
                    }

                    if (data != null && !string.IsNullOrEmpty(data.sceneName) && !string.IsNullOrEmpty(data.id))
                    {
                        SceneData.instance.SaveMyState(new GeoRockData
                        {
                            sceneName = data.sceneName,
                            id = data.id,
                            hitsLeft = targetHits
                        });
                    }
                }

                RememberPersistentValue(packet.ItemKey, PersistentValueType.GeoRockHits, targetHits);
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying geo rock state: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Applies the remaining hit count of a multi-hit breakable to its private
        /// <c>hitsLeft</c> field. Returns false when the breakable is not in the loaded
        /// scene so the packet stays pending until the scene arrives.
        /// </summary>
        private bool TryApplyBreakableHits(PersistentStatePacket packet)
        {
            EnsureWorldIndexes();
            if (!_breakableIndex.TryGetValue(packet.ItemKey, out var breakable) || breakable == null)
                return false;

            if (breakable.IsBroken)
            {
                // Already destroyed locally; the final BreakableBroken event owns that state.
                RememberPersistentValue(packet.ItemKey, PersistentValueType.BreakableHits, 0);
                return true;
            }

            if (BreakableHitsLeftField == null) return true;

            int hits = Math.Max(0, packet.Value);
            try
            {
                int previousHits = (int)BreakableHitsLeftField.GetValue(breakable);
                using (RemoteApplyScope.Begin())
                {
                    BreakableHitsLeftField.SetValue(breakable, hits);
                }
                if (hits < previousHits)
                {
                    // The host lost a non-final hit: replay the harmless feedback the local
                    // intermediate Hit() path produces (wobble, shake, sound).
                    TryPlayRemoteBreakableHitFeedback(breakable);
                }
                RememberPersistentValue(packet.ItemKey, PersistentValueType.BreakableHits, hits);
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying breakable hit count: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Replays the harmless non-final hit feedback of a multi-hit Breakable on the
        /// receiving side: jitter wobble, camera shake and hit audio. Only the pieces whose
        /// signatures match the decompiled Breakable.Hit intermediate branch are called; no
        /// Hit() call, no onHit listeners, no counter changes. Failures are swallowed.
        /// </summary>
        private void TryPlayRemoteBreakableHitFeedback(Breakable breakable)
        {
            try
            {
                if (breakable == null) return;

                JitterSelfForTime? hitJitter = null;
                CameraShakeTarget? hitShake = null;
                AudioEvent hitAudioEvent = default(AudioEvent);
                bool hasHitAudioEvent = false;
                try
                {
                    if (BreakableHitJitterField != null)
                        hitJitter = BreakableHitJitterField.GetValue(breakable) as JitterSelfForTime;
                    if (BreakableHitShakeField != null)
                        hitShake = BreakableHitShakeField.GetValue(breakable) as CameraShakeTarget;
                    if (BreakableHitAudioEventField != null)
                    {
                        hitAudioEvent = (AudioEvent)BreakableHitAudioEventField.GetValue(breakable);
                        hasHitAudioEvent = true;
                    }
                }
                catch
                {
                }

                if (hitJitter != null)
                {
                    try { hitJitter.StartTimedJitter(); } catch { }
                }

                if (hitShake != null)
                {
                    try { hitShake.DoShake(breakable); } catch { }
                }

                if (hasHitAudioEvent)
                {
                    try { hitAudioEvent.SpawnAndPlayOneShot(breakable.transform.position); } catch { }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Applies a remote bool for a record that exists only in SceneData (enemy item drop
        /// pickup flags): writes the value through SceneData.PersistentBools.SetValue under
        /// RemoteApplyScope so future scene loads see the drop as already taken.
        /// </summary>
        private bool TryApplyDirectBoolRecord(PersistentStatePacket packet)
        {
            if (_enemyDrops == null || !_enemyDrops.TryGetValue(packet.ItemKey, out var drop) || drop == null)
                return false;
            if (EnemyDropItemDataField == null || EnemyDropDroppedIdField == null) return false;

            try
            {
                PersistentItemData<bool>? itemData = EnemyDropItemDataField.GetValue(drop) as PersistentItemData<bool>;
                string? droppedId = EnemyDropDroppedIdField.GetValue(drop) as string;
                if (itemData == null || string.IsNullOrEmpty(itemData.SceneName) || string.IsNullOrEmpty(droppedId))
                    return false;

                bool value = packet.Value != 0;
                using (RemoteApplyScope.Begin())
                {
                    SceneData.instance.PersistentBools.SetValue(new PersistentItemData<bool>
                    {
                        SceneName = itemData.SceneName,
                        ID = droppedId,
                        IsSemiPersistent = itemData.IsSemiPersistent,
                        Value = value
                    });
                }
                RememberPersistentValue(packet.ItemKey, PersistentValueType.Bool, value ? 1 : 0);
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying direct bool record: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Reports the remaining hit count of a multi-hit breakable after a local hit that
        /// did not destroy it. The final hit is covered by the BreakableBroken world event.
        /// </summary>
        public void OnLocalBreakableHits(Breakable breakable)
        {
            if (breakable == null || breakable.IsBroken) return;
            if (BreakableHitsLeftField == null) return;

            ulong key = WorldObjectKey.ComputeFresh(breakable.transform);
            if (key == 0) return;

            int hits;
            try
            {
                hits = (int)BreakableHitsLeftField.GetValue(breakable);
            }
            catch (Exception)
            {
                return;
            }
            if (hits <= 0) return;

            if (_persistentLastValue.TryGetValue(key, out var last) &&
                last.ValueType == PersistentValueType.BreakableHits && last.Value == hits)
            {
                return;
            }

            var packet = new PersistentStatePacket
            {
                Header = new PacketHeader(PacketType.PersistentState, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ItemKey = key,
                ValueType = PersistentValueType.BreakableHits,
                Value = hits,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            RecordPersistentStateForReplay(packet);
            SendLiveWorldChange(new ReplayItem { IsPersistent = true, Persistent = packet });
        }

        private void CachePendingPersistentState(PersistentStatePacket packet)
        {
            if (!_pendingPersistentStates.ContainsKey(packet.ItemKey))
            {
                while (_pendingPersistentStates.Count >= MaxPendingPersistentStates &&
                       _pendingPersistentOrder.Count > 0)
                {
                    ulong oldest = _pendingPersistentOrder.First!.Value;
                    _pendingPersistentOrder.RemoveFirst();
                    if (_pendingPersistentStates.Remove(oldest)) break;
                }

                _pendingPersistentOrder.AddLast(packet.ItemKey);
            }

            // Same rule as world events: revisions are only comparable within one origin,
            // so a second peer's update replaces a cached entry instead of being discarded.
            if (!_pendingPersistentStates.TryGetValue(packet.ItemKey, out var cached) ||
                cached.StateRevision == 0 || packet.StateRevision == 0 ||
                cached.OriginPeerId != packet.OriginPeerId ||
                RevisionLedger.IsNewer(packet.StateRevision, cached.StateRevision))
            {
                _pendingPersistentStates[packet.ItemKey] = packet;
            }
            _pendingPersistentRetryAt = Math.Min(_pendingPersistentRetryAt, Time.unscaledTime + 0.25f);
        }

        /// <summary>
        /// Rebuilds the key → object indexes for the active scene. Includes inactive objects
        /// so a door/lever/chest that activates later is still found by the pending-state
        /// pump instead of being retried forever.
        /// </summary>
        private void RebuildPersistentIndex()
        {
            var bools = new Dictionary<ulong, PersistentItem<bool>>();
            var ints = new Dictionary<ulong, PersistentItem<int>>();

            var boolItems = UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < boolItems.Length; i++)
            {
                var item = boolItems[i];
                if (item == null) continue;
                ulong key = WorldObjectKey.ComputePersistent(item.GetSceneName(), item.GetId(), (int)PersistentValueType.Bool);
                AddWorldIndexEntry(bools, key, item);
            }

            var intItems = UnityEngine.Object.FindObjectsByType<PersistentIntItem>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < intItems.Length; i++)
            {
                var item = intItems[i];
                if (item == null) continue;
                ulong key = WorldObjectKey.ComputePersistent(item.GetSceneName(), item.GetId(), (int)PersistentValueType.Int);
                AddWorldIndexEntry(ints, key, item);
            }

            var rocks = new Dictionary<ulong, GeoRock>();
            var geoRockObjects = UnityEngine.Object.FindObjectsByType<GeoRock>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < geoRockObjects.Length; i++)
            {
                var rock = geoRockObjects[i];
                if (rock == null) continue;
                string sceneName = rock.geoRockData != null && !string.IsNullOrEmpty(rock.geoRockData.sceneName)
                    ? rock.geoRockData.sceneName
                    : GameManager.GetBaseSceneName(rock.gameObject.scene.name);
                string id = rock.geoRockData != null && !string.IsNullOrEmpty(rock.geoRockData.id)
                    ? rock.geoRockData.id
                    : rock.gameObject.name;
                ulong key = WorldObjectKey.ComputePersistent(sceneName, id, (int)PersistentValueType.GeoRockHits);
                AddWorldIndexEntry(rocks, key, rock);
            }

            var drops = new Dictionary<ulong, PersistentEnemyItemDrop>();
            var dropObjects = UnityEngine.Object.FindObjectsByType<PersistentEnemyItemDrop>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < dropObjects.Length; i++)
            {
                var drop = dropObjects[i];
                if (drop == null) continue;
                if (EnemyDropItemDataField == null || EnemyDropDroppedIdField == null) break;
                PersistentItemData<bool>? itemData = EnemyDropItemDataField.GetValue(drop) as PersistentItemData<bool>;
                string? droppedId = EnemyDropDroppedIdField.GetValue(drop) as string;
                if (itemData == null || string.IsNullOrEmpty(itemData.SceneName) || string.IsNullOrEmpty(droppedId))
                    continue;
                ulong dropKey = WorldObjectKey.ComputePersistent(itemData.SceneName, droppedId, (int)PersistentValueType.Bool);
                AddWorldIndexEntry(drops, dropKey, drop);
            }

            var suspendedPlatforms = new Dictionary<ulong, SuspendedPlatformBase>();
            var platformCuts = UnityEngine.Object.FindObjectsByType<SuspendedPlatformCut>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < platformCuts.Length; i++)
            {
                var cut = platformCuts[i];
                if (cut == null || SuspendedPlatformPersistentField == null) continue;
                SuspendedPlatformBase? platform = null;
                for (var node = cut.transform; node != null; node = node.parent)
                {
                    platform = node.GetComponent<SuspendedPlatformBase>();
                    if (platform != null) break;
                }
                if (platform == null) continue;
                if (SuspendedPlatformPersistentField.GetValue(platform) is not PersistentBoolItem persistent) continue;
                ulong key = WorldObjectKey.ComputePersistent(
                    persistent.GetSceneName(), persistent.GetId(), (int)PersistentValueType.Bool);
                AddWorldIndexEntry(suspendedPlatforms, key, platform);
            }

            _geoRocks = rocks;
            _enemyDrops = drops;
            _suspendedPlatforms = suspendedPlatforms;
            _boolItems = bools;
            _intItems = ints;
            _persistentIndexScene = SceneManager.GetActiveScene().name;
            _persistentIndexDirty = false;
            _lastPersistentIndexRebuildAt = Time.unscaledTime;
        }

        private void EnsurePersistentIndex()
        {
            bool sceneChanged = _boolItems == null || _intItems == null ||
                !string.Equals(_persistentIndexScene, SceneManager.GetActiveScene().name, StringComparison.Ordinal);
            if (sceneChanged)
            {
                RebuildPersistentIndex();
                return;
            }

            if (_persistentIndexDirty &&
                Time.unscaledTime - _lastPersistentIndexRebuildAt >= MinDirtyPersistentIndexRebuildInterval)
            {
                RebuildPersistentIndex();
            }
        }

        private void PumpPendingPersistentStates()
        {
            if (_pendingPersistentStates.Count == 0) return;
            if (Time.unscaledTime < _pendingPersistentRetryAt) return;

            EnsurePersistentIndex();

            List<ulong>? applied = null;
            List<ulong>? stale = null;
            foreach (var pair in _pendingPersistentStates)
            {
                // A newer revision may have been applied directly after this packet was
                // queued (for example when the object streamed in while the pump was
                // waiting). Re-checking here prevents the old cached value from rolling the
                // door/chest/lift back and persisting that rollback through SaveState.
                if (IsStalePersistentState(pair.Value))
                {
                    (stale ??= new List<ulong>()).Add(pair.Key);
                    continue;
                }

                if (!TryApplyPersistentState(pair.Value)) continue;
                _appliedPersistentRevisions.Record(pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId);
                if (_plugin?.SessionState?.IsHost == true) RelayGuestPersistentStateOnHost(pair.Value);
                (applied ??= new List<ulong>()).Add(pair.Key);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    _pendingPersistentStates.Remove(stale[i]);
                    _pendingPersistentOrder.Remove(stale[i]);
                }
            }

            if (applied != null || stale != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                    {
                        _pendingPersistentStates.Remove(applied[i]);
                        _pendingPersistentOrder.Remove(applied[i]);
                    }
                }

                _pendingPersistentRetryAt = Time.unscaledTime + 0.5f;
            }

            if (_pendingPersistentStates.Count > 0)
            {
                // Entries still could not be applied (also after a mixed pass that applied
                // some and left others). Always ask for a fresh index on the next attempt —
                // only doing it when a whole pass applied nothing left lazily created objects
                // unfindable while the rest retried. When nothing changed at all, back off to
                // 5 s; the rebuild itself is throttled in EnsurePersistentIndex.
                _persistentIndexDirty = true;
                if (applied == null && stale == null)
                    _pendingPersistentRetryAt = Time.unscaledTime + 5f;
            }

        }

        /// <summary>
        /// Compares the current scene's persistent bool/int items against the last value
        /// this controller remembers and broadcasts any change. This covers doors, chests
        /// and lifts whose script changes the value without routing through the
        /// <c>SaveState</c> postfix (the common path is already event-driven).
        /// </summary>
        private void PollPersistentStateChanges()
        {
            if (Time.unscaledTime < _persistentPollAt) return;
            _persistentPollAt = Time.unscaledTime + PersistentPollInterval;

            EnsurePersistentIndex();

            if (_boolItems != null)
            {
                foreach (var pair in _boolItems)
                {
                    var item = pair.Value;
                    if (item == null || !item.HasLoadedValue) continue;

                    int value = item.GetCurrentValue() ? 1 : 0;
                    if (_persistentLastValue.TryGetValue(pair.Key, out var last) &&
                        last.ValueType == PersistentValueType.Bool)
                    {
                        if (last.Value == value) continue;
                        OnLocalPersistentState(item.GetSceneName(), item.GetId(), PersistentValueType.Bool, value);
                    }
                    else
                    {
                        // Seed the cache with the scene's initial state. Only the "on" values
                        // of the host's world (a door, lever, chest or cache opened earlier,
                        // in this session or in the host's save) are announced and recorded
                        // for replay, so a guest entering the room sees the same opened world;
                        // "off" values are seeded silently to keep the channel quiet.
                        if (value == 1 && ShouldBroadcastPersistentSeed())
                        {
                            OnLocalPersistentState(item.GetSceneName(), item.GetId(), PersistentValueType.Bool, value);
                        }
                        RememberPersistentValue(pair.Key, PersistentValueType.Bool, value);
                    }
                }
            }

            if (_intItems != null)
            {
                foreach (var pair in _intItems)
                {
                    var item = pair.Value;
                    if (item == null || !item.HasLoadedValue) continue;

                    int value = item.GetCurrentValue();
                    if (_persistentLastValue.TryGetValue(pair.Key, out var last) &&
                        last.ValueType == PersistentValueType.Int)
                    {
                        if (last.Value == value) continue;
                        OnLocalPersistentState(item.GetSceneName(), item.GetId(), PersistentValueType.Int, value);
                    }
                    else
                    {
                        RememberPersistentValue(pair.Key, PersistentValueType.Int, value);
                    }
                }
            }

            if (_geoRocks != null)
            {
                foreach (var pair in _geoRocks)
                {
                    var rock = pair.Value;
                    if (rock == null || rock.geoRockData == null) continue;
                    string sceneName = rock.geoRockData.sceneName;
                    string id = rock.geoRockData.id;
                    if (string.IsNullOrEmpty(sceneName) || string.IsNullOrEmpty(id)) continue;

                    int hits = GetGeoRockLiveHits(rock);
                    if (_persistentLastValue.TryGetValue(pair.Key, out var last) &&
                        last.ValueType == PersistentValueType.GeoRockHits)
                    {
                        if (last.Value == hits) continue;
                        OnLocalPersistentState(sceneName, id, PersistentValueType.GeoRockHits, hits);
                    }
                    else
                    {
                        // Seed silently like the other persistent items: broadcasting every
                        // untouched rock on scene load would flood the reliable channel.
                        RememberPersistentValue(pair.Key, PersistentValueType.GeoRockHits, hits);
                    }
                }
            }
        }

        /// <summary>
        /// Current remaining hits of a geo rock. Prefers the live FSM counter (it changes
        /// on every hit before GeoRock.SaveState runs); falls back to the serialized value.
        /// </summary>
        private static int GetGeoRockLiveHits(GeoRock rock)
        {
            try
            {
                if (rock.gameObject.activeInHierarchy)
                {
                    var fsm = rock.GetComponent<PlayMakerFSM>();
                    var hitsVar = fsm != null ? fsm.FsmVariables?.GetFsmInt("Hits") : null;
                    if (hitsVar != null) return hitsVar.Value;
                }
            }
            catch (Exception)
            {
            }
            return rock.geoRockData != null ? rock.geoRockData.hitsLeft : 0;
        }

        /// <summary>
        /// Whether scene-seed "on" persistent values are announced: always while solo (the
        /// replay cache keeps them for the next join), and only as host during a session
        /// (a guest never pushes its own save's world state onto the host).
        /// </summary>
        private static bool ShouldBroadcastPersistentSeed()
        {
            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session == null) return false;
            if (session.IsConnected != true) return true;
            return session.IsHost == true;
        }

        /// <summary>
        /// Seeds the local "last value" cache so the poll does not re-broadcast a value
        /// that already matches what the peer is expected to have.
        /// </summary>
        private void RememberPersistentValue(ulong key, PersistentValueType valueType, int value)
        {
            _persistentLastValue[key] = new PersistentStatePacket
            {
                ItemKey = key,
                ValueType = valueType,
                Value = value
            };
        }

        /// <summary>True when the transport accepted the packet for delivery.</summary>
        private bool SendPersistentPacket(PersistentStatePacket packet, NetworkPeerId? target = null)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null) return false;
            bool ownOrigin = packet.OriginPeerId == _revisionOrigin;
            if (!ownOrigin && _plugin?.SessionState?.IsHost != true) return false;
            if (ownOrigin) packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position, target: target);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending persistent state: {ex.Message}");
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private T? FindObjectByKey<T>(ulong key, float x, float y) where T : Component
        {
            var sceneHandle = SceneManager.GetActiveScene().handle;
            var objects = UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None);
            T? exact = null;
            T? nearby = null;
            bool ambiguousPosition = false;
            foreach (var component in objects)
            {
                if (!IsWorldPositionMatch(component, sceneHandle, x, y)) continue;

                if (WorldObjectKey.ComputeFresh(component.transform) == key)
                {
                    if (exact != null) return null;
                    exact = component;
                }

                if (nearby != null) ambiguousPosition = true;
                nearby = component;
            }

            // A hierarchy change can move the path hash to a different object. The
            // receiving peer may only fall back to a unique position in the same scene.
            return exact ?? (ambiguousPosition ? null : nearby);
        }

        private static bool IsWorldPositionMatch(Component? component, int sceneHandle, float x, float y)
        {
            if (component == null || !component.gameObject.activeInHierarchy ||
                component.gameObject.scene.handle != sceneHandle)
                return false;

            var pos = component.transform.position;
            return WorldObjectMatch.IsAtPropPosition(pos.x, pos.y, x, y);
        }

        /// <summary>
        /// Rebuilds the Breakable/Gate exact-key indexes when the active scene changed. The
        /// scans use the default active-only semantics, matching the previous per-event
        /// FindObjectByKey scan.
        /// </summary>
        private void EnsureWorldIndexes()
        {
            var activeScene = SceneManager.GetActiveScene();
            if (!_worldIndexDirty &&
                _worldIndexSceneHandle == activeScene.handle &&
                string.Equals(_worldIndexScene, activeScene.name, StringComparison.Ordinal))
            {
                return;
            }

            _breakableIndex.Clear();
            _gateIndex.Clear();

            var breakables = UnityEngine.Object.FindObjectsByType<Breakable>(FindObjectsSortMode.None);
            for (int i = 0; i < breakables.Length; i++)
            {
                var breakable = breakables[i];
                if (breakable == null || breakable.gameObject.scene.handle != activeScene.handle) continue;
                ulong key = WorldObjectKey.ComputeFresh(breakable.transform);
                AddWorldIndexEntry(_breakableIndex, key, breakable);
            }

            var gates = UnityEngine.Object.FindObjectsByType<Gate>(FindObjectsSortMode.None);
            for (int i = 0; i < gates.Length; i++)
            {
                var gate = gates[i];
                if (gate == null || gate.gameObject.scene.handle != activeScene.handle) continue;
                ulong key = WorldObjectKey.ComputeFresh(gate.transform);
                AddWorldIndexEntry(_gateIndex, key, gate);
            }

            _worldIndexScene = activeScene.name;
            _worldIndexSceneHandle = activeScene.handle;
            _worldIndexDirty = false;
        }

        private static void AddWorldIndexEntry<T>(Dictionary<ulong, T> index, ulong key, T component)
            where T : Component
        {
            if (key != 0 && !index.TryAdd(key, component)) index[key] = null!;
        }

        /// <summary>Checks that the cached object still has the same path and position.</summary>
        private T? FindIndexedWorldObject<T>(Dictionary<ulong, T> index, ulong key, float x, float y)
            where T : Component
        {
            if (key == 0 || !index.TryGetValue(key, out var component) ||
                !IsWorldPositionMatch(component, _worldIndexSceneHandle, x, y))
                return null;

            if (WorldObjectKey.ComputeFresh(component.transform) == key) return component;

            // Do not reinsert under the new key. A sibling swap may already have
            // assigned that key to another indexed object.
            index.Remove(key);
            return null;
        }

        #endregion
    }
}
