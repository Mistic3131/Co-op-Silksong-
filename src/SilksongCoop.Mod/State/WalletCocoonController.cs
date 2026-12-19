using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Hooks;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Shared death-wallet cocoon (additive packet 0x66): when a player dies while the shared
    /// wallet is active, the money the game moved out of the wallet into the player's
    /// HeroCorpseMoneyPool is shared. Every connected peer in that room sees a cocoon at the
    /// death spot; any player can break it with a hit, after which the money returns to the
    /// shared wallet exactly once. The dying player's game (the cocoon's Owner) is the
    /// authority for the payout: when a partner breaks the cocoon the Owner credits the
    /// shared wallet, so two simultaneous breaks cannot pay twice.
    /// </summary>
    public static class WalletCocoonController
    {
        private const float VisualRefreshIntervalSeconds = 0.25f;

        /// <summary>Tint of the local player's OWN cocoon (world replica and map markers).</summary>
        internal static readonly Color OwnCocoonColor = new Color(1.00f, 0.84f, 0.35f, 1f); // warm gold

        /// <summary>Tint of a PARTNER's cocoon (world replica and map markers), distinct from the own one.</summary>
        internal static readonly Color FriendCocoonColor = new Color(0.55f, 0.70f, 1.00f, 1f); // cool blue

        /// <summary>Active cocoons known to this game (one per owner).</summary>
        private static readonly WalletCocoonState State = new WalletCocoonState();

        /// <summary>Look-only cocoon replicas spawned by this mod, keyed by cocoon id.</summary>
        private static readonly Dictionary<Guid, GameObject> Visuals = new Dictionary<Guid, GameObject>();

        /// <summary>Peers already sent the current active cocoons (late-join catch-up).</summary>
        private static readonly HashSet<ulong> KnownPeers = new HashSet<ulong>();

        private static bool _installed;
        private static bool _wasConnected;
        private static bool _localCocoonChecked;
        private static float _nextVisualRefreshAt;
        private static string _lastScene = string.Empty;

        /// <summary>Registers the packet handler and installs the game hooks. Idempotent.</summary>
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                ExtendedPacketRouting.Register(PacketType.WalletCocoon, HandlePacket);
                ExtendedPacketRouting.Register(PacketType.WalletCocoonExtra, HandleExtraPacket);
                WalletCocoonHooks.Install();
                MapCocoonMarker.EnsureExists();
                SilksongCoopPlugin.LogInfo("[Economy] Shared wallet cocoon installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Wallet cocoon install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the packet handler, hooks and every local cocoon replica.</summary>
        public static void Uninstall()
        {
            try { ExtendedPacketRouting.Unregister(PacketType.WalletCocoon); }
            catch { }
            try { ExtendedPacketRouting.Unregister(PacketType.WalletCocoonExtra); }
            catch { }
            try { MapCocoonMarker.DestroyExisting(); }
            catch { }
            try { WalletCocoonHooks.Uninstall(); }
            catch { }
            ResetAll();
            _installed = false;
        }

        /// <summary>Once per frame: keeps replicas in sync with the current room and catches up late peers.</summary>
        public static void Tick()
        {
            if (!_installed) return;
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (plugin == null || session?.IsConnected != true)
                {
                    if (_wasConnected) ResetAll();
                    return;
                }

                if (!plugin.CanTrackCurrency)
                {
                    RemoveAllVisuals();
                    return;
                }

                if (!_wasConnected)
                {
                    _wasConnected = true;
                    _localCocoonChecked = false;
                    KnownPeers.Clear();
                }

                AdoptExistingLocalCocoon(plugin, session);
                SendActiveCocoonsToNewPeers(plugin, session);

                string scene = CurrentSceneName();
                float now = Time.unscaledTime;
                if (scene != _lastScene || now >= _nextVisualRefreshAt)
                {
                    _lastScene = scene;
                    _nextVisualRefreshAt = now + VisualRefreshIntervalSeconds;
                    SyncVisuals(scene);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Wallet cocoon tick error: {ex.Message}");
            }
        }

        /// <summary>
        /// Called by <see cref="WalletCocoonHooks"/> after the game's lethal death step moved
        /// money out of the wallet into the hero corpse pool.
        /// </summary>
        public static void OnLocalDeathStep(int poolBefore, int poolAfter, int geoBefore, int geoAfter,
            string scene, string markerGuid, float deathX, float deathY)
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null || plugin.SessionState?.IsConnected != true || !plugin.CanTrackCurrency) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                ulong localOwner = plugin.SessionState.LocalPeerId?.Value ?? 0;
                if (localOwner == 0 || string.IsNullOrEmpty(scene)) return;

                int poolFromWallet = Math.Max(0, poolAfter);
                int oldPool = Math.Max(0, poolBefore);
                var existing = State.FindByOwner(localOwner);
                if (existing != null && existing.Amount > oldPool) oldPool = existing.Amount;

                int amount = WalletCocoonRule.PoolAfterDeath(oldPool, poolFromWallet, PacketValidator.MaxReasonableCurrency);
                if (amount <= 0)
                {
                    pd.HeroCorpseMoneyPool = 0;
                    return;
                }

                // Keep the previous unbroken cocoon's money in the new cocoon (the game alone
                // overwrites HeroCorpseMoneyPool and would lose it).
                pd.HeroCorpseMoneyPool = amount;

                if (poolFromWallet > 0)
                {
                    plugin.VitalsSync.OnLocalCurrencyChanged(
                        Core.Protocol.Packets.CurrencyType.Rosaries,
                        WalletCocoonRule.WalletDeltaOnDeath(poolFromWallet), 0, Guid.NewGuid(), 0);
                    plugin.ScheduleWalletReconcile();
                }

                Guid cocoonId = Guid.NewGuid();
                string marker = markerGuid ?? string.Empty;
                Vector2 deathSceneSize = pd.HeroDeathSceneSize;
                State.ApplySpawn(localOwner, cocoonId, scene, marker, deathX, deathY, amount,
                    (byte)Core.Protocol.Packets.CurrencyType.Rosaries, out var replaced,
                    deathSceneSize.x, deathSceneSize.y);
                if (replaced != null) RemoveVisual(replaced.CocoonId);

                var entry = State.FindById(cocoonId);
                if (entry != null)
                {
                    if (string.Equals(scene, CurrentSceneName(), StringComparison.Ordinal))
                        EnsureVisual(entry);
                    SendToAll(BuildPacket(WalletCocoonKind.Spawn, entry));
                    SendExtraToAll(entry);
                }

                SilksongCoopPlugin.LogInfo(
                    $"[Economy] Death: wallet cocoon holds {amount} rosaries in '{scene}' (moved from wallet {poolFromWallet}, kept old {oldPool})");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] OnLocalDeathStep error: {ex.Message}");
            }
        }

        /// <summary>Whether the local player's game currently tracks its own unbroken cocoon.</summary>
        public static bool HasLocalCocoon()
        {
            try
            {
                ulong localOwner = SilksongCoopPlugin.Instance?.SessionState?.LocalPeerId?.Value ?? 0;
                return localOwner != 0 && State.FindByOwner(localOwner) != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Called when the game's own <c>HeroController.CocoonBroken</c> ran locally for the
        /// local player's cocoon. The game already paid the money back through
        /// <c>CurrencyManager.AddCurrency</c> (which the currency hook broadcasts to the shared
        /// wallet), so only the peers are notified and the local state is closed.
        /// </summary>
        public static void OnVanillaCocoonBroken()
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                ulong localOwner = plugin?.SessionState?.LocalPeerId?.Value ?? 0;
                if (localOwner == 0) return;
                var entry = State.FindByOwner(localOwner);
                if (entry == null) return;
                if (!State.ApplyBreak(entry.CocoonId, out _)) return;

                RemoveVisual(entry.CocoonId);
                DestroyVanillaCocoonInScene();
                SendToAll(BuildPacket(WalletCocoonKind.Broken, entry));
                SilksongCoopPlugin.LogInfo($"[Economy] Own cocoon broken (vanilla): {entry.Amount} rosaries returned to the shared wallet");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] OnVanillaCocoonBroken error: {ex.Message}");
            }
        }

        /// <summary>Called after the local player's attack started: breaks a replica in reach.</summary>
        public static void OnLocalAttack(HeroController hero)
        {
            try
            {
                if (hero == null) return;
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin?.SessionState?.IsConnected != true || !plugin.CanTrackCurrency) return;

                Vector3 pos = hero.transform.position;
                bool facingRight = hero.cState == null || hero.cState.facingRight;
                string scene = CurrentSceneName();
                WalletCocoonEntry? hit = null;

                foreach (var entry in State.Snapshot())
                {
                    if (!string.Equals(entry.Scene, scene, StringComparison.Ordinal)) continue;
                    if (!Visuals.TryGetValue(entry.CocoonId, out var go) || go == null) continue;
                    Vector3 at = go.transform.position;
                    if (WalletCocoonRule.IsInHitReach(pos.x, pos.y, facingRight, at.x, at.y))
                    {
                        hit = entry;
                        break;
                    }
                }

                if (hit != null) BreakLocal(hit);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] OnLocalAttack error: {ex.Message}");
            }
        }

        private static void BreakLocal(WalletCocoonEntry entry)
        {
            if (!State.ApplyBreak(entry.CocoonId, out var broken) || broken == null) return;

            RemoveVisual(broken.CocoonId);
            SendToAll(BuildPacket(WalletCocoonKind.Broken, broken));

            ulong localOwner = SilksongCoopPlugin.Instance?.SessionState?.LocalPeerId?.Value ?? 0;
            if (broken.Owner == localOwner)
            {
                // This player owns the cocoon: pay it back to the shared wallet exactly once
                // and clear the local corpse fields so the game cannot pay it again.
                ClearLocalCocoonFields();
                DestroyVanillaCocoonInScene();
                CreditSharedWallet(broken.Amount);
            }

            SilksongCoopPlugin.LogInfo(
                $"[Economy] Cocoon broken locally: {broken.Amount} rosaries return to the shared wallet (owner peer {broken.Owner})");
        }

        private static void CreditSharedWallet(int amount)
        {
            if (amount <= 0) return;
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null || plugin.SessionState?.IsConnected != true || !plugin.CanTrackCurrency) return;
            plugin.VitalsSync.OnLocalCurrencyChanged(
                Core.Protocol.Packets.CurrencyType.Rosaries, amount, 0, Guid.NewGuid(), 0);
            plugin.ScheduleWalletReconcile();
        }

        private static void ClearLocalCocoonFields()
        {
            try
            {
                var pd = PlayerData.instance;
                if (pd == null) return;
                pd.HeroCorpseScene = string.Empty;
                pd.HeroCorpseMarkerGuid = null;
                pd.HeroCorpseMoneyPool = 0;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] ClearLocalCocoonFields error: {ex.Message}");
            }
        }

        private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            WalletCocoonPacket packet;
            try
            {
                packet = WalletCocoonPacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }

            if (reader.Remaining != 0) return false;
            if (!WalletCocoonPacket.Validate(packet)) return false;

            try
            {
                HandleValidatedPacket(peer, packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Wallet cocoon packet from {peer.Value} failed: {ex.Message}");
            }
            return true;
        }

        private static void HandleValidatedPacket(NetworkPeerId peer, WalletCocoonPacket packet)
        {
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            if (plugin == null || session?.IsConnected != true) return;
            if (!plugin.CanTrackCurrency) return;
            ulong localOwner = session.LocalPeerId?.Value ?? 0;

            if (packet.Kind == (byte)WalletCocoonKind.Spawn)
            {
                // The dying player's own game announces its cocoon; a peer repeating it
                // (late-join catch-up, reconnect) is fine as long as the Owner is in this
                // session. A packet claiming an unknown owner is rejected.
                if (packet.Owner != peer.Value && !IsSessionOwner(session, packet.Owner)) return;

                bool accepted = State.ApplySpawn(packet.Owner, packet.CocoonId, packet.Scene ?? string.Empty,
                    packet.MarkerGuid ?? string.Empty, packet.X, packet.Y, packet.Amount, packet.Currency, out var replaced);
                if (replaced != null) RemoveVisual(replaced.CocoonId);
                if (!accepted) return;

                SilksongCoopPlugin.LogInfo(
                    $"[Economy] Partner cocoon spawn: {packet.Amount} rosaries in '{packet.Scene}' (owner peer {packet.Owner})");
                if (string.Equals(packet.Scene, CurrentSceneName(), StringComparison.Ordinal))
                {
                    var entry = State.FindById(packet.CocoonId);
                    if (entry != null) EnsureVisual(entry);
                }
                return;
            }

            if (packet.Kind == (byte)WalletCocoonKind.Broken)
            {
                bool known = State.ApplyBreak(packet.CocoonId, out var broken);
                RemoveVisual(packet.CocoonId);
                if (!known || broken == null) return;

                if (broken.Owner == localOwner)
                {
                    // A partner broke this player's cocoon: the Owner's game pays it back to
                    // the shared wallet once and closes the local cocoon so it cannot pay twice.
                    ClearLocalCocoonFields();
                    DestroyVanillaCocoonInScene();
                    CreditSharedWallet(broken.Amount);
                }

                SilksongCoopPlugin.LogInfo(
                    $"[Economy] Partner broke the cocoon: {broken.Amount} rosaries returned to the shared wallet (owner peer {broken.Owner})");
            }
        }

        private static WalletCocoonPacket BuildPacket(WalletCocoonKind kind, WalletCocoonEntry entry)
        {
            return new WalletCocoonPacket
            {
                Header = new PacketHeader(PacketType.WalletCocoon, NetworkChannels.World, 0, NetworkClock.NowMs),
                Kind = (byte)kind,
                Currency = entry.Currency,
                Owner = entry.Owner,
                CocoonId = entry.CocoonId,
                Scene = entry.Scene ?? string.Empty,
                MarkerGuid = entry.MarkerGuid ?? string.Empty,
                X = entry.X,
                Y = entry.Y,
                Amount = entry.Amount
            };
        }

        private static WalletCocoonExtraPacket? BuildExtraPacket(WalletCocoonEntry entry)
        {
            if (entry == null) return null;
            if (entry.SceneWidth <= 0f || entry.SceneHeight <= 0f) return null;
            return new WalletCocoonExtraPacket
            {
                Header = new PacketHeader(PacketType.WalletCocoonExtra, NetworkChannels.World, 0, NetworkClock.NowMs),
                Owner = entry.Owner,
                CocoonId = entry.CocoonId,
                SceneWidth = entry.SceneWidth,
                SceneHeight = entry.SceneHeight
            };
        }

        private static void SendExtraToAll(WalletCocoonEntry entry)
        {
            var extra = BuildExtraPacket(entry);
            if (!extra.HasValue) return;
            var plugin = SilksongCoopPlugin.Instance;
            var transport = plugin?.ActiveTransport;
            if (plugin == null || transport == null || plugin.SessionState?.IsConnected != true) return;
            if (!WalletCocoonExtraPacket.Validate(extra.Value)) return;
            PacketSender.SendToAll(transport, extra.Value, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                WalletCocoonExtraPacket.MaxWireSize, plugin.MenuUI?.Diagnostics, "[WalletCocoon]");
        }

        private static bool HandleExtraPacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            WalletCocoonExtraPacket packet;
            try
            {
                packet = WalletCocoonExtraPacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }

            if (reader.Remaining != 0) return false;
            if (!WalletCocoonExtraPacket.Validate(packet)) return false;

            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (plugin == null || session?.IsConnected != true) return true;
                if (!plugin.CanTrackCurrency) return true;
                if (packet.Owner != peer.Value && !IsSessionOwner(session, packet.Owner)) return true;
                if (State.ApplySceneSize(packet.CocoonId, packet.SceneWidth, packet.SceneHeight))
                {
                    SilksongCoopPlugin.LogInfo(
                        $"[Economy] Cocoon scene size: {packet.SceneWidth:0}x{packet.SceneHeight:0} (owner peer {packet.Owner})");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Wallet cocoon extra packet from {peer.Value} failed: {ex.Message}");
            }
            return true;
        }

        /// <summary>Snapshot of the active wallet cocoons (used by the map marker).</summary>
        internal static WalletCocoonEntry[] SnapshotEntries() => State.Snapshot();

        /// <summary>
        /// World position of the cocoon in its room: the corpse marker the vanilla cocoon
        /// follows (HeroCorpseMarkerFollow) when the marker resolves locally, otherwise the
        /// death position the owner sent. Used both for the look-only replica and the map icon.
        /// </summary>
        internal static Vector3 ResolveCocoonWorldPosition(WalletCocoonEntry entry)
        {
            if (entry == null) return Vector3.zero;
            var marker = ResolveMarker(entry);
            if (marker != null) return marker.transform.position;
            return new Vector3(entry.X, entry.Y, 0f);
        }

        private static bool IsSessionOwner(CoopSessionState session, ulong owner)
        {
            if (owner == 0) return false;
            if (session.LocalPeerId.HasValue && session.LocalPeerId.Value.Value == owner) return true;
            var peers = session.RemotePeerIds;
            if (peers == null) return false;
            for (int i = 0; i < peers.Count; i++)
                if (peers[i].Value == owner) return true;
            return false;
        }

        /// <summary>
        /// Registers the local player's own unbroken cocoon saved in PlayerData at the start
        /// of a session (left from single-player or an earlier session / reconnect) and
        /// announces it, so every partner sees and can break it. Runs once per connection
        /// after the save is ready; a cocoon already known from a fresh death is left alone.
        /// </summary>
        private static void AdoptExistingLocalCocoon(SilksongCoopPlugin plugin, CoopSessionState session)
        {
            if (_localCocoonChecked || !plugin.IsSaveReady) return;
            ulong localOwner = session.LocalPeerId?.Value ?? 0;
            if (localOwner == 0) return;
            var pd = PlayerData.instance;
            if (pd == null) return;
            _localCocoonChecked = true;
            try
            {
                if (State.FindByOwner(localOwner) != null) return;
                string scene = pd.HeroCorpseScene ?? string.Empty;
                int amount = pd.HeroCorpseMoneyPool;
                if (string.IsNullOrEmpty(scene) || amount <= 0) return;
                amount = Math.Min(amount, PacketValidator.MaxReasonableCurrency);
                string marker = pd.HeroCorpseMarkerGuid != null && pd.HeroCorpseMarkerGuid.Length > 0
                    ? Convert.ToBase64String(pd.HeroCorpseMarkerGuid)
                    : string.Empty;
                Vector2 pos = pd.HeroDeathScenePos;
                Vector2 sceneSize = pd.HeroDeathSceneSize;
                Guid cocoonId = Guid.NewGuid();
                if (!State.ApplySpawn(localOwner, cocoonId, scene, marker, pos.x, pos.y, amount,
                        (byte)Core.Protocol.Packets.CurrencyType.Rosaries, out _,
                        sceneSize.x, sceneSize.y)) return;
                var entry = State.FindById(cocoonId);
                if (entry == null) return;
                SilksongCoopPlugin.LogInfo(
                    $"[Economy] Announcing existing local cocoon: {amount} rosaries in '{scene}'");
                SendToAll(BuildPacket(WalletCocoonKind.Spawn, entry));
                SendExtraToAll(entry);
                if (string.Equals(scene, CurrentSceneName(), StringComparison.Ordinal))
                    EnsureVisual(entry);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] AdoptExistingLocalCocoon error: {ex.Message}");
            }
        }

        private static void SendToAll(WalletCocoonPacket packet)
        {
            var plugin = SilksongCoopPlugin.Instance;
            var transport = plugin?.ActiveTransport;
            if (plugin == null || transport == null || plugin.SessionState?.IsConnected != true) return;
            if (!WalletCocoonPacket.Validate(packet)) return;
            PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                WalletCocoonPacket.MaxWireSize, plugin.MenuUI?.Diagnostics, "[WalletCocoon]");
        }

        private static void SendTo(INetworkTransport transport, NetworkPeerId peer, WalletCocoonPacket packet)
        {
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null) return;
            PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                WalletCocoonPacket.MaxWireSize, plugin.MenuUI?.Diagnostics, "[WalletCocoon]");
        }

        private static void SendTo(INetworkTransport transport, NetworkPeerId peer, WalletCocoonExtraPacket packet)
        {
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null) return;
            PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                WalletCocoonExtraPacket.MaxWireSize, plugin.MenuUI?.Diagnostics, "[WalletCocoon]");
        }

        private static void SendActiveCocoonsToNewPeers(SilksongCoopPlugin plugin, CoopSessionState session)
        {
            var transport = plugin.ActiveTransport;
            if (transport == null) return;
            var peers = session.RemotePeerIds;
            if (peers == null || peers.Count == 0)
            {
                KnownPeers.Clear();
                return;
            }

            var present = new HashSet<ulong>();
            var handshake = plugin.HandshakeCoordinator;
            for (int i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                present.Add(peer.Value);
                // Wait until currency sharing with this peer is live: a Spawn sent before
                // its save/wallet is ready is dropped on the other side and would never
                // be repeated.
                if (handshake == null || !handshake.CanShareWith(peer, SaveSharing.Currency)) continue;
                if (!KnownPeers.Add(peer.Value)) continue;
                foreach (var entry in State.Snapshot())
                {
                    var packet = BuildPacket(WalletCocoonKind.Spawn, entry);
                    if (WalletCocoonPacket.Validate(packet)) SendTo(transport, peer, packet);
                    var extra = BuildExtraPacket(entry);
                    if (extra.HasValue && WalletCocoonExtraPacket.Validate(extra.Value))
                        SendTo(transport, peer, extra.Value);
                }
            }

            if (KnownPeers.Count > present.Count)
            {
                var stale = new List<ulong>();
                foreach (var id in KnownPeers)
                    if (!present.Contains(id)) stale.Add(id);
                for (int i = 0; i < stale.Count; i++) KnownPeers.Remove(stale[i]);
            }
        }

        private static void SyncVisuals(string scene)
        {
            var activeIds = new HashSet<Guid>();
            foreach (var entry in State.Snapshot())
            {
                activeIds.Add(entry.CocoonId);
                if (string.Equals(entry.Scene, scene, StringComparison.Ordinal)) EnsureVisual(entry);
                else RemoveVisual(entry.CocoonId);
            }

            // Own vanilla cocoon in this room: gold, so it differs from a partner's blue replica.
            TintVanillaOwnCocoonInScene();

            if (Visuals.Count == 0) return;
            var remove = new List<Guid>();
            foreach (var pair in Visuals)
            {
                if (pair.Value == null || !activeIds.Contains(pair.Key)) remove.Add(pair.Key);
            }
            for (int i = 0; i < remove.Count; i++) RemoveVisual(remove[i]);
        }

        private static bool EnsureVisual(WalletCocoonEntry entry)
        {
            if (Visuals.TryGetValue(entry.CocoonId, out var existing) && existing != null)
            {
                PlaceAt(existing, entry);
                return true;
            }
            if (Visuals.ContainsKey(entry.CocoonId)) Visuals.Remove(entry.CocoonId);

            // The dying player's own game may already show the game's interactive cocoon
            // (spawned by CustomSceneManager when the room loads): do not duplicate it.
            // A vanilla cocoon in this room belongs to the LOCAL player: a partner's cocoon
            // still needs its look-only replica even when both players died in the same room.
            ulong localOwner = SilksongCoopPlugin.Instance?.SessionState?.LocalPeerId?.Value ?? 0;
            if (entry.Owner == localOwner && HasVanillaCocoonInScene()) return false;

            var prefab = ResolvePrefab();
            if (prefab == null) return false;

            GameObject cocoon;
            var holder = new GameObject("WalletCocoonHolder");
            holder.SetActive(false);
            try
            {
                cocoon = UnityEngine.Object.Instantiate(prefab, holder.transform);
                cocoon.name = "Wallet Cocoon (Coop)";
                PrepareLookOnly(cocoon);
                cocoon.transform.SetParent(null, worldPositionStays: false);
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }

            var marker = cocoon.AddComponent<WalletCocoonVisual>();
            marker.CocoonId = entry.CocoonId;
            cocoon.SetActive(true);
            PlaceAt(cocoon, entry);
            ApplyCocoonTint(cocoon, entry.Owner == localOwner ? OwnCocoonColor : FriendCocoonColor);
            Visuals[entry.CocoonId] = cocoon;
            return true;
        }

        /// <summary>
        /// Tints the cocoon's sprites so the own cocoon and a partner's cocoon always differ
        /// in colour (gold vs blue-violet). Works for the look-only replica and for the
        /// game's vanilla cocoon prefab alike (tk2d sprites and SpriteRenderers).
        /// </summary>
        internal static void ApplyCocoonTint(GameObject go, Color tint)
        {
            if (go == null) return;
            try
            {
                var sprites = go.GetComponentsInChildren<tk2dBaseSprite>(true);
                for (int i = 0; i < sprites.Length; i++)
                {
                    var sp = sprites[i];
                    if (sp == null) continue;
                    try
                    {
                        Color c = sp.color;
                        sp.color = new Color(tint.r, tint.g, tint.b, c.a);
                    }
                    catch { }
                }
                var srs = go.GetComponentsInChildren<SpriteRenderer>(true);
                for (int i = 0; i < srs.Length; i++)
                {
                    var sr = srs[i];
                    if (sr == null) continue;
                    Color c = sr.color;
                    sr.color = new Color(tint.r, tint.g, tint.b, c.a);
                }
            }
            catch { }
        }

        /// <summary>Applies the own-cocoon tint to the game's vanilla cocoon prefab in the active scene.</summary>
        private static void TintVanillaOwnCocoonInScene()
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return;
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                {
                    var root = roots[i];
                    if (root == null || string.IsNullOrEmpty(root.name)) continue;
                    if (root.name.StartsWith("Hornet Cocoon Corpse", StringComparison.Ordinal) &&
                        root.GetComponent<WalletCocoonVisual>() == null)
                        ApplyCocoonTint(root, OwnCocoonColor);
                }
            }
            catch { }
        }

        private static GameObject? ResolvePrefab()
        {
            try
            {
                var sm = GameManager.SilentInstance?.GetSceneManagerComponent();
                if (sm != null && sm.heroCorpsePrefab != null) return sm.heroCorpsePrefab;
                var scenes = UnityEngine.Object.FindObjectsByType<CustomSceneManager>(FindObjectsSortMode.None);
                for (int i = 0; i < scenes.Length; i++)
                    if (scenes[i] != null && scenes[i].heroCorpsePrefab != null) return scenes[i].heroCorpsePrefab;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] ResolvePrefab error: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Turns the game's hero-corpse prefab clone into a look-only copy (same recipe as
        /// RebindLook.CopyCocoon): gameplay behaviours (FSMs, hit responders, audio), colliders,
        /// rigidbodies and particle systems are removed while the clone is still inactive,
        /// only transforms, renderers, tk2d sprites/animators and Animator stay, and the plain
        /// "Normal" look is shown.
        /// </summary>
        private static void PrepareLookOnly(GameObject root)
        {
            try
            {
                var appearances = root.transform.Find("Appearances");
                if (appearances != null)
                {
                    appearances.gameObject.SetActive(true);
                    for (int i = 0; i < appearances.childCount; i++)
                    {
                        var child = appearances.GetChild(i);
                        if (child != null) child.gameObject.SetActive(child.name == "Normal");
                    }
                }
            }
            catch { /* appearance layout may differ; the default look stays */ }

            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (component == null || IsKeptVisualComponent(component)) continue;
                UnityEngine.Object.DestroyImmediate(component);
            }
        }

        private static bool IsKeptVisualComponent(Component c) =>
            c is Transform or MeshFilter or tk2dBaseSprite or tk2dSpriteAnimator or Animator ||
            (c is Renderer && c.GetType().Name != "ParticleSystemRenderer");

        private static HeroCorpseMarker? ResolveMarker(WalletCocoonEntry entry)
        {
            if (string.IsNullOrEmpty(entry.MarkerGuid)) return null;
            try
            {
                var bytes = Convert.FromBase64String(entry.MarkerGuid);
                return HeroCorpseMarker.GetByGuid(bytes);
            }
            catch
            {
                return null;
            }
        }

        private static void PlaceAt(GameObject cocoon, WalletCocoonEntry entry)
        {
            if (cocoon == null) return;
            var marker = ResolveMarker(entry);
            Vector2 pos = marker != null ? (Vector2)marker.transform.position : new Vector2(entry.X, entry.Y);
            var t = cocoon.transform;
            t.position = new Vector3(pos.x, pos.y, t.position.z);
            // The game's own cocoon follows the marker (HeroCorpseMarkerFollow copies the
            // marker's transform position and rotation — not marker.Position, which adds
            // cocoonOffset), so the replica mirrors that to sit exactly where the vanilla
            // cocoon sits in the owner's game.
            if (marker != null) t.rotation = marker.transform.rotation;
        }

        private static void RemoveVisual(Guid cocoonId)
        {
            if (!Visuals.TryGetValue(cocoonId, out var go)) return;
            Visuals.Remove(cocoonId);
            if (go != null) UnityEngine.Object.Destroy(go);
        }

        private static void RemoveAllVisuals()
        {
            if (Visuals.Count == 0) return;
            foreach (var pair in Visuals)
                if (pair.Value != null) UnityEngine.Object.Destroy(pair.Value);
            Visuals.Clear();
        }

        private static bool HasVanillaCocoonInScene()
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return false;
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                {
                    var root = roots[i];
                    if (root == null || string.IsNullOrEmpty(root.name)) continue;
                    if (root.name.StartsWith("Hornet Cocoon Corpse", StringComparison.Ordinal) &&
                        root.GetComponent<WalletCocoonVisual>() == null)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void DestroyVanillaCocoonInScene()
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return;
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                {
                    var root = roots[i];
                    if (root == null || string.IsNullOrEmpty(root.name)) continue;
                    if (root.name.StartsWith("Hornet Cocoon Corpse", StringComparison.Ordinal) &&
                        root.GetComponent<WalletCocoonVisual>() == null)
                        UnityEngine.Object.Destroy(root);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] DestroyVanillaCocoonInScene error: {ex.Message}");
            }
        }

        private static string CurrentSceneName()
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                if (scene.IsValid()) return scene.name ?? string.Empty;
            }
            catch { }
            return string.Empty;
        }

        private static void ResetAll()
        {
            RemoveAllVisuals();
            State.Clear();
            KnownPeers.Clear();
            _wasConnected = false;
            _localCocoonChecked = false;
            _lastScene = string.Empty;
            _nextVisualRefreshAt = 0f;
        }
    }
}
