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
            "PurchasedArchitectKey", "MerchantEnclaveWardKey", "MerchantEnclaveSimpleKey", "PurchasedBaySimpleKey"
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
