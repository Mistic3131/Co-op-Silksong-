using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Patches the variable extension the game actually uses for PlayerData writes in this
    /// build: <c>TeamCherry.SharedUtils.VariableExtensions.SetVariable(IIncludeVariableExtensions,
    /// string, object, Type)</c> (TeamCherry.SharedUtils.dll). The PlayMaker action
    /// <c>SetPlayerDataVariable</c> (used, for example, to grant abilities such as
    /// <c>hasBrolly</c>) and the generic <c>SetVariable&lt;T&gt;</c> wrapper all route through
    /// this method. <see cref="ProgressionHooks"/> only patches
    /// <c>GenericVariableExtension.VariableExtensionsGeneric</c> (Assembly-CSharp), which is
    /// not called on that path, so those unlocks never reached the partner before.
    /// </summary>
    internal static class SharedVariableHooks
    {
        private static bool _installed;
        private static bool _failed;

        internal static void Install(Harmony harmony)
        {
            if (_installed || _failed) return;
            try
            {
                Type? extensions = null;
                Type? includeInterface = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var type = assembly.GetType("TeamCherry.SharedUtils.VariableExtensions", false);
                    if (type == null) continue;
                    extensions = type;
                    includeInterface = assembly.GetType("TeamCherry.SharedUtils.IIncludeVariableExtensions", false);
                    break;
                }
                if (extensions == null)
                {
                    // The assembly is loaded with Assembly-CSharp; load it by name if it is not in the domain yet.
                    try
                    {
                        var assembly = Assembly.Load("TeamCherry.SharedUtils");
                        extensions = assembly.GetType("TeamCherry.SharedUtils.VariableExtensions", false);
                        includeInterface = assembly.GetType("TeamCherry.SharedUtils.IIncludeVariableExtensions", false);
                    }
                    catch { /* handled below */ }
                }
                if (extensions == null || includeInterface == null)
                {
                    _failed = true;
                    SilksongCoopPlugin.LogWarn("[Coop] TeamCherry.SharedUtils.VariableExtensions not found; shared SetVariable hook disabled");
                    return;
                }

                var target = extensions.GetMethod("SetVariable",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { includeInterface, typeof(string), typeof(object), typeof(Type) },
                    null);
                var postfix = typeof(SharedVariableHooks).GetMethod(nameof(PostfixSetVariable),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target == null || postfix == null)
                {
                    _failed = true;
                    SilksongCoopPlugin.LogWarn("[Coop] TeamCherry SetVariable target not found; shared SetVariable hook disabled");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                _installed = true;
                SilksongCoopPlugin.LogInfo("[Coop] PlayerData TeamCherry SetVariable hook installed");
            }
            catch (Exception ex)
            {
                _failed = true;
                SilksongCoopPlugin.LogWarn($"[Coop] TeamCherry SetVariable hook failed: {ex.Message}");
            }
        }

        // Positional parameter injection: the original method's parameter names are not relied on.
        private static void PostfixSetVariable(object __0, string __1, object __2, Type __3)
        {
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (!(__0 is PlayerData)) return;
                if (__3 != typeof(bool) || !(__2 is bool boolValue) || !boolValue) return;
                InventoryHooks.NotifyPlayerDataBoolChanged(__1, true);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Coop] TeamCherry SetVariable postfix error: {ex.Message}");
            }
        }
    }
}
