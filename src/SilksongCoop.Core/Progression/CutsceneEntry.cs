using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// One Act 1 cutscene entry (cutscenes.json of the Silkbound reference, carried over to
    /// this mod's architecture). <see cref="Object"/> is the owner object's path in the room
    /// that carries the cutscene FSM; <see cref="Fsm"/> is that FSM's name; <see cref="Start"/>
    /// are the states the cutscene starts from; <see cref="Release"/> is the state that gives
    /// the hero input back (a following game never needs it, its own FSM does); <see cref="Skip"/>
    /// are states never followed (a crest's To Memory branches away only in its own update);
    /// <see cref="KeepsHero"/> marks a personal ride (its follower keeps its own hero).
    /// </summary>
    public sealed class CutsceneEntry
    {
        public CutsceneEntry(
            string name,
            IReadOnlyList<string> scenes,
            string obj,
            string fsm,
            IReadOnlyList<string> start,
            bool follow = true,
            string? release = null,
            IReadOnlyList<string>? skip = null,
            string? cancel = null,
            bool keepsHero = false,
            IReadOnlyList<string>? leaveAt = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Scenes = scenes ?? Array.Empty<string>();
            Object = obj ?? throw new ArgumentNullException(nameof(obj));
            Fsm = fsm ?? throw new ArgumentNullException(nameof(fsm));
            Start = start ?? Array.Empty<string>();
            Follow = follow;
            Release = release;
            Skip = skip ?? Array.Empty<string>();
            Cancel = cancel;
            KeepsHero = keepsHero;
            LeaveAt = leaveAt ?? Array.Empty<string>();
        }

        /// <summary>Catalog key carried by the network packet.</summary>
        public string Name { get; }

        /// <summary>Scene names where this cutscene plays.</summary>
        public IReadOnlyList<string> Scenes { get; }

        /// <summary>Path of the owner object in the room ("Group (1)/Crest Get Shrine").</summary>
        public string Object { get; }

        /// <summary>PlayMaker FSM name on the owner object.</summary>
        public string Fsm { get; }

        /// <summary>States that start the cutscene.</summary>
        public IReadOnlyList<string> Start { get; }

        /// <summary>Whether the players in the room follow this cutscene.</summary>
        public bool Follow { get; }

        /// <summary>State after which the hero gets input back (leader's release check).</summary>
        public string? Release { get; }

        /// <summary>States never followed.</summary>
        public IReadOnlyList<string> Skip { get; }

        /// <summary>State that cancels the cutscene (a crest hit at the stab).</summary>
        public string? Cancel { get; }

        /// <summary>A ride is its rider's: a follower keeps its own hero.</summary>
        public bool KeepsHero { get; }

        /// <summary>
        /// States of a ride that a following game does not enter at all: the room only plays
        /// their register events and sounds, and the ride's object leaves at them.
        /// </summary>
        public IReadOnlyList<string> LeaveAt { get; }

        /// <summary>The leaf object name the FSM lives on.</summary>
        public string ObjectName => Object.Length == 0
            ? string.Empty
            : Object.Substring(Object.LastIndexOf('/') + 1);

        /// <summary>Whether this entry names the given scene (ordinal match).</summary>
        public bool PlaysIn(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            for (int i = 0; i < Scenes.Count; i++)
                if (string.Equals(Scenes[i], scene, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
