using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Белый список PlayerData-флагов победы над крупными боссами. Игра хранит факт
    /// победы именно в этих bool-полях (например, <c>defeatedBellBeast</c>), а сценовый
    /// PlayMaker FSM проверяет их при входе в комнату и решает, спавнить ли бой.
    /// Синхронизация только победы (true вперёд) не даёт позднему гостю заново проходить
    /// уже побеждённого хостом босса. Точное ordinal-совпадение имени; произвольные
    /// (не боссовые) флаги PlayerData через этот список записать нельзя.
    /// </summary>
    public static class SharedBossDefeatPolicy
    {
        public static readonly string[] BossDefeatBools =
        {
            "defeatedMossMother",
            "defeatedMossEvolver",
            "DefeatedBonetownBoss",
            "skullKingDefeated",
            "skullKingDefeatedBlackThreaded",
            "defeatedBellBeast",
            "defeatedAntQueen",
            "defeatedAntQueenAfterRedMemory",
            "defeatedLace1",
            "defeatedSongGolem",
            "defeatedDockForemen",
            "defeatedBoneFlyerGiant",
            "defeatedBoneFlyerGiantGolemScene",
            "defeatedAntTrapper",
            // Act 1 guard in the Far Fields (Bone_East_25, Bone Hunter Throw): PlayerData.cs:1342.
            "defeatedGuardBoneEast25",
            "defeatedVampireGnatBoss",
            "defeatedCrowCourt",
            "defeatedWispPyreEffigy",
            "spinnerDefeated",
            "defeatedSplinterQueen",
            "defeatedSeth",
            "defeatedFlowerQueen",
            "defeatedRoachkeeperChef",
            "defeatedPhantom",
            "DefeatedSwampShaman",
            "defeatedCoralKing",
            "defeatedLastJudge",
            "defeatedGreyWarrior",
            "defeatedFirstWeaver",
            "defeatedBroodMother",
            "defeatedTrobbio",
            "defeatedTormentedTrobbio",
            "defeatedCogworkDancers",
            "defeatedLaceTower",
            "wardBossDefeated",
            "cog7_automaton_defeated",
            "defeatedSongChevalierBoss",
            "defeatedWhiteCloverstag",
            "defeatedCloverDancers",
            "defeatedBayTownAssault",
            "defeatedBayGull",
            "defeatedKelpPirateCrew",
            "defeatedBlueAngel",
            // Candidates found in PlayerData by the 4.1.12 review; the fields exist as bools
            // (PlayerData.cs:589, 1902, 1970). Confirm in a live session that they suppress
            // the boss respawn before relying on them.
            "garmondBlackThreadDefeated",
            "defeatedCoralDrillers",
            "defeatedCoralDrillerSolo"
        };

        private static readonly HashSet<string> BossDefeatSet =
            new HashSet<string>(BossDefeatBools, StringComparer.Ordinal);

        /// <summary>
        /// True, если имя — разрешённый флаг победы над боссом. Только точное
        /// ordinal-совпадение; null, пустые имена и небоссовые флаги отклоняются.
        /// </summary>
        public static bool IsAllowed(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            return BossDefeatSet.Contains(name);
        }
    }
}
