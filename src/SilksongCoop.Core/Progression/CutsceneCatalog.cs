using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Act 1 cutscene catalog: greetings, the fall into Greymoor, crests, skill shrines,
    /// memory scenes and the two personal rides (Bellway, caravan). Ported from the Silkbound
    /// reference's cutscenes.json; the fields are the same (name, scenes, object path, FSM,
    /// start states, follow, release, skip, cancel, keeps_hero). The catalog is a plain
    /// code table so the mod needs no JSON dependency and the logic is unit-testable.
    /// </summary>
    public static class CutsceneCatalog
    {
        private static readonly CutsceneEntry[] Entries = Build();

        /// <summary>All catalog entries.</summary>
        public static IReadOnlyList<CutsceneEntry> All => Entries;

        /// <summary>
        /// The catalog entries that play in a room and are shared with the room (not a
        /// personal ride: rides stay their rider's own and are never followed).
        /// </summary>
        public static IEnumerable<CutsceneEntry> FollowedInRoom(string? scene)
        {
            for (int i = 0; i < Entries.Length; i++)
            {
                var entry = Entries[i];
                if (entry.Follow && !entry.KeepsHero && entry.PlaysIn(scene)) yield return entry;
            }
        }

        /// <summary>The catalog entries that play in a room (followed or not).</summary>
        public static IEnumerable<CutsceneEntry> InRoom(string? scene)
        {
            for (int i = 0; i < Entries.Length; i++)
                if (Entries[i].PlaysIn(scene)) yield return Entries[i];
        }

        /// <summary>The entry by its catalog name, or null.</summary>
        public static CutsceneEntry? Find(string? name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            for (int i = 0; i < Entries.Length; i++)
                if (string.Equals(Entries[i].Name, name, StringComparison.Ordinal)) return Entries[i];
            return null;
        }

        private static CutsceneEntry[] Build()
        {
            var list = new List<CutsceneEntry>();

            // ---- Story / greetings / transitions ----
            list.Add(E("opening", S("Tut_01"), "Tutorial Intro Cutscene", "Control", S("Hornet Down"), follow: false));
            list.Add(E("weakness_scene", S("Tut_01", "Tut_03"), "Weakness Scene", "Control", S("Take Control"), follow: false));
            // Bone Bottom's first entry: the Churchkeeper's hail, Hornet's collapse (its own
            // Weakness Scene, gate flag churchKeeperIntro) and the talk that follows are one
            // room FSM; the room follows it so both players watch the same collapse together
            // (StorySkipHooks still disarms it when the flag arrives for a late joiner).
            list.Add(E("churchkeeper_intro", S("Bonetown"), "Churchkeeper Intro Scene", "Control",
                S("Wait for Hero Grounded"), follow: true, release: "End"));
            list.Add(E("bonetown_weakness", S("Bonetown"), "Weakness Scene", "Control",
                S("Take Control"), follow: true, release: "Resume"));
            list.Add(E("bellhart_arrival", S("Belltown"), "Cinematic Player", "Cutscene Control", S("Init"), follow: false));
            list.Add(E("bellhart_web", S("Belltown"), "Webbed Hero", "Web Control", S("Take Control"), follow: false));
            // The fall into Greymoor: one hero crashes through Bone_East_11's floor; the others follow.
            list.Add(E("greymoor_crash", S("Bone_East_11"), "Greymoor Entry/crashExit", "Control",
                S("State 2", "State 3")));
            list.Add(E("judge_gate", S("Coral_Judge_Arena"), "Boss Scene", "Control", S("Gate Open To Cinematic"), follow: false));
            list.Add(E("mr_mushroom", S("Tut_03", "Bonetown", "Bone_East_14b", "Greymoor_06"),
                "Mr Mushroom NPC", "Control", S("Rocket Start"), follow: false));
            list.Add(E("lace_intro", S("Bone_East_12"), "Boss Scene/Lace Boss1", "Control", S("Take Control 2"), follow: false));
            list.Add(E("widow_intro", S("Belltown_Shrine"),
                "Black Thread States Thread Only Variant/Normal World/Boss Scene/Speak Region",
                "Dialogue", S("End"), release: "End"));
            list.Add(E("widow_win", S("Belltown_Shrine", "Memory_Needolin"),
                "Black Thread States Thread Only Variant/Normal World/Boss Scene/Spinner Boss",
                "Control", S("Hornet Dash"), follow: false));
            list.Add(E("phantom_parry", S("Organ_01"), "Boss Scene/Phantom", "Control", S("Hornet Position"), follow: false));

            // ---- Memory scenes: silk hearts (each player's own memory instance; not followed) ----
            list.Add(E("silk_heart_bellbeast", S("Bone_05"), "Boss Scene/Silk Heart", "Control",
                S("Take Control"), follow: false));
            list.Add(E("silk_heart_songgolem", S("Bone_East_08"), "Boss Scene/Silk Heart", "Control",
                S("Take Control"), follow: false));

            // ---- Skill shrines (Inspection FSM, bind-driven, followed from Look Back) ----
            list.Add(E("shrine_silkspear", S("Mosstown_02"), "Ability Scene/Shrine Weaver Ability", "Inspection",
                S("Look Back"), release: "Set Finished"));
            list.Add(E("shrine_swift_step", S("Bone_East_05"), "Ability Scene (1)/Shrine Weaver Ability", "Inspection",
                S("Look Back"), release: "Set Finished"));
            list.Add(E("shrine_silk_charge", S("Crawl_05"), "Ability Scene (2)/Shrine Weaver Ability", "Inspection",
                S("Look Back"), release: "Set Finished"));
            list.Add(E("shrine_thread_storm", S("Greymoor_22"), "Ability Scene/Shrine Weaver Ability", "Inspection",
                S("Look Back"), release: "Set Finished"));
            list.Add(E("shrine_cling_grip", S("Shellwood_10"), "Ability Scene (1)/Shrine Weaver Ability", "Inspection",
                S("Look Back"), release: "Set Finished"));

            // ---- Crest shrines (load their memory scene; To Memory is not followed) ----
            list.Add(Crest("crest_beast", S("Ant_19"), "Crest Get Shrine"));
            list.Add(Crest("crest_wanderer", S("Chapel_Wanderer"), "Group (1)/Crest Get Shrine"));
            list.Add(Crest("crest_reaper", S("Greymoor_20c"), "Crest Get Shrine"));
            list.Add(Crest("crest_seafarer_bay02", S("Bay_02"), "Present/Crest Get Shrine"));
            list.Add(Crest("crest_seafarer", S("Bay_Fort_08", "Bay_Treasure_Island"), "Crest Get Shrine"));

            // ---- Other Act 1 ability/outro cutscenes ----
            list.Add(E("bay_town_assault_outro", S("Bay_01"), "Battle Scene/Wave 4/Bay Pirate Boss/Bay Defeat NPC",
                "Control", S("Bay Outro 1"), release: "End",
                skip: S("Jump Away End", "End")));
            list.Add(E("bay_treasure_island_outro", S("Bay_Treasure_Island"),
                "Boss Scene Control/Boss Scene/Bay Pirate Boss/Final Defeat NPC",
                "Control", S("Outro Dlg"), release: "Activate Crest Shrine"));
            list.Add(E("drifters_cloak", S("Bone_East_Umbrella"), "_NPCs/Seamstress", "Dialogue",
                S("Fade Down"), release: "Talk End 3"));
            list.Add(E("charge_slash", S("Room_Pinstress"),
                "Pinstress States/Ground Sitting/Pinstress Interior Ground Sit",
                "Behaviour", S("Reposition", "Cinematic"), release: "Down To Idle"));
            list.Add(E("needolin_memory", S("Shellwood_11b", "Ant_Queen", "Aqueduct_06", "Aqueduct_07",
                "Bone_East_18b", "Coral_Tower_01", "Crawl_01", "Crawl_10", "Dock_02b", "Greymoor_21"),
                "thread_memory", "FSM", S("Deep Memory Enter Fall"), follow: false));

            // ---- Rides: personal, kept with their own hero; only the rider travels ----
            list.Add(E("bellway_ride", S("Bone_05", "Bellway_01", "Bellway_02", "Bellway_03", "Bellway_04",
                "Bellway_08", "Bellway_Aqueduct", "Belltown_basement", "Shellwood_19"),
                "Bone Beast NPC", "Interaction", S("Appear Delay"),
                skip: S("Hero Call", "Open map", "Choose Scene", "Invalid", "End Travel Interaction",
                    "Fade", "Hero Jump", "Hero Fire", "Jump Sing", "Time Passes", "Go To Stag Cutscene",
                    "Wait Finished Entering", "Take Control", "Hero Fing Out", "Travel Arrive End"),
                keepsHero: true));
            list.Add(E("caravan_ride", S("Bone_10", "Greymoor_08", "Coral_Judge_Arena"),
                "Black Thread States Thread Only Variant/Normal World/Caravan", "Quest End Sequence",
                S("Travel", "No Travel", "Fade Down", "Set Location", "Travel?", "Sound With", "Sound Without"),
                keepsHero: true, leaveAt: S("Sound With", "Sound Without")));
            list.Add(E("farsight", S("Belltown_Room_Spare"), "Farsight Cinematic Player", "Sequence",
                S("Cinematic"), follow: false));
            list.Add(E("bay_submersible", S("Bay_Submersible"), "Machine", "Sub Map", S("Fade Start"), follow: false));
            list.Add(E("boatbug_ride", S("Bay_01", "Bay_Fort_01", "Bay_Island", "Bay_Island_Clam",
                "Bay_Island_Pillars", "Bay_Island_Tavern", "Bay_Island_Twins", "Bay_Mansion", "Bay_Open_Sea",
                "Bay_Raft", "Bay_Ship_Escape", "Bay_Treasure_Island"),
                "Bay Boatbug Boat", "Control", S("Row Anim Start", "Fade Down", "Fade Down First Blue Travel"),
                follow: false));

            return list.ToArray();
        }

        private static CutsceneEntry Crest(string name, string[] scenes, string obj) =>
            E(name, scenes, obj, "Control", S("Jump Up"), release: "End 2", cancel: "Cancel", skip: S("To Memory"));

        private static CutsceneEntry E(string name, string[] scenes, string obj, string fsm, string[] start,
            bool follow = true, string? release = null, string[]? skip = null, string? cancel = null,
            bool keepsHero = false, string[]? leaveAt = null) =>
            new CutsceneEntry(name, scenes, obj, fsm, start, follow, release, skip, cancel, keepsHero, leaveAt);

        private static string[] S(params string[] values) => values;
    }
}
