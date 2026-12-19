using System;
using System.Collections.Generic;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    /// <summary>One active shared wallet cocoon (owner, room and money).</summary>
    public sealed class WalletCocoonEntry
    {
        public ulong Owner;
        public Guid CocoonId;
        public string Scene = string.Empty;
        public string MarkerGuid = string.Empty;
        public float X;
        public float Y;
        public int Amount;
        public byte Currency;
        /// <summary>The death room tilemap size (HeroDeathSceneSize) for exact map markers; 0 when unknown.</summary>
        public float SceneWidth;
        public float SceneHeight;
    }

    /// <summary>
    /// Pure tracker of the shared death-wallet cocoons: one active cocoon per player (a new
    /// death replaces that player's previous cocoon, keeping its money) and the set of
    /// already-broken cocoon ids so a late or duplicated Spawn cannot revive a broken
    /// cocoon and a break is credited at most once. Unity-free and tested.
    /// </summary>
    public sealed class WalletCocoonState
    {
        private const int MaxRememberedBroken = 512;

        private readonly object _gate = new object();
        private readonly Dictionary<ulong, WalletCocoonEntry> _byOwner = new Dictionary<ulong, WalletCocoonEntry>();
        private readonly HashSet<Guid> _broken = new HashSet<Guid>();
        private readonly Queue<Guid> _brokenOrder = new Queue<Guid>();

        /// <summary>Number of active cocoons.</summary>
        public int Count
        {
            get { lock (_gate) { return _byOwner.Count; } }
        }

        /// <summary>Snapshot of every active cocoon.</summary>
        public WalletCocoonEntry[] Snapshot()
        {
            lock (_gate)
            {
                var result = new WalletCocoonEntry[_byOwner.Count];
                _byOwner.Values.CopyTo(result, 0);
                return result;
            }
        }

        /// <summary>
        /// Registers a cocoon announced by a player's death. A new death for the same owner
        /// replaces that owner's previous cocoon. Returns false when the spawn is stale
        /// (the cocoon id is already broken) or a duplicate of the active cocoon.
        /// </summary>
        public bool ApplySpawn(WalletCocoonPacket packet) =>
            ApplySpawn(packet.Owner, packet.CocoonId, packet.Scene ?? string.Empty, packet.MarkerGuid ?? string.Empty,
                packet.X, packet.Y, packet.Amount, packet.Currency, out _);

        /// <summary>Registers a cocoon; <paramref name="replaced"/> receives the owner's previous active cocoon.</summary>
        public bool ApplySpawn(ulong owner, Guid cocoonId, string scene, string markerGuid, float x, float y,
            int amount, byte currency, out WalletCocoonEntry? replaced, float sceneWidth = 0f, float sceneHeight = 0f)
        {
            replaced = null;
            if (owner == 0 || cocoonId == Guid.Empty) return false;

            lock (_gate)
            {
                if (_broken.Contains(cocoonId)) return false;

                if (_byOwner.TryGetValue(owner, out var existing))
                {
                    if (existing.CocoonId == cocoonId) return false;
                    replaced = existing;
                    RememberBroken(existing.CocoonId);
                    _byOwner.Remove(owner);
                }

                _byOwner[owner] = new WalletCocoonEntry
                {
                    Owner = owner,
                    CocoonId = cocoonId,
                    Scene = scene ?? string.Empty,
                    MarkerGuid = markerGuid ?? string.Empty,
                    X = x,
                    Y = y,
                    Amount = amount < 0 ? 0 : amount,
                    Currency = currency,
                    SceneWidth = IsValidSceneSize(sceneWidth) ? sceneWidth : 0f,
                    SceneHeight = IsValidSceneSize(sceneHeight) ? sceneHeight : 0f
                };
                return true;
            }
        }

        /// <summary>
        /// Stores the death room's scene size for an active cocoon (from the additive
        /// WalletCocoonExtra packet). Used by the map marker to scale the world position
        /// within the room exactly like the game does for its own corpse marker.
        /// </summary>
        public bool ApplySceneSize(Guid cocoonId, float sceneWidth, float sceneHeight)
        {
            if (cocoonId == Guid.Empty) return false;
            if (!IsValidSceneSize(sceneWidth) || !IsValidSceneSize(sceneHeight)) return false;
            lock (_gate)
            {
                foreach (var entry in _byOwner.Values)
                {
                    if (entry.CocoonId != cocoonId) continue;
                    entry.SceneWidth = sceneWidth;
                    entry.SceneHeight = sceneHeight;
                    return true;
                }
                return false;
            }
        }

        private static bool IsValidSceneSize(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value > 0f && value <= 100000f;

        /// <summary>
        /// Applies a break. Returns true only for the first break of a known active cocoon
        /// and outputs it; a repeated break or a break of an unknown cocoon returns false
        /// (the id is still remembered so a late Spawn is ignored).
        /// </summary>
        public bool ApplyBreak(Guid cocoonId, out WalletCocoonEntry? broken)
        {
            broken = null;
            if (cocoonId == Guid.Empty) return false;

            lock (_gate)
            {
                ulong? matchOwner = null;
                foreach (var pair in _byOwner)
                {
                    if (pair.Value.CocoonId == cocoonId)
                    {
                        matchOwner = pair.Key;
                        break;
                    }
                }

                if (matchOwner.HasValue)
                {
                    broken = _byOwner[matchOwner.Value];
                    _byOwner.Remove(matchOwner.Value);
                    RememberBroken(cocoonId);
                    return true;
                }

                RememberBroken(cocoonId);
                return false;
            }
        }

        /// <summary>The active cocoon of one player, or null.</summary>
        public WalletCocoonEntry? FindByOwner(ulong owner)
        {
            lock (_gate)
            {
                return _byOwner.TryGetValue(owner, out var entry) ? entry : null;
            }
        }

        /// <summary>The active cocoon with the given id, or null.</summary>
        public WalletCocoonEntry? FindById(Guid cocoonId)
        {
            if (cocoonId == Guid.Empty) return null;
            lock (_gate)
            {
                foreach (var entry in _byOwner.Values)
                    if (entry.CocoonId == cocoonId) return entry;
                return null;
            }
        }

        /// <summary>Whether the cocoon id was already broken (or superseded by a later death).</summary>
        public bool IsBroken(Guid cocoonId)
        {
            lock (_gate) { return _broken.Contains(cocoonId); }
        }

        /// <summary>Forgets every cocoon (session end).</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _byOwner.Clear();
                _broken.Clear();
                _brokenOrder.Clear();
            }
        }

        private void RememberBroken(Guid cocoonId)
        {
            if (cocoonId == Guid.Empty) return;
            if (!_broken.Add(cocoonId)) return;
            _brokenOrder.Enqueue(cocoonId);
            while (_brokenOrder.Count > MaxRememberedBroken)
                _broken.Remove(_brokenOrder.Dequeue());
        }
    }

    /// <summary>
    /// Pure rules of the shared death-wallet cocoon (adapted from Silkbound's CocoonRule):
    /// how a death moves the wallet into the cocoon, what the shared-wallet delta is, and
    /// whether the local hero's attack reaches a cocoon. Unity-free and tested.
    /// </summary>
    public static class WalletCocoonRule
    {
        /// <summary>Horizontal attack reach around the hero for breaking a cocoon replica.</summary>
        public const float HitReachX = 2.4f;

        /// <summary>Vertical attack reach around the hero for breaking a cocoon replica.</summary>
        public const float HitReachY = 2.0f;

        /// <summary>Horizontal distance within which facing direction is ignored.</summary>
        public const float BehindReachX = 0.6f;

        /// <summary>
        /// The cocoon's money after a death: the fresh amount the game moved out of the wallet
        /// plus the money of the same player's still unbroken cocoon (as the group's cocoon
        /// keeps its money on a second death). Clamped to the wire limit.
        /// </summary>
        public static int PoolAfterDeath(int oldPool, int poolFromWallet, int maxAmount)
        {
            long sum = (long)Math.Max(0, oldPool) + Math.Max(0, poolFromWallet);
            int max = Math.Max(0, maxAmount);
            return sum > max ? max : (int)sum;
        }

        /// <summary>The shared-wallet delta for the money a death moved into the cocoon.</summary>
        public static int WalletDeltaOnDeath(int poolFromWallet) => -Math.Max(0, poolFromWallet);

        /// <summary>
        /// Whether the local hero's attack at (heroX, heroY) reaches a cocoon at
        /// (cocoonX, cocoonY). The attack is a short arc in the facing direction with a
        /// generous vertical reach, matching how the game's nail slash breaks a cocoon.
        /// </summary>
        public static bool IsInHitReach(float heroX, float heroY, bool facingRight, float cocoonX, float cocoonY)
        {
            float dx = cocoonX - heroX;
            float dy = cocoonY - heroY;
            if (Math.Abs(dy) > HitReachY) return false;
            if (Math.Abs(dx) > HitReachX) return false;
            if (Math.Abs(dx) < BehindReachX) return true;
            return facingRight ? dx > 0f : dx < 0f;
        }
    }
}
