using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Captures the full effect of a local shop purchase (PlayerData bool/int flags, extra flags,
    /// saved item and upgrade-from item) and forwards it to the partner via <see cref="InventorySyncManager.SendShopPurchase"/>.
    /// Every failure is swallowed so a capture bug can never break the purchase in-game.
    /// </summary>
    [HarmonyPatch]
    public static class ShopHooks
    {
        private const int MaxFlags = ShopPurchaseLimits.MaxFlags;
        private const int MaxInts = ShopPurchaseLimits.MaxInts;
        private const int MaxNameLength = ShopPurchaseLimits.MaxNameLength;

        // Reflection over ShopItem private serialized fields (cheap, cached; the type never changes at runtime).
        private static readonly FieldInfo? BoolNameField = Access<FieldInfo>(() => typeof(ShopItem).GetField("playerDataBoolName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? IntNameField = Access<FieldInfo>(() => typeof(ShopItem).GetField("playerDataIntName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? ExtraBoolsField = Access<FieldInfo>(() => typeof(ShopItem).GetField("setExtraPlayerDataBools", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? ExtraIntsField = Access<FieldInfo>(() => typeof(ShopItem).GetField("setExtraPlayerDataInts", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? SavedItemField = Access<FieldInfo>(() => typeof(ShopItem).GetField("savedItem", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? UpgradeFromField = Access<FieldInfo>(() => typeof(ShopItem).GetField("upgradeFromItem", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
        private static readonly FieldInfo? OperationNameField = Access<FieldInfo>(() => typeof(PlayerDataIntOperation).GetField("variableName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));

        private static T? Access<T>(Func<T?> getter) where T : class
        {
            try { return getter(); }
            catch { return null; }
        }

        /// <summary>
        /// Harmony postfix on ShopItem.SetPurchased. Runs after the original method completed
        /// (so all PlayerData flags and the saved item were already applied locally).
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ShopItem), nameof(ShopItem.SetPurchased))]
        public static void PostfixSetPurchased(ShopItem __instance, int subItemIndex)
        {
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (__instance == null) return;
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                var sync = InventorySyncManager.Instance;
                if (sync == null) return;

                var playerData = PlayerData.instance;
                if (playerData == null) return;

                var boolNames = new List<string>();
                var boolValues = new List<bool>();
                var intNames = new List<string>();
                var intValues = new List<int>();

                // 1. playerDataBoolName -> true (only when the flag actually reads true now).
                string? boolName = ReadString(__instance, BoolNameField);
                if (!string.IsNullOrEmpty(boolName))
                {
                    try
                    {
                        if (playerData.GetBool(boolName!))
                            AddBool(boolNames, boolValues, boolName!);
                    }
                    catch { }
                }

                // 2. playerDataIntName -> value of the selected sub-item (read back from PlayerData after purchase).
                string? intName = ReadString(__instance, IntNameField);
                if (!string.IsNullOrEmpty(intName) && IsValidName(intName))
                {
                    try
                    {
                        if (TryGetSubItem(__instance, subItemIndex) != null)
                        {
                            int intValue = playerData.GetInt(intName!);
                            // PlayerData.GetInt returns -9999 when the field is missing or is not
                            // an int/enum field; never put that sentinel on the wire.
                            if (intValue != -9999)
                                AddInt(intNames, intValues, intName!, intValue);
                        }
                    }
                    catch { }
                }

                // 3. Extra bools -> true (game sets every non-empty name to true).
                var extraBools = ReadField<string[]>(__instance, ExtraBoolsField);
                if (extraBools != null)
                {
                    foreach (var name in extraBools)
                    {
                        if (string.IsNullOrEmpty(name) || !IsValidName(name)) continue;
                        try
                        {
                            if (playerData.GetBool(name))
                                AddBool(boolNames, boolValues, name);
                        }
                        catch { }
                    }
                }

                // 4. Extra int operations -> read the resulting value from PlayerData after Execute().
                var extraInts = ReadField<PlayerDataIntOperation[]>(__instance, ExtraIntsField);
                if (extraInts != null)
                {
                    foreach (var op in extraInts)
                    {
                        string? opName = ReadOperationName(op);
                        if (string.IsNullOrEmpty(opName) || !IsValidName(opName!)) continue;
                        try
                        {
                            AddInt(intNames, intValues, opName!, playerData.GetInt(opName!));
                        }
                        catch { }
                    }
                }

                // 5. Saved item (tool or collectable).
                var savedItem = ReadField<SavedItem>(__instance, SavedItemField);
                byte itemKind = (byte)ShopPurchaseItemKind.None;
                string itemName = string.Empty;
                if (savedItem != null && !string.IsNullOrEmpty(savedItem.name) && IsValidName(savedItem.name))
                {
                    if (savedItem is ToolItem)
                        itemKind = (byte)ShopPurchaseItemKind.Tool;
                    else if (savedItem is CollectableItem)
                        itemKind = (byte)ShopPurchaseItemKind.Collectable;
                    itemName = savedItem.name;
                }

                // 6. Upgrade-from item (consumed locally; receiver consumes its own copy).
                var upgradeFrom = ReadField<CollectableItem>(__instance, UpgradeFromField);
                string upgradeName = upgradeFrom != null && !string.IsNullOrEmpty(upgradeFrom.name) && IsValidName(upgradeFrom.name)
                    ? upgradeFrom.name
                    : string.Empty;

                // Nothing to synchronize at all -> skip.
                if (boolNames.Count == 0 && intNames.Count == 0 && itemKind == 0 && upgradeName.Length == 0)
                    return;

                var now = NetworkClock.NowMs;
                var packet = new ShopPurchasePacket
                {
                    Header = new PacketHeader(PacketType.ShopPurchase, NetworkChannels.Currency, 0, now),
                    TransactionId = Guid.NewGuid(),
                    BoolCount = (byte)boolNames.Count,
                    BoolNames = boolNames.ToArray(),
                    BoolValues = boolValues.ToArray(),
                    IntCount = (byte)intNames.Count,
                    IntNames = intNames.ToArray(),
                    IntValues = intValues.ToArray(),
                    ItemKind = itemKind,
                    ItemName = itemName,
                    UpgradeFromName = upgradeName
                };

                sync.SendShopPurchase(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Coop] Exception in PostfixSetPurchased: {ex.Message}");
            }
        }

        /// <summary>
        /// Suppresses the "map updated" popup/map screen while a partner's purchase is applied
        /// locally. PlayerDataCollectable.Get(showPopup: false) still calls
        /// GameManager.UpdateGameMapWithPopup(1f) for map items (isMap == true), which spawned
        /// the map UI on the receiver with no way to close it. The buyer's own purchase runs
        /// outside RemoteApplyScope and keeps its normal popup.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.UpdateGameMapWithPopup))]
        public static bool PrefixUpdateGameMapWithPopup() => !RemoteApplyScope.IsActive;

        private static void AddBool(List<string> names, List<bool> values, string name)
        {
            if (names.Count >= MaxFlags) return;
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.Ordinal)) return;
            }
            names.Add(name);
            values.Add(true);
        }

        private static void AddInt(List<string> names, List<int> values, string name, int value)
        {
            if (names.Count >= MaxInts) return;
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.Ordinal))
                {
                    values[i] = value;
                    return;
                }
            }
            names.Add(name);
            values.Add(value);
        }

        private static bool IsValidName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name!.Length > MaxNameLength) return false;
            return true;
        }

        private static string? ReadString(ShopItem item, FieldInfo? field)
        {
            if (field == null) return null;
            try { return field.GetValue(item) as string; }
            catch { return null; }
        }

        private static T? ReadField<T>(ShopItem item, FieldInfo? field) where T : class
        {
            if (field == null) return null;
            try { return field.GetValue(item) as T; }
            catch { return null; }
        }

        private static string? ReadOperationName(PlayerDataIntOperation op)
        {
            if (OperationNameField == null) return null;
            try { return OperationNameField.GetValue(op) as string; }
            catch { return null; }
        }

        private static object? TryGetSubItem(ShopItem item, int subItemIndex)
        {
            try
            {
                object subItem = item.GetSubItem(subItemIndex);
                return subItem.GetType().GetField("Value")?.GetValue(subItem);
            }
            catch
            {
                return null;
            }
        }
    }
}
