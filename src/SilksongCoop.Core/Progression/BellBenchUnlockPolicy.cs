using System;
using System.Collections.Generic;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Pure rules for replicating paid Bell Bench unlocks (<c>BellBench</c> + its
    /// <c>Bellway Toll Machine</c> FSM). A bought bench is persisted by the game as a
    /// <c>PersistentBoolItem</c> record (<c>SceneData.PersistentBools</c>) that the mod
    /// already replicates through the existing <c>PersistentState</c> packet: no new
    /// packet type and no protocol change are needed. These helpers only decide when a
    /// packet is an unlock, when a stale lock packet must be ignored (unlocking a bench
    /// is monotonic) and when a local bench must be opened from known state.
    /// </summary>
    public static class BellBenchUnlockPolicy
    {
        /// <summary>
        /// Maximum number of persistent-item keys remembered for the current save. All
        /// replicated bool unlocks share the existing PersistentState channel, so the set
        /// is sized to also hold unrelated levers/doors/pickups without evicting benches.
        /// </summary>
        public const int DefaultCapacity = 4096;

        /// <summary>True for a <c>PersistentState</c> bool packet that unlocks a bench.</summary>
        public static bool IsUnlockPacket(PersistentValueType valueType, int value) =>
            valueType == PersistentValueType.Bool && value != 0;

        /// <summary>True for a <c>PersistentState</c> bool packet that would lock a bench.</summary>
        public static bool IsLockPacket(PersistentValueType valueType, int value) =>
            valueType == PersistentValueType.Bool && value == 0;

        /// <summary>
        /// A purchased Bell Bench never locks again. A stale "false" from a peer (or from
        /// a scene save recorded before the purchase) must be ignored when the bench is
        /// already known unlocked locally.
        /// </summary>
        public static bool ShouldIgnoreRemoteLock(PersistentValueType valueType, int value, ulong key, bool knownUnlocked) =>
            key != 0UL && knownUnlocked && IsLockPacket(valueType, value);

        /// <summary>
        /// True when a Bell Bench present in the loaded scene must be opened locally:
        /// it is not active yet and either the persistent scene record is already true
        /// or this peer learned the unlock key from a partner.
        /// </summary>
        public static bool ShouldOpenLocalBench(bool alreadyActivated, bool sceneRecordTrue, bool knownUnlocked) =>
            !alreadyActivated && (sceneRecordTrue || knownUnlocked);

        /// <summary>
        /// True when local persistence is needed before opening: the bench is activated
        /// in memory but the persistent scene record does not read true yet.
        /// </summary>
        public static bool NeedsPersistentRecord(bool alreadyActivated, bool sceneRecordTrue, bool knownUnlocked) =>
            (alreadyActivated || knownUnlocked) && !sceneRecordTrue;

        /// <summary>
        /// Stable persistent-item key for a Bell Bench record (scene + item id, bool type).
        /// Returns 0 when the item id is empty.
        /// </summary>
        public static ulong ComputeKey(string? sceneName, string? itemId) =>
            string.IsNullOrWhiteSpace(itemId)
                ? 0UL
                : StableObjectKey.Persistent(sceneName, itemId, (int)PersistentValueType.Bool);
    }

    /// <summary>
    /// Bounded in-memory set of Bell Bench persistent-item keys that are known to be
    /// unlocked in the current save (learned locally when a bench opens or from a remote
    /// <c>PersistentState</c> packet). Keys of rooms that are not loaded stay here so the
    /// bench opens as soon as the player enters the room (late join / repeated entry).
    /// Cleared when the save scope changes.
    /// </summary>
    public sealed class BellBenchUnlockRegistry
    {
        private readonly int _capacity;
        private readonly HashSet<ulong> _keys = new HashSet<ulong>();
        private readonly Queue<ulong> _order = new Queue<ulong>();

        public BellBenchUnlockRegistry(int capacity = BellBenchUnlockPolicy.DefaultCapacity)
        {
            _capacity = capacity < 1 ? 1 : capacity;
        }

        public int Count => _keys.Count;

        /// <summary>
        /// Records that the bench with <paramref name="key"/> is unlocked.
        /// Returns true only when the key was not known before (zero keys are ignored).
        /// When capacity is exceeded the oldest key is evicted.
        /// </summary>
        public bool LearnUnlocked(ulong key)
        {
            if (key == 0UL) return false;
            if (_keys.Contains(key)) return false;

            while (_keys.Count >= _capacity && _order.Count > 0)
            {
                ulong oldest = _order.Dequeue();
                if (_keys.Remove(oldest)) break;
            }

            _keys.Add(key);
            _order.Enqueue(key);
            return true;
        }

        public bool IsUnlocked(ulong key) => key != 0UL && _keys.Contains(key);

        public void Clear()
        {
            _keys.Clear();
            _order.Clear();
        }
    }
}
