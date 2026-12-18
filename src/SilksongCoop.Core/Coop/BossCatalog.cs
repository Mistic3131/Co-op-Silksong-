using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Coop
{
    /// <summary>How a catalogued boss fight starts: a PlayMaker FSM event or a BattleScene trigger.</summary>
    public enum BossFightKind
    {
        Fsm,
        BattleScene
    }

    /// <summary>Where players count as being inside a fight's arena.</summary>
    public enum BossAreaKind
    {
        /// <summary>Anywhere in the boss's room counts.</summary>
        Room,

        /// <summary>Inside one of the arena trigger colliders counts.</summary>
        Trigger,

        /// <summary>
        /// Near the boss body counts: the hero must be within <see cref="BossAreaInfo.Radius"/> of one of the
        /// entry's <see cref="BossEntry.BossObjects"/>; an unresolved/inactive boss object falls back to the
        /// whole room so a renamed or hidden object can never block a fight forever.
        /// </summary>
        NearBoss
    }

    /// <summary>
    /// Start condition of a boss fight. For <see cref="BossFightKind.Fsm"/> the object owns the PlayMaker FSM
    /// named <see cref="Fsm"/>; the fight starts when any of <see cref="States"/> is active and any of
    /// <see cref="Events"/> is delivered. For <see cref="BossFightKind.BattleScene"/> the fight starts when the
    /// BattleScene object named in <see cref="Objects"/> runs <c>StartBattle</c>.
    /// </summary>
    public sealed class BossStartInfo
    {
        public BossFightKind Kind { get; }
        public string[] Objects { get; }
        public string Fsm { get; }
        public string[] States { get; }
        public string[] Events { get; }

        public BossStartInfo(BossFightKind kind, string[] objects, string fsm, string[] states, string[] events)
        {
            Kind = kind;
            Objects = objects ?? Array.Empty<string>();
            Fsm = fsm ?? string.Empty;
            States = states ?? Array.Empty<string>();
            Events = events ?? Array.Empty<string>();
        }

        /// <summary>True when the object name matches one of the start objects (a "(Clone)" suffix is ignored).</summary>
        public bool MatchesObject(string? objectName)
        {
            if (string.IsNullOrEmpty(objectName)) return false;
            string normalized = BossNames.Normalize(objectName!);
            for (int i = 0; i < Objects.Length; i++)
            {
                if (string.Equals(Objects[i], normalized, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>True when the FSM start event is delivered in an accepted state.</summary>
        public bool StartsOn(string? state, string? fsmEvent)
        {
            if (States.Length == 0 || Events.Length == 0) return false;
            return BossNames.Contains(States, state) && BossNames.Contains(Events, fsmEvent);
        }

        /// <summary>True when this is an FSM fight and all four names match one of its start conditions.</summary>
        public bool MatchesFsmStart(string? objectName, string? fsmName, string? state, string? fsmEvent)
        {
            if (Kind != BossFightKind.Fsm) return false;
            if (!string.Equals(Fsm, fsmName ?? string.Empty, StringComparison.Ordinal)) return false;
            return MatchesObject(objectName) && StartsOn(state, fsmEvent);
        }
    }

    /// <summary>Arena bounds of a boss fight.</summary>
    public sealed class BossAreaInfo
    {
        /// <summary>Default "near the boss" radius for arenas without an explicit trigger collider.</summary>
        public const float DefaultNearBossRadius = 22f;

        public BossAreaKind Kind { get; }
        public string[] Objects { get; }

        /// <summary>Proximity radius used by <see cref="BossAreaKind.NearBoss"/> (world units).</summary>
        public float Radius { get; }

        public BossAreaInfo(BossAreaKind kind, string[] objects, float radius = DefaultNearBossRadius)
        {
            Kind = kind;
            Objects = objects ?? Array.Empty<string>();
            Radius = radius > 0f ? radius : DefaultNearBossRadius;
        }
    }

    /// <summary>
    /// Pure rules for boss arena membership. Trigger and NearBoss arenas share the same safe fallback:
    /// when the scene anchor (trigger object / boss body) cannot be resolved, the whole room counts so
    /// a renamed or inactive object can never block a fight forever.
    /// </summary>
    public static class BossAreaRule
    {
        public static bool IsInside(BossAreaInfo? area, bool anchorResolved, bool insideAnchor)
        {
            if (area == null) return false;
            if (area.Kind == BossAreaKind.Room) return true;
            return anchorResolved ? insideAnchor : true;
        }

        public static bool IsWithinProximity(float deltaX, float deltaY, float radius)
        {
            if (radius <= 0f) return false;
            return deltaX * deltaX + deltaY * deltaY <= radius * radius;
        }
    }

    /// <summary>
    /// One Act 1 boss of the catalog: its defeat flag(s) in PlayerData, its room, the boss object(s), how the
    /// fight starts, where the arena is and its base health (used for co-op health scaling).
    /// </summary>
    public sealed class BossEntry
    {
        private static readonly IReadOnlyDictionary<string, int> EmptyBodyHp =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public string Key { get; }
        public string DisplayName { get; }
        public string Flag { get; }
        public string[] ExtraFlags { get; }
        public string[] Scenes { get; }
        public string[] BossObjects { get; }
        public BossStartInfo Start { get; }
        public BossAreaInfo Area { get; }
        public int BaseHp { get; }
        public IReadOnlyDictionary<string, int> BodyHp { get; }
        public string? BossScene { get; }

        public BossEntry(
            string key,
            string displayName,
            string flag,
            string[] scenes,
            string[] bossObjects,
            BossStartInfo start,
            BossAreaInfo area,
            int baseHp,
            string[]? extraFlags = null,
            IReadOnlyDictionary<string, int>? bodyHp = null,
            string? bossScene = null)
        {
            Key = key ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
            Flag = flag ?? string.Empty;
            ExtraFlags = extraFlags ?? Array.Empty<string>();
            Scenes = scenes ?? Array.Empty<string>();
            BossObjects = bossObjects ?? Array.Empty<string>();
            Start = start ?? throw new ArgumentNullException(nameof(start));
            Area = area ?? new BossAreaInfo(BossAreaKind.Room, Array.Empty<string>());
            BaseHp = Math.Max(1, baseHp);
            BodyHp = bodyHp ?? EmptyBodyHp;
            BossScene = bossScene;
        }

        /// <summary>True when the scene name is this boss's room (primary or an alternate encounter room).</summary>
        public bool MatchesScene(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            for (int i = 0; i < Scenes.Length; i++)
            {
                if (string.Equals(Scenes[i], scene, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>True when the object name is one of the boss's bodies (a "(Clone)" suffix is ignored).</summary>
        public bool IsBossObject(string? objectName)
        {
            if (string.IsNullOrEmpty(objectName)) return false;
            string normalized = BossNames.Normalize(objectName!);
            for (int i = 0; i < BossObjects.Length; i++)
            {
                if (string.Equals(BossObjects[i], normalized, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>Base health of the given body, or the entry's common base health.</summary>
        public int BaseHpFor(string? objectName)
        {
            if (!string.IsNullOrEmpty(objectName))
            {
                string normalized = BossNames.Normalize(objectName!);
                foreach (var pair in BodyHp)
                {
                    if (string.Equals(pair.Key, normalized, StringComparison.OrdinalIgnoreCase)) return pair.Value;
                }
            }
            return BaseHp;
        }

        /// <summary>All defeat flags of this boss (the main flag first).</summary>
        public string[] AllFlags()
        {
            if (ExtraFlags.Length == 0) return new[] { Flag };
            var flags = new string[1 + ExtraFlags.Length];
            flags[0] = Flag;
            Array.Copy(ExtraFlags, 0, flags, 1, ExtraFlags.Length);
            return flags;
        }

        public override string ToString() => $"{Key} ({DisplayName}) scene={Scenes[0]}";
    }

    internal static class BossNames
    {
        internal static string Normalize(string name)
        {
            const string cloneSuffix = " (Clone)";
            return name.EndsWith(cloneSuffix, StringComparison.Ordinal)
                ? name.Substring(0, name.Length - cloneSuffix.Length)
                : name;
        }

        internal static bool Contains(string[] list, string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < list.Length; i++)
            {
                if (string.Equals(list[i], value, StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Built-in catalog of the 15 Act 1 bosses. Data mirrors the Silkbound boss catalog and was cross-checked
    /// against the game decompile / scene bundles and PlayerData fields. No external files are required.
    /// </summary>
    public static class BossCatalog
    {
        public const int Act1BossCount = 15;

        private static readonly BossEntry[] Act1Entries = BuildAct1();
        private static readonly Dictionary<string, BossEntry> ByKey = BuildIndex();

        /// <summary>All catalogued Act 1 bosses, in catalog order.</summary>
        public static IReadOnlyList<BossEntry> Act1 => Act1Entries;

        private static Dictionary<string, BossEntry> BuildIndex()
        {
            var index = new Dictionary<string, BossEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Act1Entries.Length; i++) index[Act1Entries[i].Key] = Act1Entries[i];
            return index;
        }

        /// <summary>Finds an entry by its stable key (e.g. <c>mossMother</c>).</summary>
        public static BossEntry? FindByKey(string? key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return ByKey.TryGetValue(key!, out var entry) ? entry : null;
        }

        /// <summary>Finds the first entry whose defeat flag (main or extra) equals <paramref name="flag"/>.</summary>
        public static BossEntry? FindByFlag(string? flag)
        {
            if (string.IsNullOrEmpty(flag)) return null;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                var entry = Act1Entries[i];
                if (string.Equals(entry.Flag, flag, StringComparison.Ordinal)) return entry;
                for (int j = 0; j < entry.ExtraFlags.Length; j++)
                {
                    if (string.Equals(entry.ExtraFlags[j], flag, StringComparison.Ordinal)) return entry;
                }
            }
            return null;
        }

        /// <summary>All catalogued bosses of a room (Bone_East_08 has two boss scenes).</summary>
        public static IReadOnlyList<BossEntry> FindAllByScene(string? scene)
        {
            var result = new List<BossEntry>();
            if (string.IsNullOrEmpty(scene)) return result;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                if (Act1Entries[i].MatchesScene(scene)) result.Add(Act1Entries[i]);
            }
            return result;
        }

        /// <summary>Finds the boss of <paramref name="scene"/> owning an object with the given name.</summary>
        public static BossEntry? FindBySceneObject(string? scene, string? objectName)
        {
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(objectName)) return null;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                var entry = Act1Entries[i];
                if (entry.MatchesScene(scene) && entry.IsBossObject(objectName)) return entry;
            }
            return null;
        }

        /// <summary>
        /// Cheap pre-filter for the FSM event hook: true when the room has an FSM boss whose start event
        /// includes <paramref name="fsmEvent"/> (no component lookups on unrelated events).
        /// </summary>
        public static bool HasFsmStartEvent(string? scene, string? fsmEvent)
        {
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(fsmEvent)) return false;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                var entry = Act1Entries[i];
                if (entry.Start.Kind != BossFightKind.Fsm) continue;
                if (!entry.MatchesScene(scene)) continue;
                if (BossNames.Contains(entry.Start.Events, fsmEvent)) return true;
            }
            return false;
        }

        /// <summary>Finds the FSM boss whose start event is delivered on the given owner/FSM/state.</summary>
        public static BossEntry? FindByFsmStart(string? scene, string? objectName, string? fsmName, string? state, string? fsmEvent)
        {
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(fsmEvent)) return null;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                var entry = Act1Entries[i];
                if (!entry.MatchesScene(scene)) continue;
                if (entry.Start.MatchesFsmStart(objectName, fsmName, state, fsmEvent)) return entry;
            }
            return null;
        }

        /// <summary>Finds the BattleScene boss started by the given BattleScene object in this room.</summary>
        public static BossEntry? FindByBattleScene(string? scene, string? battleSceneObjectName)
        {
            if (string.IsNullOrEmpty(scene)) return null;
            for (int i = 0; i < Act1Entries.Length; i++)
            {
                var entry = Act1Entries[i];
                if (!entry.MatchesScene(scene)) continue;
                if (entry.Start.Kind == BossFightKind.BattleScene && entry.Start.MatchesObject(battleSceneObjectName))
                    return entry;
            }
            return null;
        }

        private static BossStartInfo Fsm(string startObject, string fsm, string[] states, string[] events) =>
            new BossStartInfo(BossFightKind.Fsm, new[] { startObject }, fsm, states, events);

        private static BossStartInfo Battle(string battleSceneObject = "Battle Scene") =>
            new BossStartInfo(BossFightKind.BattleScene, new[] { battleSceneObject }, string.Empty, Array.Empty<string>(), Array.Empty<string>());

        private static BossAreaInfo NearBoss(float radius = BossAreaInfo.DefaultNearBossRadius) =>
            new BossAreaInfo(BossAreaKind.NearBoss, Array.Empty<string>(), radius);

        private static BossAreaInfo Trigger(params string[] objects) => new BossAreaInfo(BossAreaKind.Trigger, objects);

        private static BossEntry[] BuildAct1()
        {
            var dockBodyHp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Dock Guard Slasher"] = 720,
                ["Dock Guard Thrower"] = 520
            };

            return new[]
            {
                new BossEntry(
                    "mossMother", "Moss Mother", "defeatedMossMother",
                    new[] { "Tut_03" },
                    new[] { "Mossbone Mother" },
                    Battle(), Trigger("Battle Scene"), 120),

                new BossEntry(
                    "bellBeast", "Bell Beast", "defeatedBellBeast",
                    new[] { "Bone_05" },
                    new[] { "Bone Beast" },
                    Fsm("Bone Beast", "Control", new[] { "Dormant" }, new[] { "BATTLE START" }),
                    NearBoss(), 150),

                new BossEntry(
                    "skullKing", "Skull King", "skullKingDefeated",
                    new[] { "Bone_15" },
                    new[] { "Skull King" },
                    Fsm("Skull King", "Behaviour", new[] { "State Check", "In Roof" }, new[] { "WAKE" }),
                    NearBoss(), 450,
                    extraFlags: new[] { "skullKingDefeatedBlackThreaded" }),

                new BossEntry(
                    "lace", "Lace", "defeatedLace1",
                    new[] { "Bone_East_12" },
                    new[] { "Lace Boss1" },
                    Fsm("Lace Boss1", "Control", new[] { "Dormant" }, new[] { "ENTER" }),
                    NearBoss(), 250),

                new BossEntry(
                    "dockForemen", "Dock Foremen", "defeatedDockForemen",
                    new[] { "Dock_09" },
                    new[] { "Dock Guard Slasher", "Dock Guard Thrower" },
                    Fsm("Boss Scene", "Control", new[] { "Battle Ready" }, new[] { "ENTER", "MINION DAMAGED" }),
                    Trigger("Battle Start Range"), 720,
                    bodyHp: dockBodyHp),

                new BossEntry(
                    "fourthChorus", "Fourth Chorus", "defeatedSongGolem",
                    new[] { "Bone_East_08" },
                    new[] { "SG_head", "song_golem" },
                    Fsm("Boss Scene", "Control", new[] { "Meet Ready", "Remeet Ready" }, new[] { "ENTER" }),
                    Trigger("Start Range"), 500,
                    bossScene: "Bone_East_08_boss_golem"),

                new BossEntry(
                    "savageBeastfly", "Savage Beastfly", "defeatedBoneFlyerGiantGolemScene",
                    new[] { "Bone_East_08" },
                    new[] { "Bone Flyer Giant" },
                    Fsm("Bone Flyer Giant", "Control", new[] { "Rematch Ready" }, new[] { "BATTLE START" }),
                    Trigger("Wake Range"), 650,
                    bossScene: "Bone_East_08_boss_beastfly"),

                new BossEntry(
                    "antTrapper", "Ant Trapper", "defeatedAntTrapper",
                    new[] { "Bone_East_18b" },
                    new[] { "Bone Hunter Trapper" },
                    Fsm("Boss Scene", "Control", new[] { "Wait For Bench Break" }, new[] { "BENCH BREAK" }),
                    NearBoss(), 1000),

                new BossEntry(
                    "farFieldsGuard", "Guard in the Far Fields", "defeatedGuardBoneEast25",
                    new[] { "Bone_East_25" },
                    new[] { "Bone Hunter Throw" },
                    Fsm("Bone Hunter Throw", "Control", new[] { "Rest" }, new[] { "WAKE", "WAKE GUARD", "TOOK DAMAGE" }),
                    NearBoss(), 150),

                new BossEntry(
                    "moorwing", "Moorwing", "defeatedVampireGnatBoss",
                    new[] { "Greymoor_08", "Greymoor_05" },
                    new[] { "Vampire Gnat" },
                    Fsm("Vampire Gnat Scene", "Control", new[] { "Idle" }, new[] { "ENTER" }),
                    Trigger("Fight Start Range"), 600,
                    bossScene: "Greymoor_05_boss"),

                new BossEntry(
                    "crawfather", "Crawfather", "defeatedCrowCourt",
                    new[] { "Room_CrowCourt_02" },
                    new[] { "Crawfather" },
                    Battle(), Trigger("Battle Scene"), 1300),

                new BossEntry(
                    "widow", "Widow", "spinnerDefeated",
                    new[] { "Belltown_Shrine" },
                    new[] { "Spinner Boss" },
                    Fsm("Spinner Boss", "Control", new[] { "Dormant" }, new[] { "BATTLE START" }),
                    NearBoss(), 360),

                new BossEntry(
                    "sisterSplinter", "Sister Splinter", "defeatedSplinterQueen",
                    new[] { "Shellwood_18" },
                    new[] { "Splinter Queen" },
                    Fsm("Boss Scene", "Battle Control", new[] { "Idle", "Start Tension" }, new[] { "ENTER" }),
                    Trigger("Battle Start Range"), 310),

                new BossEntry(
                    "phantom", "Phantom", "defeatedPhantom",
                    new[] { "Organ_01" },
                    new[] { "Phantom" },
                    Fsm("Boss Scene", "Control", new[] { "Init" }, new[] { "ENTER" }),
                    NearBoss(), 650),

                new BossEntry(
                    "lastJudge", "Last Judge", "defeatedLastJudge",
                    new[] { "Coral_Judge_Arena" },
                    new[] { "Last Judge" },
                    Fsm("Boss Scene", "Control", new[] { "Out of Range", "Encountered" }, new[] { "ENTER" }),
                    Trigger("Needolin Range", "Refight Range"), 720)
            };
        }
    }
}
