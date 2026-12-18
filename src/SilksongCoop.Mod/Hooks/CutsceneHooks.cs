using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Entry points for the shared Act 1 cutscene feature (packet 0x67): delegates to
    /// <see cref="CutsceneSync"/> (Install registers the packet handler and the skip hook,
    /// Tick runs once per frame, Uninstall removes them). Kept in one place so the plugin's
    /// integration block only calls these three methods.
    /// </summary>
    public static class CutsceneHooks
    {
        /// <summary>Installs the shared-cutscene coordinator and its hooks.</summary>
        public static void Install() => CutsceneSync.Install();

        /// <summary>Ticks the shared-cutscene coordinator once per frame.</summary>
        public static void Tick() => CutsceneSync.Tick();

        /// <summary>Removes the coordinator and its hooks.</summary>
        public static void Uninstall() => CutsceneSync.Uninstall();
    }
}
