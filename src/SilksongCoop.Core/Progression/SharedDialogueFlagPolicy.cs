using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Authoritative allow-list for PlayerData "met" flags that record a first meeting with
    /// an NPC. Either player discovering an NPC mirrors the flag to the partner so both
    /// worlds agree on which NPCs have been introduced. Exact ordinal match only.
    /// </summary>
    public static class SharedDialogueFlagPolicy
    {
        public static readonly string[] MetBools =
        {
            "metSherma",
            "metShermaPilgrimsRest",
            "metShermaEnclave",
            "metMapper",
            "metDruid",
            "metLearnedPilgrim",
            "metLearnedPilgrimAct3",
            "metDicePilgrim",
            "metGarmond",
            "metGarmondAct3",
            "MetHalfwayHunterFan",
            "MetHunterFanOutside",
            "MetCrestUpgrader",
            "MetCrestUpgraderAct3",
            "MetBoneBottomShopKeep",
            "metAntQueenNPC",
            "MetPilgrimsRestShop",
            "MetAntMerchant",
            "MetPinChallengeBug",
            "MetHalfwayBartender",
            "MetHalfwayBartenderAct3",
            "MetSethNPC",
            "MetWoodWitch",
            "metGrubFarmer",
            "metGrubFarmerAct3",
            "MetGrubFarmerMimic",
            "metSwampMuckmen",
            "MetBelltownShopkeep",
            "MetBelltownBagpipers",
            "MetBelltownDoctorDoor",
            "MetBelltownDoctorDoorAct3",
            "MetBelltownDoctor",
            "MetFisherHomeBasic",
            "MetFisherHomeFull",
            "MetBelltownRelicDealer",
            "MetBelltownRelicDealerAct3",
            "MetForgeDaughter",
            "MetForgeDaughterAct3",
            "metGatePilgrim",
            "metGrindleAct3",
            "MetMaskMaker",
            "MetMaskMakerAct3",
            "MetArchitect",
            "MetArchitectAct3",
            "MetCityMerchantScavenge",
            "MetCityMerchantEnclave",
            "MetCityMerchantEnclaveAct3",
            "MetGourmandServant",
            "MetGourmandServantAct3",
            "metCaretaker",
            "MetEnclaveScaredPilgrim",
            "MetCaravanTroupeLeader",
            "MetCaravanTroupeLeaderGreymoor",
            "MetCaravanTroupeLeaderGreymoorScared",
            "MetCaravanTroupeLeaderJudge",
            "MetTroupeHunterWild",
            "MetSeamstress",
            "MetCaravanSpider",
            "MetCaravanSpiderCoral",
            "MetBayMansionAttendant",
            // Bone Bottom first story sequence: Hornet collapses in the street (Weakness Scene,
            // PD Bool = churchKeeperIntro) and the Churchkeeper (Caretaker) carries her inside.
            // The same "Set End" FSM state that sets churchKeeperIntro also sets
            // completedTutorial; ChurchKeeperLeftBasement is the post-basement continuation
            // checked by the same Bonetown intro controller. Ordered so the snapshot delivers
            // the accompanying flags before the gate flag that wakes the skip hook.
            "ChurchKeeperLeftBasement",
            "completedTutorial",
            "churchKeeperIntro"
        };

        private static readonly HashSet<string> MetSet =
            new HashSet<string>(MetBools, StringComparer.Ordinal);

        /// <summary>
        /// True when the specified name is an allowed NPC first-meeting flag. Exact ordinal
        /// match; null and empty names are rejected.
        /// </summary>
        public static bool IsAllowed(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            return MetSet.Contains(name);
        }
    }
}