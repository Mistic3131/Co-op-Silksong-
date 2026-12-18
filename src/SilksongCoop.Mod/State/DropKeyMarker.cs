using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Marks a replicated enemy drop (currency pickup or item pickup) with the stable key
    /// derived from the death entry that produced it. Both peers compute the same key from
    /// <c>EnemyDropSyncPacket</c> (enemy key + entry index + kind + captured spawn position),
    /// so a pickup claim resolves the matching copy exactly instead of hashing its locally
    /// drifted position or guessing the nearest drop. The marker clears itself when the
    /// pickup is disabled/recycled so pooled objects cannot keep a stale key.
    /// </summary>
    public sealed class DropKeyMarker : MonoBehaviour
    {
        /// <summary>Reserved key bit for enemy-death drop entries (bit 63 is the persistent pickup bit).</summary>
        public const ulong DropPickupBit = 1UL << 62;

        public ulong Key;
        public ulong EnemyKey;
        public int EntryIndex;
        public bool IsItem;

        private void OnEnable()
        {
            Clear();
        }

        private void OnDisable()
        {
            Clear();
        }

        private void Clear()
        {
            Key = 0;
            EnemyKey = 0;
            EntryIndex = 0;
            IsItem = false;
        }

        public static bool TryGet(GameObject? go, out DropKeyMarker marker)
        {
            if (go == null)
            {
                marker = null!;
                return false;
            }

            marker = go.GetComponent<DropKeyMarker>();
            return marker != null;
        }

        public static bool TryGetKey(GameObject? go, out ulong key)
        {
            key = 0;
            if (!TryGet(go, out var marker) || marker.Key == 0) return false;
            key = marker.Key;
            return true;
        }

        public static void Bind(GameObject? go, ulong key, ulong enemyKey, int entryIndex, bool isItem)
        {
            if (go == null || key == 0) return;
            var marker = go.GetComponent<DropKeyMarker>();
            if (marker == null) marker = go.AddComponent<DropKeyMarker>();
            marker.Key = key;
            marker.EnemyKey = enemyKey;
            marker.EntryIndex = entryIndex;
            marker.IsItem = isItem;
        }
    }
}
