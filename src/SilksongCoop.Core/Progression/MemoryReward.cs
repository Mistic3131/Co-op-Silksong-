using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// A memory scene's Silksong heart count (silkRegenMax) is shared progression, but the
    /// game grants its heart reward when a hero comes back from the memory scene. Each game
    /// that followed the Bell Beast's Silk Heart into its memory comes back through its own
    /// Silk Heart Memory Return, whose heart then adds one to the shared silkRegenMax on top
    /// of the leader's write that already arrived. Ported from the Silkbound reference's
    /// MemoryReward: a run this game followed of a Silk Heart entry holds its reward from the
    /// follow until the hero is in a room that is neither the entry's nor a memory.
    /// </summary>
    public sealed class MemoryReward
    {
        private const string MemoryPrefix = "Memory_";

        private string? _entry;
        private CutsceneEntry? _tracked;

        /// <summary>The entry whose followed run holds this game's reward, or null.</summary>
        public string? Held => _entry;

        /// <summary>This game's run of the entry started by a follow: its reward is the leader's.</summary>
        public void Followed(CutsceneEntry entry)
        {
            _tracked = entry;
            _entry = entry.Name;
        }

        /// <summary>This game's hero came into a room (null: between rooms, which keeps the hold).</summary>
        public void Moved(string? scene)
        {
            if (_entry == null || string.IsNullOrEmpty(scene)) return;
            if (_tracked != null && _tracked.PlaysIn(scene)) return;
            if (scene!.StartsWith(MemoryPrefix, System.StringComparison.Ordinal)) return;
            _entry = null;
            _tracked = null;
        }

        /// <summary>Whether the reward is held right now.</summary>
        public bool IsHeld => _entry != null;

        /// <summary>Drops the hold (session end).</summary>
        public void Reset()
        {
            _entry = null;
            _tracked = null;
        }

        /// <summary>
        /// Whether a reward packet from the leader may be refused while this game holds
        /// it: the held reward is the leader's, so the local write of this game is skipped.
        /// </summary>
        public static bool SkipsLocalReward(MemoryReward reward, CutsceneRidePacket packet) =>
            reward.IsHeld && packet.Kind == (byte)CutsceneRideKind.State;
    }
}
