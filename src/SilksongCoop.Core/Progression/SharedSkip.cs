using System;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// A cutscene skip shared by the players in it (Unity-free, ported from the Silkbound
    /// reference's SharedSkip). Skips are counted per room's cutscene: a skip message carries
    /// how many skips its sender has made there (a cutscene of several parts, as the opening,
    /// skips one part per skip), and a game applies another's skip only while it has made
    /// fewer, so both pressing for the same part skip it once, and a game behind catches up
    /// one part at a time. A skip applies here when this game is in the same room and in its
    /// cutscene, as soon as its cutscene is skippable, within <see cref="HoldSeconds"/> of
    /// the last skip's arrival.
    /// </summary>
    public sealed class SharedSkip
    {
        /// <summary>How long a received skip waits for this game's cutscene to become skippable.</summary>
        public const double HoldSeconds = 10;

        private string? _room;
        private int _made;
        private int _wanted;
        private double _at;

        /// <summary>Whether another game's skip from that room is this game's to apply.</summary>
        public static bool Applies(string? myScene, string? sentScene, bool inCutscene) =>
            inCutscene && !string.IsNullOrEmpty(myScene) && string.Equals(myScene, sentScene, StringComparison.Ordinal);

        /// <summary>This player skipped in that room: the count to send with it.</summary>
        public int OwnSkip(string? scene)
        {
            Track(scene ?? string.Empty);
            return ++_made;
        }

        /// <summary>Another game made its count-th skip in that room, arriving now.</summary>
        public void Received(string? scene, int count, double now)
        {
            if (string.IsNullOrEmpty(scene)) return;
            // another room's cutscene is not this game's (TakeDue follows this game's room each frame)
            if (_room != null && !string.Equals(scene, _room, StringComparison.Ordinal)) return;
            Track(scene!);
            // Only a new, higher count restarts the hold window: a duplicate/lower skip packet
            // used to extend it and let a stale skip apply much later than HoldSeconds.
            if (count > _wanted)
            {
                _wanted = count;
                _at = now;
            }
        }

        /// <summary>
        /// Whether this game skips now: another game made more skips in this room than this
        /// game, this game is there and in its cutscene, the cutscene is skippable, and the
        /// last skip came within <see cref="HoldSeconds"/>. Each true counts as one skip made;
        /// past the hold the rest is dropped.
        /// </summary>
        public bool TakeDue(string? myScene, bool inCutscene, bool skippable, double now)
        {
            Track(myScene ?? string.Empty);
            if (_made >= _wanted) return false;
            if (now - _at > HoldSeconds)
            {
                _wanted = _made;
                return false;
            }

            if (!skippable || !inCutscene) return false;
            _made++;
            // the next skip waits from here: the next part's skip charge comes after this one's fade
            _at = now;
            return true;
        }

        /// <summary>Drops the room's counters (a new room or a reset session).</summary>
        public void Reset()
        {
            _room = null;
            _made = 0;
            _wanted = 0;
            _at = 0;
        }

        private void Track(string scene)
        {
            if (string.Equals(scene, _room, StringComparison.Ordinal)) return;
            _room = scene;
            _made = 0;
            _wanted = 0;
        }
    }
}
