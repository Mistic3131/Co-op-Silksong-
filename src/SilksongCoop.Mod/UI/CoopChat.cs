using System;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Chat facade used by every co-op feature to post lines into the in-game chat overlay.
    /// The overlay and the network transport behind it are owned by the chat feature; other
    /// features only call <see cref="ShowSystem"/>, <see cref="ShowPlayer"/> and
    /// <see cref="AnnounceSystem"/> so they stay independent of the UI.
    /// </summary>
    public static class CoopChat
    {
        /// <summary>Shows a local system line (only on this screen).</summary>
        public static Action<string>? LocalSystemSink;

        /// <summary>Shows a line from a player (local echo or received message).</summary>
        public static Action<string, string>? LocalPlayerSink;

        /// <summary>Host only: broadcasts a system line to every peer (and shows it locally).</summary>
        public static Action<string>? BroadcastSystemSink;

        /// <summary>Shows a system line locally.</summary>
        public static void ShowSystem(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { LocalSystemSink?.Invoke(text); }
            catch { SilksongCoopPlugin.LogWarn("[CoopChat] LocalSystemSink failed"); }
        }

        /// <summary>Shows a player message locally.</summary>
        public static void ShowPlayer(string sender, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { LocalPlayerSink?.Invoke(sender ?? string.Empty, text); }
            catch { SilksongCoopPlugin.LogWarn("[CoopChat] LocalPlayerSink failed"); }
        }

        /// <summary>
        /// Host broadcasts a system line to every peer (and shows it locally). When not host
        /// (or when the chat transport is not installed yet) the line is shown locally only.
        /// </summary>
        public static void AnnounceSystem(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var sink = BroadcastSystemSink;
            if (sink == null)
            {
                ShowSystem(text);
                return;
            }
            try { sink(text); }
            catch { SilksongCoopPlugin.LogWarn("[CoopChat] BroadcastSystemSink failed"); }
        }
    }
}
