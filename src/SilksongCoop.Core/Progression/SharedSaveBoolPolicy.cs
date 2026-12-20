using System;
using System.Collections.Generic;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Authoritative allow-list for PlayerData save booleans that may cross the network.
    /// The Mod hook delegates to this policy so engine-agnostic tests exercise the same
    /// production decision rather than a copied fallback specification.
    /// </summary>
    public static class SharedSaveBoolPolicy
    {
        public static readonly string[] AbilityBools =
        {
            "hasDash", "hasWalljump", "hasDoubleJump", "hasHarpoonDash",
            "hasSilkSpecial", "hasNeedleThrow", "hasThreadSphere", "hasParry",
            "hasSilkCharge", "hasSilkBomb", "hasSilkBossNeedle", "hasNeedolin",
            "hasNeedolinMemoryPowerup", "hasBrolly", "hasChargeSlash", "hasSuperJump",
            "hasQuill"
        };

        public static readonly string[] KeyItemBools =
        {
            "simpleKey", "bellTowerKey", "cryptKey", "abbeyKey",
            "boneBottomKey", "citadelCrestKey",
            // Remaining key/item/mask-piece/melody flags that were only in the save but never
            // shared: collected keys, purchased heart/spool pieces and melody unlocks.
            "CollectedDockDemoKey", "HasSlabKeyA", "HasSlabKeyB", "HasSlabKeyC",
            "CollectedDustCageKey", "collectedWardKey", "collectedWardBossKey", "collectedFortCellKey",
            "PurchasedBonebottomHeartPiece", "purchasedGrindleSpoolPiece", "MerchantEnclaveSpoolPiece",
            "pilgrimQuestSpoolCollected", "tookGreymoor17Spool",
            "CollectedHeartFlower", "CollectedHeartCoral", "CollectedHeartHunter", "CollectedHeartClover",
            "HasMelodyArchitect", "HasMelodyLibrarian", "HasMelodyConductor", "UnlockedMelodyLift",
            "PurchasedArchitectKey", "MerchantEnclaveWardKey", "MerchantEnclaveSimpleKey", "PurchasedBaySimpleKey",
            // Collectable side-effect unique bools (Craftmetal "Tool Metal" and friends). The
            // stack channel copies Collectables[name].Amount only; without these bools the
            // partner's CollectableItemBasic.CanGetMore() stayed true and the pickup could be
            // collected again, and Materium entries gated on them stayed locked.
            "CollectedToolMetal", "CollectedCommonSpine", "CollectedMementoGrey", "CollectedMementoSprintmaster",
            "collectedGiantGullRemains", "collectedPirateLodestone", "collectedBayKelpPsalmCylinder",
            "ConstructedMaterium", "DeskPlacedRelicList", "HasLocketLure", "hasLavaLure", "CompletedRedMemory",
            // Merchant / shop purchase flags: previously only the live ShopPurchasePacket carried
            // them, so a late joiner (and their catalogue) missed everything bought before.
            "MerchantEnclaveShellFragment", "MerchantEnclaveSocket", "MerchantEnclaveToolMetal",
            "PurchasedArchitectToolKit", "PurchasedBayMemoryLocket", "PurchasedBayTreasureTracker",
            "PurchasedBelltownMemoryLocket", "PurchasedBelltownShellFragment", "PurchasedBelltownSpoolSegment",
            "PurchasedBelltownToolPouch", "PurchasedBonebottomFaithToken", "PurchasedBonebottomToolMetal",
            "PurchasedForgeToolKit", "purchasedGrindleMemoryLocket", "purchasedGrindleSimpleKey",
            "purchasedGrindleToolKit", "PurchasedPilgrimsRestMemoryLocket", "PurchasedPilgrimsRestToolPouch",
            // Rescued fleas (SavedFleasCount is derived from these).
            "SavedFlea_Ant_03", "SavedFlea_Belltown_04", "SavedFlea_Bone_06", "SavedFlea_Bone_East_05",
            "SavedFlea_Bone_East_10_Church", "SavedFlea_Bone_East_17b", "SavedFlea_Coral_24", "SavedFlea_Coral_35",
            "SavedFlea_Crawl_06", "SavedFlea_Dock_03d", "SavedFlea_Dock_16", "SavedFlea_Dust_09",
            "SavedFlea_Dust_12", "SavedFlea_Greymoor_06", "SavedFlea_Greymoor_15b", "SavedFlea_Library_01",
            "SavedFlea_Library_09", "SavedFlea_Peak_05c", "SavedFlea_Shadow_10", "SavedFlea_Shadow_28",
            "SavedFlea_Shellwood_03", "SavedFlea_Slab_06", "SavedFlea_Slab_Cell", "SavedFlea_Song_11",
            "SavedFlea_Song_14", "SavedFlea_Under_21", "SavedFlea_Under_23"
        };

        public static readonly string[] MapBools =
        {
            "HasMossGrottoMap", "HasWildsMap", "HasBoneforestMap", "HasDocksMap",
            "HasGreymoorMap", "HasBellhartMap", "HasShellwoodMap", "HasCrawlMap",
            "HasHuntersNestMap", "HasJudgeStepsMap", "HasDustpensMap", "HasSlabMap",
            "HasPeakMap", "HasCitadelUnderstoreMap", "HasCoralMap", "HasSwampMap",
            "HasCloverMap", "HasAbyssMap", "HasHangMap", "HasSongGateMap",
            "HasHallsMap", "HasWardMap", "HasCogMap", "HasLibraryMap",
            "HasCradleMap", "HasArboriumMap", "HasAqueductMap", "HasWeavehomeMap",
            "HasBayTownMap", "HasBaySeaMap", "HasBayFortMap", "HasBlueIslandMap",
            "HasBayGalleonMap", "HasBayKelpForestMap"
        };

        private static readonly HashSet<string> AbilitySet =
            new HashSet<string>(AbilityBools, StringComparer.Ordinal);
        private static readonly HashSet<string> KeyItemSet =
            new HashSet<string>(KeyItemBools, StringComparer.Ordinal);
        private static readonly HashSet<string> MapSet =
            new HashSet<string>(MapBools, StringComparer.Ordinal);

        /// <summary>
        /// True when the specified name is a known map-obtained boolean. Requires an exact
        /// ordinal match against the production map allow-list.
        /// </summary>
        public static bool IsMapBool(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            return MapSet.Contains(name);
        }

        public static bool IsAllowed(string itemId, ItemCategory category)
        {
            if (string.IsNullOrWhiteSpace(itemId)) return false;
            if (category == ItemCategory.Ability) return AbilitySet.Contains(itemId) || MapSet.Contains(itemId);
            if (category == ItemCategory.KeyItem) return KeyItemSet.Contains(itemId);
            return false;
        }
    }
}
