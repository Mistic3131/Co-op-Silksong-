using System;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Replicates collectible stack changes (meals, resources and other PlayerData.Collectables
    /// counts) as absolute values. Applied remotely via CollectableStackSync under
    /// RemoteApplyScope, so the receive path never re-enters this hook.
    /// </summary>
    public static class CollectableHooks
    {
        [HarmonyPostfix]
        public static void PostfixCollectableStackChanged(CollectableItemManager __instance, CollectableItem item, int amount)
        {
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (item == null || string.IsNullOrEmpty(item.name)) return;
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                int current = item.SaveData.Amount;
                SilksongCoopPlugin.Instance.InventoryCoordinator?.BroadcastCollectableStack(item.name, current);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[CollectableSync] PostfixCollectableStackChanged failed: {ex.Message}");
            }
        }
    }
}
