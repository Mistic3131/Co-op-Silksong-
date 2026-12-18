using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Which player's network id leads the current cutscene run, as the Silkbound reference
    /// drives its leader by the authority of the room; in this mod every peer may lead a
    /// cutscene it started. Unity-free: the state machine that decides who follows whom and
    /// whether a state arriving from a peer applies here.
    /// </summary>
    public sealed class CutsceneSyncState
    {
        private readonly Dictionary<string, CutsceneRun> _runs = new Dictionary<string, CutsceneRun>(StringComparer.Ordinal);
        private string? _scene;

        /// <summary>The current scene the tracked cutscenes belong to.</summary>
        public string? Scene => _scene;

        /// <summary>Starts tracking a new room: drops every run of the old one.</summary>
        public void EnterScene(string? scene)
        {
            if (string.Equals(scene, _scene, StringComparison.Ordinal)) return;
            _scene = scene;
            _runs.Clear();
        }

        /// <summary>The run for a cutscene entry of the current room, created on first use.</summary>
        public CutsceneRun RunFor(CutsceneEntry entry)
        {
            if (!_runs.TryGetValue(entry.Name, out var run))
                _runs[entry.Name] = run = new CutsceneRun(entry);
            return run;
        }

        /// <summary>Whether any tracked cutscene in this room is running (led or followed).</summary>
        public bool AnyStarted
        {
            get
            {
                foreach (var run in _runs.Values)
                    if (run.Started) return true;
                return false;
            }
        }

        /// <summary>
        /// Whether a state packet (scene, cutscene name, state, sequence) from the room applies
        /// to this game: same room, catalogued cutscene of that room, and the follow rule of
        /// its run. A skip packet is handled by the shared-skip state instead.
        /// </summary>
        public bool Applies(byte kind, string? scene, string? name, string? state, ushort seq,
            bool inCutsceneHere, out CutsceneEntry? entry)
        {
            entry = null;
            if (kind != (byte)Protocol.Packets.CutsceneRideKind.State) return false;
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(state)) return false;
            if (!string.Equals(scene, _scene, StringComparison.Ordinal)) return false;
            if (!inCutsceneHere) return false;
            if (RideRule.IsTravelScene(_scene)) return false;

            var found = CutsceneCatalog.Find(name);
            if (found == null || !found.PlaysIn(_scene) || !found.Follow) return false;
            entry = found;

            _ = seq; // 0 is a press (CutscenePress) handled by ShouldPress, not a run's state
            return true;
        }

        /// <summary>
        /// Whether this game's FSM, now in <paramref name="current"/>, should go to a state
        /// another game's cutscene told (kind State, non-zero sequence).
        /// </summary>
        public bool ShouldFollow(CutsceneEntry entry, ushort seq, string state, string? current)
        {
            var run = RunFor(entry);
            return run.Follows(seq, state, current);
        }

        /// <summary>
        /// Whether a press packet (sequence 0, "from\nto") moves this game's FSM, now in
        /// <paramref name="current"/>.
        /// </summary>
        public static bool ShouldPress(string? encoded, string? current)
        {
            var step = CutscenePress.Decode(encoded);
            return step.HasValue && CutscenePress.Moves(step.Value, current);
        }
    }
}
