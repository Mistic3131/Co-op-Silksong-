using System;
using System.Collections.Generic;
using System.Reflection;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Coordinates applying item unlocks to local PlayerData, merging heart and silk fragment baselines,
    /// and managing bounded retry queues for inventory unlocks and currency receipts.
    /// Implements IInventoryGameplayActions to decouple inventory application from the main plugin.
    /// </summary>
    public sealed partial class InventoryApplicationCoordinator : IInventoryGameplayActions, ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly IInventorySyncService _inventorySync;
        private readonly IVitalsSyncService _vitalsSync;
        private readonly Func<INetworkTransport?> _transportProvider;
        private readonly Func<INetworkDiagnostics?> _diagnosticsProvider;

        private readonly Queue<(NetworkPeerId Peer, ItemUnlockPacket Packet, float Deadline)> _inventoryRetries = new();
        private readonly HashSet<(NetworkPeerId, Guid)> _inventoryRetryIds = new();
        private readonly Queue<(NetworkPeerId Peer, Guid TransactionId, float Deadline)> _pendingCurrencyReceipts = new();
        private readonly HashSet<(NetworkPeerId, Guid)> _pendingCurrencyReceiptIds = new();
        private const int MaxPendingCurrencyReceipts = 4096;

        // Applied shop purchase transaction ids (bounded) so a duplicated/replayed
        // ShopPurchase packet cannot grant a stackable collectable twice.
        private readonly HashSet<Guid> _appliedShopTransactions = new();
        private readonly Queue<Guid> _appliedShopTransactionOrder = new();
        private const int MaxRememberedShopTransactions = 256;

        // Live polling of Has*Map and dialogue met-flags so map/dialogue unlocks discovered
        // through raw PlayerData.SetBool are still broadcast to peers without a dedicated hook.
        private bool[]? _lastMapBoolValues;
        private bool[]? _lastMetBoolValues;
        private bool _sharedBoolPollSeeded;
        private float _nextSharedBoolPollAt;
        private FieldInfo?[]? _mapBoolFields;
        private FieldInfo?[]? _metBoolFields;
        // Safety net for ability flags: the game may set them through more than one variable
        // setter (or a direct field write); a missed hook must not lose the partner's unlock.
        private FieldInfo?[]? _abilityBoolFields;
        private bool[]? _lastAbilityBoolValues;
        // Same safety net for key/item/mask-piece/melody bools: many are written straight into
        // PlayerData fields (not SetBool), so a 0.25 s poll broadcasts newly acquired ones.
        private FieldInfo?[]? _keyItemBoolFields;
        private bool[]? _lastKeyItemBoolValues;

        // Silhouette map state (scenesMapped / mapAllRooms). Has*Map flags only unlock the
        // map items/zones; the map screen draws rooms from these fields.
        private static readonly FieldInfo? MapAllRoomsField =
            typeof(PlayerData).GetField("mapAllRooms", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? ScenesMappedField =
            typeof(PlayerData).GetField("scenesMapped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private HashSet<string>? _knownMappedScenes;
        private bool _knownMapAllRooms;
        private bool _mapProgressSeeded;
        private float _nextMapProgressPollAt;

        // Прогресс по боссам: флаги победы PlayerData (defeatedBellBeast и др.) и
        // шёлковые сердца (silkRegenMax). Сцена/FSM проверяет флаг победы при входе в
        // комнату и без него снова спавнит босса у позднего гостя, даже если хост убил
        // его в прошлой сессии (in-memory dead registry тогда пуст).
        private static readonly FieldInfo? SilkRegenMaxField =
            typeof(PlayerData).GetField("silkRegenMax", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo? AddToMaxSilkRegenMethod =
            typeof(HeroController).GetMethod("AddToMaxSilkRegen", BindingFlags.Instance | BindingFlags.Public,
                null, new[] { typeof(int) }, null);
        private FieldInfo?[]? _bossDefeatFields;
        private HashSet<string>? _knownDefeatedBosses;
        private int _knownSilkHearts;
        private float _nextBossProgressPollAt;
        private bool _bossFieldWarningLogged;

        public InventoryApplicationCoordinator(
            ISessionService sessionService,
            IInventorySyncService inventorySync,
            IVitalsSyncService vitalsSync,
            Func<INetworkTransport?> transportProvider,
            Func<INetworkDiagnostics?> diagnosticsProvider)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _inventorySync = inventorySync ?? throw new ArgumentNullException(nameof(inventorySync));
            _vitalsSync = vitalsSync ?? throw new ArgumentNullException(nameof(vitalsSync));
            _transportProvider = transportProvider ?? throw new ArgumentNullException(nameof(transportProvider));
            _diagnosticsProvider = diagnosticsProvider ?? throw new ArgumentNullException(nameof(diagnosticsProvider));
        }

        public void Initialize() { }

        public void OnSessionStarted(bool isHost)
        {
            ClearInventoryRetries();
            _fragmentPeers.Clear();
            _sharedBoolPollSeeded = false;
            _mapProgressSeeded = false;
            ResetBossProgressBaseline();
            ResetWorldUnlockBaseline();
        }

        public void OnSessionEnded()
        {
            ClearInventoryRetries();
            _fragmentPeers.Clear();
            _sharedBoolPollSeeded = false;
            _mapProgressSeeded = false;
            ResetBossProgressBaseline();
            ResetWorldUnlockBaseline();
        }

        public void Dispose()
        {
            ClearInventoryRetries();
        }

        public void Update()
        {
            PumpInventoryRetries();
            PumpCurrencyReceipts();
            PumpFragmentProgress();
            PollSharedBools();
            PollMapProgress();
            PollBossProgress();
            PollWorldUnlock();
        }

        /// <summary>
        /// Whether map/boss progress may be sent to peers. The receiver drops these packets
        /// unless inventory sharing is negotiated, so polling must not emit them either.
        /// </summary>
        private static bool IsInventorySharingEnabled
            => (SilksongCoopPlugin.Instance?.SessionSaveSharing & SaveSharing.Inventory) != 0;

        private static bool TryGetMapState(PlayerData pd, out bool allRooms, out HashSet<string>? mapped)
        {
            allRooms = false;
            mapped = null;
            if (MapAllRoomsField == null && ScenesMappedField == null) return false;
            try
            {
                if (MapAllRoomsField != null && MapAllRoomsField.GetValue(pd) is bool all) allRooms = all;
                if (ScenesMappedField != null)
                {
                    if (ScenesMappedField.GetValue(pd) is HashSet<string> scenes) mapped = scenes;
                    else if (MapAllRoomsField == null) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SeedMapProgress(bool allRooms, HashSet<string>? mapped)
        {
            _knownMappedScenes = new HashSet<string>(StringComparer.Ordinal);
            if (mapped != null)
            {
                foreach (var scene in mapped)
                {
                    if (string.IsNullOrEmpty(scene) || scene.Length > MapProgressPacket.MaxSceneNameLength) continue;
                    _knownMappedScenes.Add(scene);
                }
            }
            _knownMapAllRooms = allRooms;
            _mapProgressSeeded = true;
        }

        private void PollSharedBools()
        {
            if (Time.unscaledTime < _nextSharedBoolPollAt) return;
            // PlayerData.instance never returns null: its getter creates a default singleton.
            // Reading it before a save is loaded would fabricate one, so require a real instance.
            if (!PlayerData.HasInstance) return;
            var pd = PlayerData.instance;
            if (pd == null) return;
            _nextSharedBoolPollAt = Time.unscaledTime + 0.25f;

            var mapNames = SharedSaveBoolPolicy.MapBools;
            var metNames = SharedDialogueFlagPolicy.MetBools;
            var abilityNames = SharedSaveBoolPolicy.AbilityBools;
            var keyItemNames = SharedSaveBoolPolicy.KeyItemBools;

            if (_mapBoolFields == null && mapNames != null)
            {
                _mapBoolFields = BuildBoolFields(mapNames);
                _lastMapBoolValues = new bool[mapNames.Length];
            }
            if (_metBoolFields == null && metNames != null)
            {
                _metBoolFields = BuildBoolFields(metNames);
                _lastMetBoolValues = new bool[metNames.Length];
            }
            if (_abilityBoolFields == null && abilityNames != null)
            {
                _abilityBoolFields = BuildBoolFields(abilityNames);
                _lastAbilityBoolValues = new bool[abilityNames.Length];
            }
            if (_keyItemBoolFields == null && keyItemNames != null)
            {
                _keyItemBoolFields = BuildBoolFields(keyItemNames);
                _lastKeyItemBoolValues = new bool[keyItemNames.Length];
            }

            if (!_sharedBoolPollSeeded)
            {
                if (_lastMapBoolValues != null && mapNames != null)
                    for (int i = 0; i < _lastMapBoolValues.Length && i < mapNames.Length; i++)
                        _lastMapBoolValues[i] = ReadBoolField(pd, _mapBoolFields, i);
                if (_lastMetBoolValues != null && metNames != null)
                    for (int i = 0; i < _lastMetBoolValues.Length && i < metNames.Length; i++)
                        _lastMetBoolValues[i] = ReadBoolField(pd, _metBoolFields, i);
                if (_lastAbilityBoolValues != null && abilityNames != null)
                    for (int i = 0; i < _lastAbilityBoolValues.Length && i < abilityNames.Length; i++)
                        _lastAbilityBoolValues[i] = ReadBoolField(pd, _abilityBoolFields, i);
                if (_lastKeyItemBoolValues != null && keyItemNames != null)
                    for (int i = 0; i < _lastKeyItemBoolValues.Length && i < keyItemNames.Length; i++)
                        _lastKeyItemBoolValues[i] = ReadBoolField(pd, _keyItemBoolFields, i);
                _sharedBoolPollSeeded = true;
                return;
            }

            bool connected = _sessionService.SessionState?.IsConnected == true;

            if (_lastMapBoolValues != null && mapNames != null)
            {
                for (int i = 0; i < _lastMapBoolValues.Length && i < mapNames.Length; i++)
                {
                    bool current = ReadBoolField(pd, _mapBoolFields, i);
                    if (current && !_lastMapBoolValues[i] && connected)
                        SilksongCoopPlugin.Instance?.InventorySync.OnLocalItemDiscovered(mapNames[i], ItemCategory.Ability);
                    _lastMapBoolValues[i] = current;
                }
            }

            if (_lastMetBoolValues != null && metNames != null)
            {
                for (int i = 0; i < _lastMetBoolValues.Length && i < metNames.Length; i++)
                {
                    bool current = ReadBoolField(pd, _metBoolFields, i);
                    if (current && !_lastMetBoolValues[i] && connected)
                        SilksongCoopPlugin.Instance?.InventorySync.OnLocalItemDiscovered(metNames[i], ItemCategory.Dialogue);
                    _lastMetBoolValues[i] = current;
                }
            }

            if (_lastAbilityBoolValues != null && abilityNames != null)
            {
                for (int i = 0; i < _lastAbilityBoolValues.Length && i < abilityNames.Length; i++)
                {
                    bool current = ReadBoolField(pd, _abilityBoolFields, i);
                    if (current && !_lastAbilityBoolValues[i] && connected)
                        SilksongCoopPlugin.Instance?.InventorySync.OnLocalItemDiscovered(abilityNames[i], ItemCategory.Ability);
                    _lastAbilityBoolValues[i] = current;
                }
            }

            if (_lastKeyItemBoolValues != null && keyItemNames != null)
            {
                for (int i = 0; i < _lastKeyItemBoolValues.Length && i < keyItemNames.Length; i++)
                {
                    bool current = ReadBoolField(pd, _keyItemBoolFields, i);
                    if (current && !_lastKeyItemBoolValues[i] && connected)
                        SilksongCoopPlugin.Instance?.InventorySync.OnLocalItemDiscovered(keyItemNames[i], ItemCategory.KeyItem);
                    _lastKeyItemBoolValues[i] = current;
                }
            }
        }

        private static FieldInfo?[] BuildBoolFields(string[] names)
        {
            var fields = new FieldInfo?[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                fields[i] = typeof(PlayerData).GetField(names[i], BindingFlags.Public | BindingFlags.Instance);
            }
            return fields;
        }

        private static bool ReadBoolField(PlayerData pd, FieldInfo?[]? fields, int index)
        {
            if (fields == null || index < 0 || index >= fields.Length) return false;
            var field = fields[index];
            if (field == null) return false;
            try
            {
                return field.GetValue(pd) is true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Unlocks a tool that came from a partner. The game's upgrade tools carry a
        /// <c>getReplaces</c> side effect (ReplaceToolEquips + Lock) that rewrites the local
        /// crest slots / extra tool equips. Each player keeps their own equipped loadout, so the
        /// local loadout is snapshotted (reflection: the check harness has no ToolCrestsData
        /// shim) and restored right after the unlock.
        /// </summary>
        private static void UnlockToolKeepingOwnLoadout(ToolItem tool)
        {
            if (tool == null) return;
            object? pd = PlayerData.instance;
            object? toolEquips = null;
            object? extraEquips = null;
            string crestId = string.Empty;
            object? crestSaved = null;
            bool hasCrest = false;
            var extraSaved = new List<KeyValuePair<string, object?>>();
            try
            {
                if (pd != null)
                {
                    var pdType = pd.GetType();
                    toolEquips = pdType.GetField("ToolEquips")?.GetValue(pd);
                    extraEquips = pdType.GetField("ExtraToolEquips")?.GetValue(pd);
                    crestId = pdType.GetField("CurrentCrestID")?.GetValue(pd) as string ?? string.Empty;
                    if (toolEquips != null && !string.IsNullOrEmpty(crestId))
                    {
                        var getData = FindMethod(toolEquips.GetType(), "GetData", 1, typeof(string));
                        if (getData != null)
                        {
                            crestSaved = getData.Invoke(toolEquips, new object[] { crestId });
                            hasCrest = true;
                        }
                    }
                    if (extraEquips != null)
                    {
                        var getNames = FindMethod(extraEquips.GetType(), "GetValidNames", 0, null);
                        var getData = FindMethod(extraEquips.GetType(), "GetData", 1, typeof(string));
                        if (getNames != null && getData != null)
                        {
                            var names = getNames.Invoke(extraEquips, null) as System.Collections.IEnumerable;
                            if (names != null)
                            {
                                foreach (object? nameObj in names)
                                {
                                    if (nameObj is string name)
                                        extraSaved.Add(new KeyValuePair<string, object?>(name, getData.Invoke(extraEquips, new object[] { name })));
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // snapshot failure must never block the unlock itself
            }

            tool.Unlock(null, ToolItem.PopupFlags.None);

            try
            {
                if (hasCrest && toolEquips != null && crestSaved != null)
                {
                    var setData = FindMethod(toolEquips.GetType(), "SetData", 2, typeof(string));
                    setData?.Invoke(toolEquips, new object?[] { crestId, crestSaved });
                }
                if (extraEquips != null && extraSaved.Count > 0)
                {
                    var setData = FindMethod(extraEquips.GetType(), "SetData", 2, typeof(string));
                    if (setData != null)
                    {
                        for (int i = 0; i < extraSaved.Count; i++)
                            setData.Invoke(extraEquips, new object?[] { extraSaved[i].Key, extraSaved[i].Value });
                    }
                }
            }
            catch
            {
                // restore failure leaves the game's normal unlock result in place
            }
        }

        private static MethodInfo? FindMethod(Type type, string name, int parameterCount, Type? firstParameterType)
        {
            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < methods.Length; i++)
            {
                var method = methods[i];
                if (!string.Equals(method.Name, name, StringComparison.Ordinal)) continue;
                var parameters = method.GetParameters();
                if (parameters.Length != parameterCount) continue;
                if (firstParameterType != null && parameters[0].ParameterType != firstParameterType) continue;
                return method;
            }
            return null;
        }

        public void ApplyRemoteItemUnlock(string itemId, ItemCategory category)
            => TryApplyRemoteItemUnlock(itemId, category);

        public bool TryApplyRemoteItemUnlock(string itemId, ItemCategory category)
            => ApplyRemoteItemUnlockWithResult(itemId, category) != UnlockResult.Retry;

        public UnlockResult ApplyRemoteItemUnlockWithResult(string itemId, ItemCategory category)
        {
            if (string.IsNullOrEmpty(itemId))
            {
                SilksongCoopPlugin.LogWarn("[InventoryCoordinator] ApplyRemoteItemUnlock called with null or empty itemId");
                return UnlockResult.Rejected;
            }

            try
            {
                using (RemoteApplyScope.Begin())
                {
                    var playerData = PlayerData.instance;
                    if (playerData == null)
                    {
                        SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Cannot apply remote item unlock: PlayerData.instance is null");
                        return UnlockResult.Retry;
                    }

                    var fragmentResult = ApplyFragmentProgress(playerData, itemId, category);
                    if (fragmentResult.HasValue) return fragmentResult.Value;
                    bool catalogReady = ToolItemManager.Instance != null;

                    switch (category)
                    {
                        case ItemCategory.Crest:
                            if (!catalogReady) return UnlockResult.Retry;
                            var crest = ToolItemManager.GetCrestByName(itemId);
                            if (crest == null) return UnlockResult.Rejected;
                            var localCrest = playerData.CurrentCrestID;
                            try { crest.Unlock(); }
                            finally
                            {
                                if (playerData.CurrentCrestID != localCrest)
                                    ToolItemManager.SetEquippedCrest(localCrest);
                            }
                            break;

                        case ItemCategory.Tool:
                            if (!catalogReady) return UnlockResult.Retry;
                            var tool = ToolItemManager.GetToolByName(itemId);
                            if (tool == null) return UnlockResult.Rejected;
                            UnlockToolKeepingOwnLoadout(tool);
                            break;

                        case ItemCategory.Ability:
                        case ItemCategory.KeyItem:
                            // Map flags (Has*Map) travel as Ability; they are never a tool.
                            if (SharedSaveBoolPolicy.IsMapBool(itemId))
                            {
                                playerData.SetBool(itemId, true);
                                break;
                            }
                            var toolSkill = catalogReady ? ToolItemManager.GetToolByName(itemId) : null;
                            if (toolSkill != null)
                                UnlockToolKeepingOwnLoadout(toolSkill);
                            else if (Hooks.InventoryHooks.IsAllowedSaveBool(itemId, category))
                                playerData.SetBool(itemId, true);
                            else
                                return catalogReady ? UnlockResult.Rejected : UnlockResult.Retry;
                            break;

                        case ItemCategory.Dialogue:
                            if (!SilksongCoop.Core.Progression.SharedDialogueFlagPolicy.IsAllowed(itemId)) return UnlockResult.Rejected;
                            playerData.SetBool(itemId, true);
                            break;

                        default:
                            return UnlockResult.Rejected;
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[InventoryCoordinator] Failed applying remote item unlock for {itemId} ({category}): {ex.Message}");
                return UnlockResult.Retry;
            }
            return UnlockResult.Applied;
        }

        public void ProcessRemoteUnlock(NetworkPeerId peer, ItemUnlockPacket packet)
        {
            var key = (peer, packet.TransactionId);
            if (_inventoryRetryIds.Contains(key)) return;
            if (_inventorySync is InventorySyncService concrete)
            {
                if (concrete.TryHandleItemUnlockPacket(peer, packet)) return;
            }
            else
            {
                _inventorySync.HandleItemUnlockPacket(peer, packet);
                return;
            }

            if (_inventoryRetries.Count >= 4096)
            {
                SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Inventory retry queue exhausted; disconnecting before losing progression.");
                SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                return;
            }
            _inventoryRetryIds.Add(key);
            _inventoryRetries.Enqueue((peer, packet, Time.realtimeSinceStartup + 30f));
        }

        /// <summary>
        /// Reproduces a partner's shop purchase locally: applies the PlayerData bool/int flags,
        /// extra flags, unlocks/grants the saved item and consumes the upgrade-from item. Runs under
        /// <see cref="RemoteApplyScope"/> so the setter hooks on this side ignore the writes.
        /// Flags are always applied; a missing or already-owned item is logged and skipped.
        /// </summary>
        public void ProcessRemoteShopPurchase(NetworkPeerId peer, ShopPurchasePacket packet)
        {
            try
            {
                if (packet.TransactionId != Guid.Empty && _appliedShopTransactions.Contains(packet.TransactionId))
                {
                    SilksongCoopPlugin.LogInfo($"[ShopSync] Duplicate shop purchase {packet.TransactionId} ignored");
                    return;
                }

                using (RemoteApplyScope.Begin())
                {
                    var playerData = PlayerData.instance;
                    if (playerData == null)
                    {
                        SilksongCoopPlugin.LogWarn("[ShopSync] Cannot apply remote shop purchase: PlayerData.instance is null");
                        return;
                    }

                    int appliedBools = 0;
                    int appliedInts = 0;

                    // Bool flags (playerDataBoolName, extra bools): names were validated by the sender and the validator.
                    if (packet.BoolNames != null)
                    {
                        for (int i = 0; i < packet.BoolNames.Length && i < ShopPurchaseLimits.MaxFlags; i++)
                        {
                            string name = packet.BoolNames[i];
                            if (string.IsNullOrEmpty(name)) continue;
                            bool value = packet.BoolValues != null && i < packet.BoolValues.Length && packet.BoolValues[i];
                            try { playerData.SetBool(name, value); appliedBools++; }
                            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[ShopSync] SetBool({name}) failed: {ex.Message}"); }
                        }
                    }

                    // Int flags (playerDataIntName sub-item, extra int operations).
                    if (packet.IntNames != null)
                    {
                        for (int i = 0; i < packet.IntNames.Length && i < ShopPurchaseLimits.MaxInts; i++)
                        {
                            string name = packet.IntNames[i];
                            if (string.IsNullOrEmpty(name)) continue;
                            int value = packet.IntValues != null && i < packet.IntValues.Length ? packet.IntValues[i] : 0;
                            if (TrySetPlayerDataInt(playerData, name, value))
                            {
                                appliedInts++;
                            }
                            else
                            {
                                SilksongCoopPlugin.LogWarn($"[ShopSync] SetInt({name}) skipped: field not found or unsupported type");
                            }
                        }
                    }

                    // Saved item: tool or collectable.
                    bool itemApplied = false;
                    string appliedItem = string.Empty;
                    var kind = (ShopPurchaseItemKind)packet.ItemKind;
                    switch (kind)
                    {
                        case ShopPurchaseItemKind.Tool:
                            if (!string.IsNullOrEmpty(packet.ItemName) && ToolItemManager.Instance != null)
                            {
                                var tool = ToolItemManager.GetToolByName(packet.ItemName);
                                if (tool != null)
                                {
                                    // Same as the remote ItemUnlock path: Unlock() on an upgrade tool
                                    // calls ReplaceToolEquips + Lock on the old one, which would rewrite
                                    // the receiver's loadout/crest. Keep the local loadout intact.
                                    UnlockToolKeepingOwnLoadout(tool);
                                    appliedItem = packet.ItemName;
                                    itemApplied = true;
                                }
                                else
                                {
                                    SilksongCoopPlugin.LogWarn($"[ShopSync] Tool '{packet.ItemName}' not found; skipped (flags still applied).");
                                }
                            }
                            break;

                        case ShopPurchaseItemKind.Collectable:
                            if (!string.IsNullOrEmpty(packet.ItemName))
                            {
                                try
                                {
                                    var collectable = CollectableItemManager.GetItemByName(packet.ItemName);
                                    if (collectable != null)
                                    {
                                        // CollectableItem.Get is internally guarded by IsAtMax, so it
                                        // works for both unique relics (no-op when already owned) and
                                        // stackable collectables. Duplicate packets are filtered by the
                                        // transaction id above.
                                        collectable.Get(showPopup: false);
                                        appliedItem = packet.ItemName;
                                        itemApplied = true;
                                    }
                                    else
                                    {
                                        SilksongCoopPlugin.LogWarn($"[ShopSync] Collectable '{packet.ItemName}' not found; skipped (flags still applied).");
                                    }
                                }
                                catch (Exception ex)
                                {
                                    SilksongCoopPlugin.LogWarn($"[ShopSync] Collectable '{packet.ItemName}' apply failed: {ex.Message}");
                                }
                            }
                            break;
                    }

                    // Upgrade-from item (e.g. a lower-tier tool the purchase replaced): consume the partner's copy.
                    if (!string.IsNullOrEmpty(packet.UpgradeFromName))
                    {
                        try
                        {
                            var source = CollectableItemManager.GetItemByName(packet.UpgradeFromName);
                            if (source != null && source.CollectedAmount > 0)
                                source.Consume(source.CollectedAmount, showCounter: false);
                            else if (source == null)
                                SilksongCoopPlugin.LogWarn($"[ShopSync] Upgrade-from item '{packet.UpgradeFromName}' not found; skipped.");
                        }
                        catch (Exception ex)
                        {
                            SilksongCoopPlugin.LogWarn($"[ShopSync] Upgrade-from item '{packet.UpgradeFromName}' apply failed: {ex.Message}");
                        }
                    }

                    // Only remember the transaction when something was actually applied: a
                    // failed apply (item catalog not ready, missing item) must stay retryable
                    // if the sender re-sends the same packet.
                    if (appliedBools > 0 || appliedInts > 0 || itemApplied)
                        RememberShopTransaction(packet.TransactionId);
                    SilksongCoopPlugin.LogInfo($"[ShopSync] Applied purchase from {peer.Value}: {appliedBools} bool(s), {appliedInts} int(s), item {(itemApplied ? appliedItem : "-")}");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ShopSync] Failed applying remote shop purchase from {peer.Value}: {ex.Message}");
            }
        }

        /// <summary>
        /// Writes an int PlayerData field. PlayerData.SetInt stores a boxed int with
        /// FieldInfo.SetValue, which throws for enum-typed fields (e.g. shop paint colours
        /// backed by BellhomePaintColours); those are written with the real enum type.
        /// </summary>
        private static bool TrySetPlayerDataInt(PlayerData playerData, string name, int value)
        {
            try
            {
                playerData.SetInt(name, value);
                return true;
            }
            catch (Exception)
            {
                try
                {
                    var field = playerData.GetType().GetField(name,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (field == null) return false;
                    Type targetType = field.FieldType;
                    Type? underlying = Nullable.GetUnderlyingType(targetType);
                    if (underlying != null) targetType = underlying;
                    if (!targetType.IsEnum) return false;
                    field.SetValue(playerData, Enum.ToObject(targetType, value));
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private void RememberShopTransaction(Guid transactionId)
        {
            if (transactionId == Guid.Empty) return;
            if (!_appliedShopTransactions.Add(transactionId)) return;
            _appliedShopTransactionOrder.Enqueue(transactionId);
            while (_appliedShopTransactionOrder.Count > MaxRememberedShopTransactions)
            {
                var oldest = _appliedShopTransactionOrder.Dequeue();
                _appliedShopTransactions.Remove(oldest);
            }
        }

        private static bool ContainsPeer(IReadOnlyList<NetworkPeerId>? peers, NetworkPeerId peer)
        {
            if (peers == null) return false;
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] == peer) return true;
            }
            return false;
        }

        private void PumpInventoryRetries()
        {
            int budget = Math.Min(32, _inventoryRetries.Count);
            while (budget-- > 0)
            {
                var item = _inventoryRetries.Dequeue();
                var session = _sessionService.SessionState;
                if (session == null || !ContainsPeer(session.RemotePeerIds, item.Peer) ||
                    (_inventorySync is InventorySyncService concrete && concrete.TryHandleItemUnlockPacket(item.Peer, item.Packet)))
                {
                    _inventoryRetryIds.Remove((item.Peer, item.Packet.TransactionId));
                    continue;
                }
                if (Time.realtimeSinceStartup >= item.Deadline)
                {
                    SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Inventory apply failed for 30 seconds; reconnect after the game is ready.");
                    ClearInventoryRetries();
                    SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                    return;
                }
                _inventoryRetries.Enqueue(item);
            }
        }

        public void EnqueueCurrencyReceipt(NetworkPeerId peer, Guid transactionId)
        {
            if (_pendingCurrencyReceiptIds.Contains((peer, transactionId))) return;
            if (_pendingCurrencyReceipts.Count >= MaxPendingCurrencyReceipts)
            {
                FailReceiptDelivery(peer);
                return;
            }
            _pendingCurrencyReceiptIds.Add((peer, transactionId));
            _pendingCurrencyReceipts.Enqueue((peer, transactionId, Time.realtimeSinceStartup + 30f));
        }

        private void PumpCurrencyReceipts()
        {
            int budget = Math.Min(32, _pendingCurrencyReceipts.Count);
            var transport = _transportProvider();
            var session = _sessionService.SessionState;
            while (budget-- > 0 && _pendingCurrencyReceipts.Count > 0)
            {
                var item = _pendingCurrencyReceipts.Dequeue();
                _pendingCurrencyReceiptIds.Remove((item.Peer, item.TransactionId));
                if (session?.IsConnected != true ||
                    !ContainsPeer(session.RemotePeerIds, item.Peer))
                {
                    continue;
                }
                if (transport != null && PacketSender.SendTo(transport, item.Peer, new CurrencyReceiptPacket
                {
                    Header = new PacketHeader(PacketType.CurrencyReceipt, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                    TransactionId = item.TransactionId
                }, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, PacketHeader.HeaderSize + 16, _diagnosticsProvider()))
                {
                    continue;
                }
                if (Time.realtimeSinceStartup < item.Deadline)
                {
                    _pendingCurrencyReceiptIds.Add((item.Peer, item.TransactionId));
                    _pendingCurrencyReceipts.Enqueue(item);
                }
                else
                {
                    FailReceiptDelivery(item.Peer);
                    return;
                }
            }
        }

        private void FailReceiptDelivery(NetworkPeerId peer)
        {
            SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Currency receipt delivery failed; reconnecting allows the unconfirmed transaction to replay.");
            if (_transportProvider() is Networking.SteamP2PTransport steam) steam.FailReliablePeer(peer);
            else _sessionService.Disconnect(DisconnectReason.ConnectionFailed);
        }

        public void ClearInventoryRetries()
        {
            _inventoryRetries.Clear();
            _inventoryRetryIds.Clear();
            _pendingCurrencyReceipts.Clear();
            _pendingCurrencyReceiptIds.Clear();
        }

        internal void RemovePeer(NetworkPeerId peer)
        {
            _fragmentPeers.Remove(peer);
            for (int remaining = _pendingCurrencyReceipts.Count; remaining > 0; remaining--)
            {
                var item = _pendingCurrencyReceipts.Dequeue();
                if (item.Peer == peer) _pendingCurrencyReceiptIds.Remove((peer, item.TransactionId));
                else _pendingCurrencyReceipts.Enqueue(item);
            }
        }

        public void BroadcastCollectableStack(string itemName, int amount)
        {
            if (RemoteApplyScope.IsActive) return;
            var transport = _transportProvider();
            if (transport == null || _sessionService.SessionState?.IsConnected != true) return;
            if (string.IsNullOrEmpty(itemName) || itemName.Length > 64) return;

            int safe = Math.Max(0, Math.Min(1_000_000, amount));
            var packet = new CollectableStackSyncPacket
            {
                Header = new PacketHeader(PacketType.CollectableStackSync, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                Entries = new[] { new CollectableStackEntry { ItemName = itemName, Amount = safe } },
                Count = 1
            };
            if (!PacketValidator.ValidateCollectableStackSync(packet)) return;
            PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, 1024, _diagnosticsProvider());
        }

        public void ProcessRemoteCollectableStack(CollectableStackSyncPacket packet)
        {
            try
            {
                var pd = PlayerData.instance;
                if (pd?.Collectables == null || packet.Entries == null) return;

                int count = Math.Min(packet.Count, packet.Entries.Length);
                using (RemoteApplyScope.Begin())
                {
                    for (int i = 0; i < count; i++)
                    {
                        var e = packet.Entries[i];
                        if (string.IsNullOrEmpty(e.ItemName)) continue;
                        int value = Math.Max(0, Math.Min(1_000_000, e.Amount));
                        // Namespaced entries ("@relic:Name", "@materium:Name", "@journal:Name", ...)
                        // carry the item containers that do not live in PlayerData.Collectables.
                        if (TryApplyNamespacedItemEntry(pd, e.ItemName, value)) continue;
                        var data = pd.Collectables.GetData(e.ItemName);
                        if (data.Amount == value) continue;
                        data.Amount = value;
                        pd.Collectables.SetData(e.ItemName, data);
                    }
                }

                try { CollectableItemManager.IncrementVersion(); }
                catch { }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Collectable stack apply failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Applies a namespaced CollectableStackSync entry to its item container (Relics,
        /// MateriumCollected, EnemyJournalKillData, MementosDeposited, ReelbugsDeposited or an
        /// item-bound PlayerData int). Returns false when the key is an ordinary collectable
        /// name so the caller handles it as a stack. Called under RemoteApplyScope, so the
        /// local container hooks do not echo the applied value back.
        /// </summary>
        private static bool TryApplyNamespacedItemEntry(PlayerData pd, string key, int value)
        {
            const string relicPrefix = Hooks.CollectableContainerHooks.RelicPrefix;
            const string materiumPrefix = Hooks.CollectableContainerHooks.MateriumPrefix;
            const string mementoPrefix = Hooks.CollectableContainerHooks.MementoPrefix;
            const string reelbugPrefix = Hooks.CollectableContainerHooks.ReelbugPrefix;
            const string journalPrefix = Hooks.CollectableContainerHooks.JournalPrefix;
            const string pdIntPrefix = Hooks.CollectableContainerHooks.PdIntPrefix;

            if (key.StartsWith(relicPrefix, StringComparison.Ordinal))
            {
                string name = key.Substring(relicPrefix.Length);
                var relics = pd.Relics;
                if (name.Length == 0 || relics == null) return true;
                var data = relics.GetData(name);
                bool collected = (value & 1) != 0;
                bool deposited = (value & 2) != 0;
                bool seen = (value & 4) != 0;
                if (data.IsCollected == collected && data.IsDeposited == deposited &&
                    data.HasSeenInRelicBoard == seen) return true;
                data.IsCollected = collected;
                data.IsDeposited = deposited;
                data.HasSeenInRelicBoard = seen;
                relics.SetData(name, data);
                return true;
            }

            if (key.StartsWith(materiumPrefix, StringComparison.Ordinal))
            {
                string name = key.Substring(materiumPrefix.Length);
                var materium = pd.MateriumCollected;
                if (name.Length == 0 || materium == null) return true;
                var data = materium.GetData(name);
                bool collected = (value & 1) != 0;
                bool seen = (value & 2) != 0;
                if (data.IsCollected == collected && data.HasSeenInRelicBoard == seen) return true;
                data.IsCollected = collected;
                data.HasSeenInRelicBoard = seen;
                materium.SetData(name, data);
                return true;
            }

            if (key.StartsWith(mementoPrefix, StringComparison.Ordinal) ||
                key.StartsWith(reelbugPrefix, StringComparison.Ordinal))
            {
                bool isMemento = key.StartsWith(mementoPrefix, StringComparison.Ordinal);
                string name = key.Substring((isMemento ? mementoPrefix : reelbugPrefix).Length);
                var board = isMemento ? pd.MementosDeposited : pd.ReelbugsDeposited;
                if (name.Length == 0 || board == null) return true;
                var data = board.GetData(name);
                bool deposited = (value & 1) != 0;
                bool seen = (value & 2) != 0;
                if (data.IsDeposited == deposited && data.HasSeenInRelicBoard == seen) return true;
                data.IsDeposited = deposited;
                data.HasSeenInRelicBoard = seen;
                board.SetData(name, data);
                return true;
            }

            if (key.StartsWith(journalPrefix, StringComparison.Ordinal))
            {
                string name = key.Substring(journalPrefix.Length);
                var journal = pd.EnemyJournalKillData;
                if (name.Length == 0 || journal?.Dictionary == null) return true;
                var data = journal.GetKillData(name);
                // Journal kills only grow: max() keeps the larger count if both peers fought
                // the same enemy and an older absolute value arrives late.
                if (value > data.Kills)
                {
                    data.Kills = value;
                    journal.RecordKillData(name, data);
                }
                return true;
            }

            if (key.StartsWith(pdIntPrefix, StringComparison.Ordinal))
            {
                string name = key.Substring(pdIntPrefix.Length);
                if (name.Length == 0) return true;
                bool allowed = false;
                foreach (string synced in Hooks.CollectableContainerHooks.SyncedPlayerDataInts)
                    if (string.Equals(synced, name, StringComparison.Ordinal)) { allowed = true; break; }
                if (!allowed) return true;
                var field = typeof(PlayerData).GetField(name, BindingFlags.Public | BindingFlags.Instance);
                if (field == null || field.FieldType != typeof(int)) return true;
                if (field.GetValue(pd) is int current && current == value) return true;
                field.SetValue(pd, value);
                return true;
            }

            // Any other "@..." key belongs to a namespace this version does not know yet:
            // consume it instead of writing a bogus row into PlayerData.Collectables.
            if (key[0] == '@') return true;
            return false;
        }

        public bool BroadcastInitialInventory(NetworkPeerId targetPeer)
        {
            try
            {
                var pd = PlayerData.instance;
                var transport = _transportProvider();
                if (pd == null || transport == null) return false;
                bool catalogReady = ToolItemManager.Instance != null;

                // Collect local items to unlock
                var itemsToBroadcast = new List<(string Name, ItemCategory Category)>();

                // 1. Shared ability bools
                foreach (var boolName in Hooks.InventoryHooks.GetValidatedAbilityBools())
                {
                    if (pd.GetBool(boolName))
                    {
                        itemsToBroadcast.Add((boolName, ItemCategory.Ability));
                    }
                }

                // 1b. Map bools (Has*Map) - sent as Ability so they pass the save-bool policy
                foreach (var mapName in SharedSaveBoolPolicy.MapBools)
                {
                    if (!string.IsNullOrEmpty(mapName) && pd.GetBool(mapName))
                    {
                        itemsToBroadcast.Add((mapName, ItemCategory.Ability));
                    }
                }

                // 1c. Dialogue met-flags
                foreach (var metName in SharedDialogueFlagPolicy.MetBools)
                {
                    if (!string.IsNullOrEmpty(metName) && pd.GetBool(metName))
                    {
                        itemsToBroadcast.Add((metName, ItemCategory.Dialogue));
                    }
                }

                // 2. Unlocked tools
                if (catalogReady)
                {
                    try
                    {
                        var unlocked = ToolItemManager.GetUnlockedTools();
                        if (unlocked != null)
                        {
                            foreach (var tool in unlocked)
                            {
                                if (tool != null && !string.IsNullOrEmpty(tool.name))
                                {
                                    itemsToBroadcast.Add((tool.name, ItemCategory.Tool));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed enumerating unlocked tools: {ex.Message}");
                        return false;
                    }

                    // 3. All unlocked crests & Current crest
                    try
                    {
                        var allCrests = ToolItemManager.GetAllCrests();
                        if (allCrests != null)
                        {
                            foreach (var crest in allCrests)
                            {
                                if (crest != null && crest.IsUnlocked && !string.IsNullOrEmpty(crest.name))
                                {
                                    itemsToBroadcast.Add((crest.name, ItemCategory.Crest));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed enumerating unlocked crests: {ex.Message}");
                        return false;
                    }
                }

                if (!string.IsNullOrEmpty(pd.CurrentCrestID))
                {
                    itemsToBroadcast.Add((pd.CurrentCrestID, ItemCategory.Crest));
                }

                // 4. Key item bools (keys)
                foreach (var boolName in SilksongCoop.Mod.Hooks.InventoryHooks.AllowedKeyItemBools)
                {
                    if (pd.GetBool(boolName))
                    {
                        itemsToBroadcast.Add((boolName, ItemCategory.KeyItem));
                    }
                }

                int keyItemsSent = 0;
                int itemsSent = 0;
                foreach (var item in itemsToBroadcast)
                {
                    if (_inventorySync.HasPeerReceivedItem(targetPeer, item.Name)) continue;

                    var transaction = (_inventorySync as InventorySyncService)?.GetOrCreateSnapshotTransaction(item.Name, item.Category);
                    if (!TrySendKnownItem(transport, targetPeer, item.Name, item.Category, transaction)) return false;
                    itemsSent++;
                    if (item.Category == ItemCategory.KeyItem) keyItemsSent++;
                }

                if (itemsSent > 0)
                {
                    if (keyItemsSent > 0) SyncDiagnostics.InitialKeyItemsSent += keyItemsSent;
                    SyncDiagnostics.InitialItemsSent += itemsSent;
                    string snapshotMessage = keyItemsSent > 0
                        ? $"[Inventory] initial snapshot for peer {targetPeer.Value}: {itemsSent} item(s) ({keyItemsSent} key)"
                        : $"[Inventory] initial snapshot for peer {targetPeer.Value}: {itemsSent} item(s)";
                    SyncDiagnostics.Note(snapshotMessage);
                    SilksongCoopPlugin.LogInfo(snapshotMessage);
                }

                if (!TrySendMapProgressSnapshot(transport, targetPeer, pd)) return false;
                if (!TrySendBossProgressSnapshot(transport, targetPeer, pd)) return false;
                if (!TrySendWorldUnlockSnapshot(transport, targetPeer, pd)) return false;
                if (!TrySendCollectableStacks(transport, targetPeer, pd)) return false;
                if (!TrySendFragmentProgress(transport, targetPeer, pd)) return false;
                _fragmentPeers[targetPeer] = _fragmentRevision;
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed broadcasting initial inventory: {ex.Message}");
                return false;
            }
        }

        // ---- Silhouette map state (scenesMapped / mapAllRooms) ----

        private static bool TryReadMapState(PlayerData pd, out bool allRooms, out HashSet<string> mapped)
        {
            allRooms = false;
            mapped = new HashSet<string>(StringComparer.Ordinal);
            if (MapAllRoomsField == null && ScenesMappedField == null) return false;
            try
            {
                if (MapAllRoomsField != null && MapAllRoomsField.GetValue(pd) is bool all) allRooms = all;
                if (ScenesMappedField != null)
                {
                    if (ScenesMappedField.GetValue(pd) is HashSet<string> scenes)
                    {
                        foreach (var scene in scenes)
                        {
                            if (string.IsNullOrEmpty(scene) || scene.Length > MapProgressPacket.MaxSceneNameLength) continue;
                            mapped.Add(scene);
                        }
                    }
                    else if (MapAllRoomsField == null) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TrySendMapProgressSnapshot(INetworkTransport transport, NetworkPeerId targetPeer, PlayerData pd)
        {
            if (!TryReadMapState(pd, out bool allRooms, out var mapped)) return true;
            var scenes = new List<string>(mapped);
            scenes.Sort(StringComparer.Ordinal);
            if (!SendMapProgressToPeer(transport, targetPeer, allRooms, scenes, sendEmptyPacket: true))
                return false;
            _knownMapAllRooms = allRooms;
            _knownMappedScenes = new HashSet<string>(scenes, StringComparer.Ordinal);
            _mapProgressSeeded = true;
            if (scenes.Count > 0 || allRooms)
                SilksongCoopPlugin.LogInfo($"[MapProgress] Initial map snapshot for peer {targetPeer.Value}: {scenes.Count} room(s), allRooms={allRooms}");
            return true;
        }

        private bool SendMapProgressToPeer(INetworkTransport transport, NetworkPeerId peer, bool allRooms,
            List<string> scenes, bool sendEmptyPacket)
        {
            var chunk = new List<string>(MapProgressPacket.MaxScenes);
            int size = MapProgressPacket.EncodedOverhead;
            bool sentAny = false;

            for (int i = 0; i < scenes.Count; i++)
            {
                string scene = scenes[i];
                int entrySize = MapProgressPacket.GetSceneEncodedSize(scene);
                if (entrySize > MapProgressPacket.MaxEncodedBytes - MapProgressPacket.EncodedOverhead) continue;
                if (chunk.Count >= MapProgressPacket.MaxScenes ||
                    size + entrySize > MapProgressPacket.MaxEncodedBytes)
                {
                    if (!SendMapChunk(transport, peer, allRooms, chunk)) return false;
                    sentAny = true;
                    chunk.Clear();
                    size = MapProgressPacket.EncodedOverhead;
                }
                chunk.Add(scene);
                size += entrySize;
            }

            if (chunk.Count > 0 || (!sentAny && sendEmptyPacket))
            {
                if (!SendMapChunk(transport, peer, allRooms, chunk)) return false;
            }
            return true;
        }

        private bool SendMapChunk(INetworkTransport transport, NetworkPeerId peer, bool allRooms, List<string> chunk)
        {
            var packet = new MapProgressPacket
            {
                Header = new PacketHeader(PacketType.MapProgress, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                Flags = allRooms ? MapProgressPacket.FlagAllRooms : (byte)0,
                Count = chunk.Count,
                Scenes = chunk.ToArray()
            };
            if (!PacketValidator.ValidateMapProgress(packet)) return false;
            bool sent = PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                NetworkChannels.Currency, MapProgressPacket.MaxEncodedBytes, _diagnosticsProvider());
            if (sent) SyncDiagnostics.MapProgressSent++;
            return sent;
        }

        private bool SendMapProgressToAllPeers(INetworkTransport transport, bool allRooms, List<string> scenes, bool sendEmptyPacket)
        {
            var session = _sessionService.SessionState;
            if (session == null) return false;
            bool any = false;
            bool all = true;
            var peers = session.RemotePeerIds;
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    any = true;
                    all &= SendMapProgressToPeer(transport, peers[i], allRooms, scenes, sendEmptyPacket);
                }
            }
            else if (session.RemotePeerId is NetworkPeerId single)
            {
                any = true;
                all &= SendMapProgressToPeer(transport, single, allRooms, scenes, sendEmptyPacket);
            }
            return any && all;
        }

        /// <summary>
        /// Applies the host's map reveal state (mapAllRooms and scenesMapped rooms). The
        /// Has*Map zone flags alone do not draw rooms on the map screen.
        /// </summary>
        public void ProcessRemoteMapProgress(MapProgressPacket packet)
        {
            if ((packet.Flags & ~MapProgressPacket.AllFlags) != 0) return;
            var pd = PlayerData.instance;
            if (pd == null) return;

            bool allRooms = (packet.Flags & MapProgressPacket.FlagAllRooms) != 0;
            bool changed = false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    if (allRooms && MapAllRoomsField != null && MapAllRoomsField.GetValue(pd) is bool currentAll && !currentAll)
                    {
                        MapAllRoomsField.SetValue(pd, true);
                        changed = true;
                    }
                    if (packet.Count > 0 && packet.Scenes != null &&
                        ScenesMappedField?.GetValue(pd) is HashSet<string> mapped)
                    {
                        int count = Math.Min(packet.Count, packet.Scenes.Length);
                        for (int i = 0; i < count; i++)
                        {
                            string? scene = packet.Scenes[i];
                            if (string.IsNullOrEmpty(scene) || scene!.Length > MapProgressPacket.MaxSceneNameLength) continue;
                            if (mapped.Add(scene)) changed = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[MapProgress] Failed applying remote map progress: {ex.Message}");
                return;
            }

            // Keep the local known snapshot in sync so the poll does not echo the received
            // values back to the partner.
            if (_mapProgressSeeded)
            {
                if (allRooms) _knownMapAllRooms = true;
                if (_knownMappedScenes != null && packet.Count > 0 && packet.Scenes != null)
                {
                    int count = Math.Min(packet.Count, packet.Scenes.Length);
                    for (int i = 0; i < count; i++)
                        if (!string.IsNullOrEmpty(packet.Scenes[i])) _knownMappedScenes.Add(packet.Scenes[i]);
                }
            }
            if (changed)
            {
                SyncDiagnostics.MapProgressApplied++;
                // Mark the map dirty like the game does when rooms are added, and refresh the
                // map screen if it is currently open: otherwise rooms received from the host
                // only appeared after the map was reopened.
                try
                {
                    using (RemoteApplyScope.Begin())
                    {
                        pd.mapUpdateQueued = true;
                        var gm = GameManager.instance;
                        if (gm != null && gm.gameMap != null && pd.isInventoryOpen)
                            gm.UpdateGameMap();
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[MapProgress] Failed refreshing the map screen: {ex.Message}");
                }

                SilksongCoopPlugin.LogInfo($"[MapProgress] Applied remote map progress ({packet.Count} room(s), allRooms={allRooms})");
            }
        }

        private void PollMapProgress()
        {
            if (Time.unscaledTime < _nextMapProgressPollAt) return;
            _nextMapProgressPollAt = Time.unscaledTime + 0.5f;

            if (!PlayerData.HasInstance) return;
            var pd = PlayerData.instance;
            if (pd == null) return;
            if (!TryGetMapState(pd, out bool allRooms, out var mapped)) return;

            if (!_mapProgressSeeded || _knownMappedScenes == null)
            {
                SeedMapProgress(allRooms, mapped);
                return;
            }

            // Iterate the game's own set directly: copying it into a new HashSet every poll
            // allocated on every tick even when disconnected and nothing had to be compared.
            var newScenes = new List<string>();
            if (mapped != null)
            {
                foreach (var scene in mapped)
                {
                    if (string.IsNullOrEmpty(scene) || scene.Length > MapProgressPacket.MaxSceneNameLength) continue;
                    if (!_knownMappedScenes.Contains(scene)) newScenes.Add(scene);
                }
            }
            bool allRoomsAdvanced = allRooms && !_knownMapAllRooms;
            if (newScenes.Count == 0 && !allRoomsAdvanced) return;

            if (_sessionService.SessionState?.IsConnected != true || !IsInventorySharingEnabled)
            {
                foreach (var scene in newScenes) _knownMappedScenes.Add(scene);
                _knownMapAllRooms = allRooms;
                return;
            }

            var transport = _transportProvider();
            if (transport == null) return;
            newScenes.Sort(StringComparer.Ordinal);
            if (!SendMapProgressToAllPeers(transport, allRooms, newScenes, sendEmptyPacket: allRoomsAdvanced))
                return; // retry next poll; scenes are a set so duplicates are idempotent

            foreach (var scene in newScenes) _knownMappedScenes.Add(scene);
            if (allRooms) _knownMapAllRooms = true;
            SilksongCoopPlugin.LogInfo(
                $"[MapProgress] Sent {newScenes.Count} new mapped room(s)" + (allRoomsAdvanced ? " + allRooms" : string.Empty));
        }

        // ---- Прогресс по боссам (флаги победы и шёлковые сердца) ----

        private void ResetBossProgressBaseline()
        {
            _knownDefeatedBosses = null;
            _knownSilkHearts = 0;
            _nextBossProgressPollAt = 0f;
        }

        private FieldInfo?[] EnsureBossDefeatFields()
        {
            var fields = _bossDefeatFields;
            if (fields != null) return fields;

            var names = SharedBossDefeatPolicy.BossDefeatBools;
            fields = BuildBoolFields(names);
            _bossDefeatFields = fields;
            return fields;
        }

        private int FindBossDefeatIndex(string name)
        {
            var names = SharedBossDefeatPolicy.BossDefeatBools;
            for (int i = 0; i < names.Length; i++)
                if (string.Equals(names[i], name, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static int ReadSilkHearts(PlayerData pd)
        {
            if (SilkRegenMaxField == null) return 0;
            try
            {
                return SilkRegenMaxField.GetValue(pd) is int value ? Math.Max(0, value) : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static bool WriteSilkHearts(PlayerData pd, int value)
        {
            if (SilkRegenMaxField == null) return false;
            try
            {
                SilkRegenMaxField.SetValue(pd, Math.Max(0, value));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void WarnMissingBossFieldOnce()
        {
            if (_bossFieldWarningLogged) return;
            _bossFieldWarningLogged = true;
            SilksongCoopPlugin.LogWarn("[BossProgress] PlayerData.silkRegenMax not found; silk heart sync disabled");
        }

        private static List<string> CollectLocalDefeatedBosses(PlayerData pd, FieldInfo?[] fields)
        {
            var names = SharedBossDefeatPolicy.BossDefeatBools;
            var result = new List<string>();
            int count = Math.Min(names.Length, fields.Length);
            for (int i = 0; i < count; i++)
            {
                if (ReadBoolField(pd, fields, i)) result.Add(names[i]);
            }
            return result;
        }

        private bool TrySendBossProgressSnapshot(INetworkTransport transport, NetworkPeerId targetPeer, PlayerData pd)
        {
            var fields = EnsureBossDefeatFields();
            var defeated = CollectLocalDefeatedBosses(pd, fields);
            if (SilkRegenMaxField == null) WarnMissingBossFieldOnce();
            int silkHearts = Math.Min(ReadSilkHearts(pd), PacketValidator.MaxReasonableSilkHearts);

            if (!SendBossProgressToPeer(transport, targetPeer, silkHearts, defeated, sendEmptyPacket: true))
                return false;

            _knownDefeatedBosses = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < defeated.Count; i++)
                _knownDefeatedBosses.Add(defeated[i]);
            _knownSilkHearts = silkHearts;

            if (defeated.Count > 0 || silkHearts > 0)
            {
                SilksongCoopPlugin.LogInfo(
                    $"[BossProgress] Initial boss snapshot for peer {targetPeer.Value}: {defeated.Count} defeated boss(es), silkHearts={silkHearts}");
            }
            return true;
        }

        private bool SendBossProgressToPeer(INetworkTransport transport, NetworkPeerId peer, int silkHearts,
            List<string> entries, bool sendEmptyPacket)
        {
            byte hearts = (byte)Math.Clamp(silkHearts, 0, PacketValidator.MaxReasonableSilkHearts);
            var chunk = new List<string>(BossProgressPacket.MaxEntries);
            int size = BossProgressPacket.EncodedOverhead;
            bool sentAny = false;

            for (int i = 0; i < entries.Count; i++)
            {
                string name = entries[i];
                if (string.IsNullOrEmpty(name) || name.Length > BossProgressPacket.MaxNameLength) continue;
                int entrySize = BossProgressPacket.GetEntryEncodedSize(name);
                if (entrySize > BossProgressPacket.MaxEncodedBytes - BossProgressPacket.EncodedOverhead) continue;
                if (chunk.Count >= BossProgressPacket.MaxEntries ||
                    size + entrySize > BossProgressPacket.MaxEncodedBytes)
                {
                    if (!SendBossProgressChunk(transport, peer, hearts, chunk)) return false;
                    sentAny = true;
                    chunk.Clear();
                    size = BossProgressPacket.EncodedOverhead;
                }
                chunk.Add(name);
                size += entrySize;
            }

            if (chunk.Count > 0 || (!sentAny && sendEmptyPacket))
            {
                if (!SendBossProgressChunk(transport, peer, hearts, chunk)) return false;
            }
            return true;
        }

        private bool SendBossProgressChunk(INetworkTransport transport, NetworkPeerId peer, byte silkHearts,
            List<string> chunk)
        {
            var packet = new BossProgressPacket
            {
                Header = new PacketHeader(PacketType.BossProgress, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                SilkHearts = silkHearts,
                Count = chunk.Count,
                Entries = chunk.ToArray()
            };
            if (!PacketValidator.ValidateBossProgress(packet)) return false;
            bool sent = PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                NetworkChannels.Currency, BossProgressPacket.MaxEncodedBytes, _diagnosticsProvider());
            if (sent) SyncDiagnostics.BossProgressSent++;
            return sent;
        }

        private bool SendBossProgressToAllPeers(INetworkTransport transport, int silkHearts, List<string> entries,
            bool sendEmptyPacket)
        {
            var session = _sessionService.SessionState;
            if (session == null) return false;
            bool any = false;
            bool all = true;
            var peers = session.RemotePeerIds;
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    any = true;
                    all &= SendBossProgressToPeer(transport, peers[i], silkHearts, entries, sendEmptyPacket);
                }
            }
            else if (session.RemotePeerId is NetworkPeerId single)
            {
                any = true;
                all &= SendBossProgressToPeer(transport, single, silkHearts, entries, sendEmptyPacket);
            }
            return any && all;
        }

        /// <summary>
        /// Применяет прогресс по боссам от напарника: флаги победы ставятся только в true
        /// и только из белого списка, число шёлковых сердец объединяется монотонно (max).
        /// Запись идёт под <see cref="RemoteApplyScope"/>, чтобы хуки не отправили эхо назад.
        /// Флаг в PlayerData должен быть установлен до загрузки комнаты босса, иначе FSM
        /// решит, что босс ещё не побеждён.
        /// </summary>
        public void ProcessRemoteBossProgress(BossProgressPacket packet)
        {
            var pd = PlayerData.instance;
            if (pd == null) return;

            var fields = EnsureBossDefeatFields();
            int appliedFlags = 0;
            int appliedSilkHearts = 0;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    if (packet.Entries != null)
                    {
                        int count = Math.Min(Math.Min(packet.Count, packet.Entries.Length), BossProgressPacket.MaxEntries);
                        for (int i = 0; i < count; i++)
                        {
                            string? name = packet.Entries[i];
                            if (string.IsNullOrEmpty(name)) continue;
                            int index = FindBossDefeatIndex(name!);
                            if (index < 0 || index >= fields.Length) continue;
                            var field = fields[index];
                            if (field == null) continue;

                            bool localValue;
                            try { localValue = field.GetValue(pd) is true; }
                            catch { continue; }

                            if (localValue)
                            {
                                // Локально уже побеждён: запоминаем, чтобы опрос не отправил эхо.
                                _knownDefeatedBosses?.Add(name!);
                                continue;
                            }
                            if (!BossProgressMerge.ShouldApplyDefeat(localValue, name)) continue;

                            bool nowSet = false;
                            try
                            {
                                pd.SetBool(name!, true);
                                nowSet = field.GetValue(pd) is true;
                            }
                            catch (Exception ex)
                            {
                                SilksongCoopPlugin.LogWarn($"[BossProgress] SetBool({name}) failed: {ex.Message}");
                            }
                            if (!nowSet)
                            {
                                // Fallback напрямую в поле: SetBool мог не найти поле/оптимизатор.
                                try
                                {
                                    field.SetValue(pd, true);
                                    nowSet = field.GetValue(pd) is true;
                                }
                                catch (Exception ex)
                                {
                                    SilksongCoopPlugin.LogWarn($"[BossProgress] Set field {name} failed: {ex.Message}");
                                }
                            }
                            if (nowSet)
                            {
                                appliedFlags++;
                                _knownDefeatedBosses?.Add(name!);
                            }
                        }
                    }

                    int remoteHearts = Math.Min((int)packet.SilkHearts, PacketValidator.MaxReasonableSilkHearts);
                    int localHearts = ReadSilkHearts(pd);
                    int mergedHearts = BossProgressMerge.MergeSilkHearts(localHearts, remoteHearts,
                        PacketValidator.MaxReasonableSilkHearts);
                    if (mergedHearts > localHearts)
                    {
                        int delta = mergedHearts - localHearts;
                        bool applied = false;
                        if (AddToMaxSilkRegenMethod != null)
                        {
                            try
                            {
                                var hero = HeroController.instance;
                                if (hero != null)
                                {
                                    // Штатный путь игры: увеличивает silkRegenMax и прогресс
                                    // достижения SILK HEARTS, как при победе над боссом.
                                    AddToMaxSilkRegenMethod.Invoke(hero, new object[] { delta });
                                    applied = ReadSilkHearts(pd) >= mergedHearts;
                                }
                            }
                            catch (Exception ex)
                            {
                                SilksongCoopPlugin.LogWarn($"[BossProgress] AddToMaxSilkRegen failed: {ex.Message}");
                            }
                        }
                        if (!applied)
                        {
                            // Героя ещё нет (меню/загрузка): пишем то же поле PlayerData,
                            // которое читает игра и сохраняет в сейв.
                            applied = WriteSilkHearts(pd, mergedHearts);
                        }
                        if (applied)
                        {
                            appliedSilkHearts = mergedHearts - localHearts;
                            if (_knownSilkHearts < mergedHearts) _knownSilkHearts = mergedHearts;
                        }
                    }
                    else if (_knownSilkHearts < localHearts)
                    {
                        _knownSilkHearts = localHearts;
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossProgress] Failed applying remote boss progress: {ex.Message}");
                return;
            }

            if (appliedFlags > 0 || appliedSilkHearts > 0)
            {
                SyncDiagnostics.BossProgressApplied += appliedFlags + appliedSilkHearts;
                SilksongCoopPlugin.LogInfo(
                    $"[BossProgress] Applied remote boss progress: {appliedFlags} flag(s), silkHearts +{appliedSilkHearts}");
            }
        }

        private void PollBossProgress()
        {
            if (Time.unscaledTime < _nextBossProgressPollAt) return;
            _nextBossProgressPollAt = Time.unscaledTime + 0.5f;

            if (!PlayerData.HasInstance) return;
            var pd = PlayerData.instance;
            if (pd == null) return;

            var fields = EnsureBossDefeatFields();
            var names = SharedBossDefeatPolicy.BossDefeatBools;
            int currentSilk = Math.Min(ReadSilkHearts(pd), PacketValidator.MaxReasonableSilkHearts);

            if (_knownDefeatedBosses == null)
            {
                // Первый опрос после загрузки/входа в сессию: фиксируем исходное
                // состояние, чтобы не слать все старые победы как «новые».
                _knownDefeatedBosses = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < names.Length && i < fields.Length; i++)
                    if (ReadBoolField(pd, fields, i)) _knownDefeatedBosses.Add(names[i]);
                _knownSilkHearts = currentSilk;
                return;
            }

            var newBosses = new List<string>();
            for (int i = 0; i < names.Length && i < fields.Length; i++)
            {
                if (!ReadBoolField(pd, fields, i)) continue;
                if (!_knownDefeatedBosses.Contains(names[i])) newBosses.Add(names[i]);
            }
            bool silkAdvanced = currentSilk > _knownSilkHearts;
            if (newBosses.Count == 0 && !silkAdvanced) return;

            if (_sessionService.SessionState?.IsConnected != true || !IsInventorySharingEnabled)
            {
                for (int i = 0; i < newBosses.Count; i++) _knownDefeatedBosses.Add(newBosses[i]);
                if (silkAdvanced) _knownSilkHearts = currentSilk;
                return;
            }

            var transport = _transportProvider();
            if (transport == null) return;

            newBosses.Sort(StringComparer.Ordinal);
            if (!SendBossProgressToAllPeers(transport, currentSilk, newBosses, sendEmptyPacket: silkAdvanced))
                return; // Повторим на следующем опросе; повторы идемпотентны (монотонность).

            for (int i = 0; i < newBosses.Count; i++) _knownDefeatedBosses.Add(newBosses[i]);
            if (silkAdvanced) _knownSilkHearts = currentSilk;
            SilksongCoopPlugin.LogInfo(
                $"[BossProgress] Sent {newBosses.Count} new defeated boss flag(s)" +
                (silkAdvanced ? $", silkHearts={currentSilk}" : string.Empty));
        }

        /// <summary>
        /// Adds the non-Collectables item containers (Relics, MateriumCollected, journal kills,
        /// memento/reelbug deposit boards, item-bound PlayerData ints) to the initial snapshot
        /// as namespaced CollectableStackSync entries. Keys longer than the wire limit are
        /// skipped: one over-long entry would fail validation and abort the whole snapshot.
        /// </summary>
        private static void AppendItemContainerSnapshot(List<CollectableStackEntry> stacks, PlayerData pd)
        {
            void Add(string prefix, string name, int value)
            {
                if (string.IsNullOrEmpty(name)) return;
                string key = prefix + name;
                if (key.Length > PacketValidator.MaxCollectableItemNameLength) return;
                int safe = Math.Max(0, Math.Min(PacketValidator.MaxCollectableAmount, value));
                stacks.Add(new CollectableStackEntry { ItemName = key, Amount = safe });
            }

            try
            {
                var relics = pd.Relics;
                if (relics != null)
                {
                    foreach (var pair in relics.Enumerate())
                    {
                        var d = pair.Value;
                        if (!d.IsCollected && !d.IsDeposited && !d.HasSeenInRelicBoard) continue;
                        Add(Hooks.CollectableContainerHooks.RelicPrefix, pair.Key,
                            (d.IsCollected ? 1 : 0) | (d.IsDeposited ? 2 : 0) | (d.HasSeenInRelicBoard ? 4 : 0));
                    }
                }
                var materium = pd.MateriumCollected;
                if (materium != null)
                {
                    foreach (var pair in materium.Enumerate())
                    {
                        var d = pair.Value;
                        if (!d.IsCollected && !d.HasSeenInRelicBoard) continue;
                        Add(Hooks.CollectableContainerHooks.MateriumPrefix, pair.Key,
                            (d.IsCollected ? 1 : 0) | (d.HasSeenInRelicBoard ? 2 : 0));
                    }
                }
                var mementos = pd.MementosDeposited;
                if (mementos != null)
                {
                    foreach (var pair in mementos.Enumerate())
                    {
                        var d = pair.Value;
                        if (!d.IsDeposited && !d.HasSeenInRelicBoard) continue;
                        Add(Hooks.CollectableContainerHooks.MementoPrefix, pair.Key,
                            (d.IsDeposited ? 1 : 0) | (d.HasSeenInRelicBoard ? 2 : 0));
                    }
                }
                var reelbugs = pd.ReelbugsDeposited;
                if (reelbugs != null)
                {
                    foreach (var pair in reelbugs.Enumerate())
                    {
                        var d = pair.Value;
                        if (!d.IsDeposited && !d.HasSeenInRelicBoard) continue;
                        Add(Hooks.CollectableContainerHooks.ReelbugPrefix, pair.Key,
                            (d.IsDeposited ? 1 : 0) | (d.HasSeenInRelicBoard ? 2 : 0));
                    }
                }
                var journal = pd.EnemyJournalKillData?.Dictionary;
                if (journal != null)
                {
                    foreach (var pair in journal)
                    {
                        if (pair.Value.Kills <= 0) continue;
                        Add(Hooks.CollectableContainerHooks.JournalPrefix, pair.Key, pair.Value.Kills);
                    }
                }
                foreach (string intName in Hooks.CollectableContainerHooks.SyncedPlayerDataInts)
                {
                    int value = pd.GetInt(intName);
                    if (value > 0) Add(Hooks.CollectableContainerHooks.PdIntPrefix, intName, value);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Container snapshot failed: {ex.Message}");
            }
        }

        private bool TrySendCollectableStacks(INetworkTransport transport, NetworkPeerId targetPeer, PlayerData pd)
        {
            try
            {
                var collectables = pd.Collectables;
                if (collectables == null) return true;

                var stacks = new List<CollectableStackEntry>();
                foreach (var pair in collectables.Enumerate())
                {
                    if (string.IsNullOrEmpty(pair.Key)) continue;
                    if (pair.Value.Amount > 0)
                    {
                        stacks.Add(new CollectableStackEntry { ItemName = pair.Key, Amount = pair.Value.Amount });
                    }
                }
                AppendItemContainerSnapshot(stacks, pd);

                if (stacks.Count == 0) return true;

                for (int offset = 0; offset < stacks.Count; offset += CollectableStackSyncPacket.MaxEntries)
                {
                    int count = Math.Min(CollectableStackSyncPacket.MaxEntries, stacks.Count - offset);
                    var entries = new CollectableStackEntry[count];
                    stacks.CopyTo(offset, entries, 0, count);
                    var packet = new CollectableStackSyncPacket
                    {
                        Header = new PacketHeader(PacketType.CollectableStackSync, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                        Entries = entries,
                        Count = count
                    };
                    if (!PacketValidator.ValidateCollectableStackSync(packet)) return false;
                    if (!PacketSender.SendTo(transport, targetPeer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, 2048, _diagnosticsProvider()))
                        return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed enumerating collectable stacks: {ex.Message}");
                return false;
            }
        }
    }
}
