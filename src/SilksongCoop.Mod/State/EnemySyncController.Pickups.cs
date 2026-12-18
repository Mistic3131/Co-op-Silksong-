using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using CoopCurrencyType = SilksongCoop.Core.Protocol.Packets.CurrencyType;
using SilksongCoop.Core.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        #region Pickups

        private const int MaxDynamicPickupBindings = 1024;
        private readonly Dictionary<(CoopCurrencyType Currency, ulong Key), WeakReference<CurrencyObjectBase>>
            _dynamicPickupBindings = new();
        private readonly Queue<(CoopCurrencyType Currency, ulong Key)> _dynamicPickupBindingOrder = new();
        private int _dynamicPickupSceneHandle = -1;

        /// <summary>
        /// Returns the active-scene currency drops, reusing a recent enumeration so a burst
        /// of remote claims does not scan every CurrencyObjectBase each time. The cached
        /// array is refreshed after <see cref="PickupCacheTtl"/> or when the scene changed.
        /// </summary>
        private CurrencyObjectBase[] GetCachedPickups(out bool scannedNow)
        {
            var activeScene = SceneManager.GetActiveScene();
            float now = Time.unscaledTime;
            if (!_pickupCacheDirty &&
                _pickupCache != null &&
                now < _pickupCacheExpiresAt &&
                _pickupCacheSceneHandle == activeScene.handle &&
                string.Equals(_pickupCacheScene, activeScene.name, StringComparison.Ordinal))
            {
                scannedNow = false;
                return _pickupCache;
            }

            scannedNow = true;
            return ScanPickups();
        }

        private CurrencyObjectBase[] ScanPickups()
        {
            var activeScene = SceneManager.GetActiveScene();
            _pickupCache = UnityEngine.Object.FindObjectsByType<CurrencyObjectBase>(FindObjectsSortMode.None);
            _pickupCacheScene = activeScene.name;
            _pickupCacheSceneHandle = activeScene.handle;
            _pickupCacheExpiresAt = Time.unscaledTime + PickupCacheTtl;
            _pickupCacheDirty = false;
            return _pickupCache;
        }

        internal ulong GetLocalPickupClaimKey(CurrencyObjectBase pickup)
        {
            if (pickup == null) return 0;
            var currency = pickup is ShellShard
                ? Core.Protocol.Packets.CurrencyType.ShellShards
                : Core.Protocol.Packets.CurrencyType.Rosaries;

            // Enemy drops carry the deterministic key computed from their death entry. Both
            // peers use the same key, so the peer's claim matches this exact pickup even
            // though the two local physics copies sit at different positions.
            if (DropKeyMarker.TryGetKey(pickup.gameObject, out ulong boundKey) && boundKey != 0)
            {
                BindDynamicPickup(currency, boundKey, pickup);
                return boundKey;
            }

            ulong key = WorldObjectKey.ComputePickup(pickup);
            if (key == 0 || (key & VitalsSyncService.PersistentPickupBit) != 0) return key;

            // Two simultaneous drops sharing a position key are independent wallet
            // operations. A key of zero uses the existing transaction id instead.
            if (FindPickup(ScanPickups(), currency, key) != pickup) return 0;
            return BindDynamicPickup(currency, key, pickup) ? key : 0;
        }

        private static ulong GetPickupMatchKey(CurrencyObjectBase pickup)
        {
            if (DropKeyMarker.TryGetKey(pickup.gameObject, out ulong boundKey)) return boundKey;
            return WorldObjectKey.ComputePickup(pickup);
        }

        private const float PickupClaimProximityRadius = 5f;

        /// <summary>Disables a local copy only when the claim resolves unambiguously.</summary>
        public void OnRemotePickupClaimed(Core.Protocol.Packets.CurrencyType currency, ulong key, float x = float.NaN, float y = float.NaN)
        {
            if (key == 0) return;

            // The cached set can miss a newly spawned dynamic drop with the same key.
            // Refresh even on a cache hit for a position-derived claim.
            CurrencyObjectBase[] pickups;
            bool scannedNow;
            bool persistent = (key & VitalsSyncService.PersistentPickupBit) != 0;
            bool stableDrop = !persistent && (key & DropKeyMarker.DropPickupBit) != 0;
            if (persistent)
                pickups = GetCachedPickups(out scannedNow);
            else
            {
                pickups = ScanPickups();
                scannedNow = true;
            }

            var target = FindPickup(pickups, currency, key);
            if (target == null && !scannedNow)
                target = FindPickup(ScanPickups(), currency, key);

            if (target != null)
            {
                if (stableDrop)
                {
                    // Exact match through the deterministic enemy-drop key; the local
                    // physics copy may have drifted anywhere since the death.
                    BindDynamicPickup(currency, key, target);
                    target.Disable(0f);
                    ClearPendingDropClaim(key);
                    _plugin?.VitalsSync?.MarkPickupObserved(currency, key);
                    SyncDiagnostics.PickupClaimsExact++;
                    SyncDiagnostics.Note("[DropSync] exact drop claim removed " +
                        (currency == Core.Protocol.Packets.CurrencyType.ShellShards ? "ShellShard" : "GeoControl") +
                        " (exact=" + SyncDiagnostics.PickupClaimsExact + ")");
                }
                else if (persistent || BindDynamicPickup(currency, key, target))
                {
                    target.Disable(0f);
                    _plugin?.VitalsSync?.MarkPickupObserved(currency, key);
                    SyncDiagnostics.PickupClaimsExact++;
                }
                return;
            }

            if (stableDrop)
            {
                // The partner collected an enemy drop before its replica exists here
                // (EnemyDropSync and CurrencySync travel on different channels). Remember
                // the claim so the incoming drop packet skips spawning that replica. This is
                // a deferred claim, not a miss: do not bump PickupClaimsMissed, and log only
                // the first time a key becomes pending (repeats just refresh its TTL).
                if (RememberPendingDropClaim(key))
                {
                    SyncDiagnostics.Note("[DropSync] pending drop claim; replica not spawned yet");
                    SilksongCoopPlugin.LogInfo($"[DropSync] Pending claim {key:X16}: replica not spawned yet, will skip it");
                }
                return;
            }
            if (persistent)
            {
                SyncDiagnostics.PickupClaimsMissed++;
                return;
            }

            // Legacy position-derived dynamic drops (not bound to an enemy death entry):
            // the two local copies sit at different positions so their position keys never
            // match. Remove the nearest active dynamic drop of the same currency around the
            // reported pickup position instead. Placed/persistent pickups have a stable id
            // key: when that exact key did not match there is nothing to fall back to.
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y))
            {
                SyncDiagnostics.PickupClaimsMissed++;
                return;
            }
            var nearby = FindNearestDynamicPickup(ScanPickups(), currency, x, y, PickupClaimProximityRadius);
            if (nearby != null && BindDynamicPickup(currency, key, nearby))
            {
                nearby.Disable(0f);
                _plugin?.VitalsSync?.MarkPickupObserved(currency, key);
                SyncDiagnostics.PickupClaimsProximity++;
                SyncDiagnostics.Note("[PickupSync] proximity claim removed nearest " +
                    (currency == Core.Protocol.Packets.CurrencyType.ShellShards ? "ShellShard" : "GeoControl") +
                    " (near=" + SyncDiagnostics.PickupClaimsProximity + ")");
                return;
            }
            SyncDiagnostics.PickupClaimsMissed++;
        }

        private bool BindDynamicPickup(CoopCurrencyType currency, ulong key, CurrencyObjectBase pickup)
        {
            int sceneHandle = pickup.gameObject.scene.handle;
            if (_dynamicPickupSceneHandle != sceneHandle)
            {
                _dynamicPickupBindings.Clear();
                _dynamicPickupBindingOrder.Clear();
                _dynamicPickupSceneHandle = sceneHandle;
            }

            var claim = (currency, key);
            // Within one loaded scene a reused position must not bind a recorded
            // claim to a replacement instance or merge two wallet operations.
            if (_dynamicPickupBindings.TryGetValue(claim, out var observed))
                return observed.TryGetTarget(out var current) && ReferenceEquals(current, pickup);

            if (_dynamicPickupBindings.Count >= MaxDynamicPickupBindings)
                _dynamicPickupBindings.Remove(_dynamicPickupBindingOrder.Dequeue());

            _dynamicPickupBindings.Add(claim, new WeakReference<CurrencyObjectBase>(pickup));
            _dynamicPickupBindingOrder.Enqueue(claim);
            return true;
        }

        private static CurrencyObjectBase? FindPickup(
            CurrencyObjectBase[] pickups, Core.Protocol.Packets.CurrencyType currency, ulong key)
        {
            bool wantShards = currency == Core.Protocol.Packets.CurrencyType.ShellShards;
            var sceneHandle = SceneManager.GetActiveScene().handle;
            return WorldObjectMatch.FindUnique(pickups, pickup =>
                pickup != null && pickup.gameObject.activeInHierarchy &&
                pickup.gameObject.scene.handle == sceneHandle &&
                (pickup is ShellShard) == wantShards && GetPickupMatchKey(pickup) == key);
        }

        /// <summary>
        /// Nearest still-collectable dynamic drop of the claimed currency around the peer's
        /// reported pickup position. Only enemy-style drops are considered: rosaries are
        /// <see cref="GeoControl"/>, shell shards are <see cref="ShellShard"/>. Drops with a
        /// persistent id (stable key) are skipped, so placed collectibles are never disabled
        /// by proximity. Disabled copies are skipped as well (their collider is off).
        /// </summary>
        private static CurrencyObjectBase? FindNearestDynamicPickup(
            CurrencyObjectBase[] pickups, Core.Protocol.Packets.CurrencyType currency, float x, float y, float radius)
        {
            bool wantShards = currency == Core.Protocol.Packets.CurrencyType.ShellShards;
            var sceneHandle = SceneManager.GetActiveScene().handle;
            float bestSqr = radius * radius;
            CurrencyObjectBase? best = null;
            for (int i = 0; i < pickups.Length; i++)
            {
                var pickup = pickups[i];
                if (pickup == null || !pickup.gameObject.activeInHierarchy) continue;
                if (pickup.gameObject.scene.handle != sceneHandle) continue;
                if (wantShards ? pickup is not ShellShard : pickup is not GeoControl) continue;
                if ((GetPickupMatchKey(pickup) & VitalsSyncService.PersistentPickupBit) != 0) continue;
                Vector3 pos = pickup.transform.position;
                float dx = pos.x - x;
                float dy = pos.y - y;
                float sqr = dx * dx + dy * dy;
                if (sqr <= bestSqr)
                {
                    bestSqr = sqr;
                    best = pickup;
                }
            }
            return best;
        }

        #endregion
    }
}
