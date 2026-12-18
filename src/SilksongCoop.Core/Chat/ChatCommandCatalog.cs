using System;
using System.Collections.Generic;
using SilksongCoop.Core.Localization;

namespace SilksongCoop.Core.Chat
{
    /// <summary>
    /// Describes one host rule command shown in the chat command hints.
    /// <see cref="Usage"/> is the command template, <see cref="Rule"/> is the rule token
    /// after <c>/set</c>, <see cref="Kind"/> is the value returned by
    /// <see cref="ChatCommands.Parse"/>, and <see cref="DescriptionKey"/> is the English
    /// localization key (the key itself is the fallback text).
    /// </summary>
    public sealed class ChatCommandInfo
    {
        public ChatCommandInfo(string usage, string rule, ChatCommandKind kind, string descriptionKey)
        {
            Usage = usage;
            Rule = rule;
            Kind = kind;
            DescriptionKey = descriptionKey;
        }

        /// <summary>Command template such as <c>/set bosshp N</c>.</summary>
        public string Usage { get; }

        /// <summary>Rule token after <c>/set</c> (for example <c>bosshp</c>).</summary>
        public string Rule { get; }

        /// <summary>Parsed command kind produced for a valid line.</summary>
        public ChatCommandKind Kind { get; }

        /// <summary>English localization key of the command description.</summary>
        public string DescriptionKey { get; }

        /// <summary>Localized command description in the currently selected language.</summary>
        public string Description => Loc.T(DescriptionKey);
    }

    /// <summary>
    /// Catalog of the host rule commands understood by <see cref="ChatCommands.Parse"/>.
    /// <see cref="Filter"/> powers the chat suggestion panel: it matches by command/rule
    /// prefix, ignores case and stops narrowing to the exact rule once a value token or a
    /// trailing separator commits the rule name.
    /// </summary>
    public static class ChatCommandCatalog
    {
        /// <summary>English key of the chat hint that points users at the command list.</summary>
        public const string HintKey = "Type / for commands";

        private const string SetCommand = "/set";

        private static readonly ChatCommandInfo[] Commands =
        {
            new ChatCommandInfo(
                "/set bosshp N",
                "bosshp",
                ChatCommandKind.SetBossHp,
                "Extra boss HP per extra player (0 = off)"),
            new ChatCommandInfo(
                "/set bosshpfixed N",
                "bosshpfixed",
                ChatCommandKind.SetBossHpFixed,
                "Fixed boss HP percent (0 = off)"),
            new ChatCommandInfo(
                "/set bosswait on|off",
                "bosswait",
                ChatCommandKind.SetBossWait,
                "Boss waits for all players: on/off"),
            new ChatCommandInfo(
                "/set rebind on|off",
                "rebind",
                ChatCommandKind.SetRebind,
                "Cocoon rescue (rebind): on/off"),
            new ChatCommandInfo(
                "/set rebindtime N",
                "rebindtime",
                ChatCommandKind.SetRebindTime,
                "Cocoon time limit, s (0 = no limit)"),
            new ChatCommandInfo(
                "/set rebinds N",
                "rebinds",
                ChatCommandKind.SetRebindPerFight,
                "Rescues per player per fight")
        };

        /// <summary>All six host rule commands in documentation order.</summary>
        public static IReadOnlyList<ChatCommandInfo> All { get; } = Array.AsReadOnly(Commands);

        /// <summary>
        /// Returns the commands matching the line currently typed in the chat input.
        /// A line that does not start with <c>/</c> (or matches no command) yields an empty list.
        /// </summary>
        public static IReadOnlyList<ChatCommandInfo> Filter(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return Array.Empty<ChatCommandInfo>();

            string trimmedStart = input!.TrimStart();
            if (trimmedStart.Length == 0 || trimmedStart[0] != ChatCommands.Prefix)
                return Array.Empty<ChatCommandInfo>();

            bool endsWithSeparator = trimmedStart[trimmedStart.Length - 1] == ' ' ||
                                      trimmedStart[trimmedStart.Length - 1] == '\t';
            string trimmed = trimmedStart.Trim();
            if (trimmed.Length == 0) return Array.Empty<ChatCommandInfo>();

            string[] tokens = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return Array.Empty<ChatCommandInfo>();

            string commandToken = tokens[0];
            if (commandToken.Length > SetCommand.Length ||
                !SetCommand.StartsWith(commandToken, StringComparison.OrdinalIgnoreCase))
            {
                return Array.Empty<ChatCommandInfo>();
            }

            if (tokens.Length == 1) return All;

            string ruleToken = tokens[1];
            bool requireExactRule = tokens.Length >= 3 || endsWithSeparator;
            List<ChatCommandInfo>? matches = null;
            for (int i = 0; i < Commands.Length; i++)
            {
                ChatCommandInfo info = Commands[i];
                bool ruleMatches = requireExactRule
                    ? string.Equals(info.Rule, ruleToken, StringComparison.OrdinalIgnoreCase)
                    : info.Rule.StartsWith(ruleToken, StringComparison.OrdinalIgnoreCase);
                if (!ruleMatches) continue;

                matches ??= new List<ChatCommandInfo>(Commands.Length);
                matches.Add(info);
            }

            return matches != null ? (IReadOnlyList<ChatCommandInfo>)matches : Array.Empty<ChatCommandInfo>();
        }
    }
}
