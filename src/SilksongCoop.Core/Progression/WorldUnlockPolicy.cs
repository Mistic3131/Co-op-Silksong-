using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Authoritative allow-list for the PlayerData boolean flags replicated by the additive
    /// <c>WorldUnlockSync</c> packet. Fast travel stations and tubes are set by scene PlayMaker
    /// FMAs (<c>SetPlayerDataBool</c>) rather than by a shop; map pins/markers are sold by the
    /// mapper as ShopItem assets (<c>hasPinBench</c>, <c>hasPinShop</c>, ...). The packet carries
    /// a 64-bit mask whose bit <c>i</c> corresponds to <see cref="BoolFlags"/>[i].
    /// Exact ordinal match only: a modified peer can never write an arbitrary PlayerData flag.
    /// </summary>
    public static class WorldUnlockPolicy
    {
        /// <summary>Maximum number of flags representable by the packet's 64-bit mask.</summary>
        public const int MaxFlags = 64;

        public static readonly string[] BoolFlags =
        {
            // Fast travel unlock state and bellway stations (Bellway_*.unity FSM).
            "UnlockedFastTravel",
            "UnlockedFastTravelTeleport",
            "UnlockedDocksStation",
            "UnlockedBoneforestEastStation",
            "UnlockedGreymoorStation",
            "UnlockedBelltownStation",
            "UnlockedCoralTowerStation",
            "UnlockedCityStation",
            "UnlockedPeakStation",
            "UnlockedShellwoodStation",
            "UnlockedShadowStation",
            "UnlockedAqueductStation",
            // Tube stations (Tube Travel Map prefab).
            "UnlockedSongTube",
            "UnlockedUnderTube",
            "UnlockedCityBellwayTube",
            "UnlockedHangTube",
            "UnlockedEnclaveTube",
            "UnlockedArboriumTube",
            // Map pins bought from the mapper (PlayerData.HasAnyPin / maps_assets_all).
            "hasPinBench",
            "hasPinCocoon",
            "hasPinShop",
            "hasPinSpa",
            "hasPinStag",
            "hasPinTube",
            "hasPinFleaMarrowlands",
            "hasPinFleaMidlands",
            "hasPinFleaBlastedlands",
            "hasPinFleaCitadel",
            "hasPinFleaPeaklands",
            "hasPinFleaMucklands",
            // Map markers sold by the mapper.
            "hasMarker",
            "hasMarker_a",
            "hasMarker_b",
            "hasMarker_c",
            "hasMarker_d",
            "hasMarker_e",
            // Shopkeeper discovery flags used by shop pins / shop presence.
            "SeenBoneBottomShopKeep",
            "SeenGrindleShop"
        };

        /// <summary>Bit mask with every allowed flag bit set.</summary>
        public static ulong AllBitsMask { get; } = ComputeAllBitsMask();

        private static ulong ComputeAllBitsMask()
        {
            int count = Math.Min(BoolFlags.Length, MaxFlags);
            return count >= 64 ? ulong.MaxValue : (1UL << count) - 1UL;
        }

        private static readonly HashSet<string> AllowedSet =
            new HashSet<string>(BoolFlags, StringComparer.Ordinal);

        /// <summary>
        /// True when the specified name is an allowed world-unlock flag (exact ordinal match).
        /// </summary>
        public static bool IsAllowed(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return AllowedSet.Contains(name);
        }

        /// <summary>
        /// Returns the bit index of the flag in the packet mask, or -1 when not allowed.
        /// </summary>
        public static int IndexOf(string? name)
        {
            if (string.IsNullOrEmpty(name)) return -1;
            for (int i = 0; i < BoolFlags.Length && i < MaxFlags; i++)
            {
                if (string.Equals(BoolFlags[i], name, StringComparison.Ordinal)) return i;
            }
            return -1;
        }
    }
}
