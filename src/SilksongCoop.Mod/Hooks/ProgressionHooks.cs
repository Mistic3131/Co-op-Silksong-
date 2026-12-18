using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Installs progression hooks the binding contract cannot express. Silksong writes most
    /// PlayerData bools (abilities, map flags, dialogue/quest flags, lever switches) through
    /// the <c>VariableExtensionsGeneric.SetVariable(object, string, object, Type)</c>
    /// extension, which bypasses <c>PlayerData.SetBool</c>; without this postfix those
    /// unlocks never reached the partner.
    /// </summary>
    public static class ProgressionHooks
    {
        private static bool _installed;
        private static bool _failed;

        internal static void Install(Harmony harmony)
        {
            try { BenchHooks.Install(harmony); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[BenchSync] install call failed: {ex.Message}"); }

            if (_installed || _failed) return;
            try
            {
                Type? extensions = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    extensions = assembly.GetType("GenericVariableExtension.VariableExtensionsGeneric", false);
                    if (extensions != null) break;
                }
                if (extensions == null)
                {
                    _failed = true;
                    SilksongCoopPlugin.LogWarn("[Coop] VariableExtensionsGeneric not found; SetVariable progression hook disabled");
                    return;
                }

                var target = extensions.GetMethod("SetVariable",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(object), typeof(string), typeof(object), typeof(Type) },
                    null);
                var postfix = typeof(ProgressionHooks).GetMethod(nameof(PostfixSetVariable),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target == null || postfix == null)
                {
                    _failed = true;
                    SilksongCoopPlugin.LogWarn("[Coop] SetVariable target not found; progression hook disabled");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                _installed = true;
                SilksongCoopPlugin.LogInfo("[Coop] PlayerData SetVariable progression hook installed");
            }
            catch (Exception ex)
            {
                _failed = true;
                SilksongCoopPlugin.LogWarn($"[Coop] SetVariable progression hook failed: {ex.Message}");
            }
        }

        private static void PostfixSetVariable(object obj, string fieldName, object value, Type type)
        {
            if (RemoteApplyScope.IsActive) return;
            if (!(obj is PlayerData)) return;
            if (type != typeof(bool) || !(value is bool boolValue) || !boolValue) return;
            InventoryHooks.NotifyPlayerDataBoolChanged(fieldName, true);
        }
    }
}
