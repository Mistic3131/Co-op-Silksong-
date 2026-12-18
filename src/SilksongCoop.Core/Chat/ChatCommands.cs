using System;
using System.Globalization;

namespace SilksongCoop.Core.Chat
{
    /// <summary>
    /// Result kind of parsing a chat line with <see cref="ChatCommands.Parse"/>.
    /// </summary>
    public enum ChatCommandKind
    {
        /// <summary>The text is an ordinary chat message (does not start with <c>/</c>).</summary>
        None,
        /// <summary>The line starts with <c>/</c> but names a command that does not exist.</summary>
        UnknownCommand,
        /// <summary>A known command was used with missing, extra or out-of-range arguments.</summary>
        InvalidArguments,
        /// <summary><c>/set bosshp N</c> — extra boss health percent per extra player.</summary>
        SetBossHp,
        /// <summary><c>/set bosshpfixed N</c> — fixed boss health percent regardless of player count.</summary>
        SetBossHpFixed,
        /// <summary><c>/set bosswait on|off</c> — whether a boss fight waits for every player.</summary>
        SetBossWait,
        /// <summary><c>/set rebind on|off</c> — cocoon rescue toggle.</summary>
        SetRebind,
        /// <summary><c>/set rebindtime N</c> — seconds before a cocoon times out (0 = no limit).</summary>
        SetRebindTime,
        /// <summary><c>/set rebinds N</c> — rescues per player per fight.</summary>
        SetRebindPerFight
    }

    /// <summary>
    /// Parsed chat command. For non-command text or invalid commands only <see cref="Kind"/>
    /// is meaningful; rule-changing kinds carry the validated value in <see cref="IntValue"/>,
    /// <see cref="BoolValue"/> or <see cref="FloatValue"/>.
    /// </summary>
    public readonly struct ChatCommand
    {
        private ChatCommand(ChatCommandKind kind, int intValue, bool boolValue, float floatValue)
        {
            Kind = kind;
            IntValue = intValue;
            BoolValue = boolValue;
            FloatValue = floatValue;
        }

        /// <summary>Kind of the parsed line.</summary>
        public ChatCommandKind Kind { get; }

        /// <summary>Integer value for the integer rule commands.</summary>
        public int IntValue { get; }

        /// <summary>Boolean value for <see cref="ChatCommandKind.SetBossWait"/> and <see cref="ChatCommandKind.SetRebind"/>.</summary>
        public bool BoolValue { get; }

        /// <summary>Float value (seconds) for <see cref="ChatCommandKind.SetRebindTime"/>.</summary>
        public float FloatValue { get; }

        /// <summary>True when the command changes a host rule and must be applied and broadcast.</summary>
        public bool IsSetRule => Kind >= ChatCommandKind.SetBossHp && Kind <= ChatCommandKind.SetRebindPerFight;

        internal static ChatCommand NonCommand => new ChatCommand(ChatCommandKind.None, 0, false, 0f);

        internal static ChatCommand Unknown => new ChatCommand(ChatCommandKind.UnknownCommand, 0, false, 0f);

        internal static ChatCommand Invalid => new ChatCommand(ChatCommandKind.InvalidArguments, 0, false, 0f);

        internal static ChatCommand FromInt(ChatCommandKind kind, int value) =>
            new ChatCommand(kind, value, false, value);

        internal static ChatCommand FromBool(ChatCommandKind kind, bool value) =>
            new ChatCommand(kind, 0, value, 0f);
    }

    /// <summary>
    /// Pure parser for the host's in-game chat commands (<c>/set ...</c>). Lives in Core so
    /// the grammar, limits and error classification can be unit-tested without Unity.
    /// Command and rule names are ASCII and matched case-insensitively; values are parsed
    /// with the invariant culture.
    /// </summary>
    public static class ChatCommands
    {
        /// <summary>Character that turns a chat line into a command.</summary>
        public const char Prefix = '/';

        /// <summary>Minimum allowed <c>bossHpPerExtraPlayerPercent</c> (0 = scaling off).</summary>
        public const int MinBossHpPerExtraPlayerPercent = 0;
        /// <summary>Maximum allowed <c>bossHpPerExtraPlayerPercent</c>.</summary>
        public const int MaxBossHpPerExtraPlayerPercent = 500;

        /// <summary>Minimum allowed <c>bossHpFixedPercent</c> (0 = off).</summary>
        public const int MinBossHpFixedPercent = 0;
        /// <summary>Maximum allowed <c>bossHpFixedPercent</c>.</summary>
        public const int MaxBossHpFixedPercent = 1000;

        /// <summary>Minimum allowed <c>rebindTimeSeconds</c> (0 = no limit).</summary>
        public const int MinRebindTimeSeconds = 0;
        /// <summary>Maximum allowed <c>rebindTimeSeconds</c>.</summary>
        public const int MaxRebindTimeSeconds = 3600;

        /// <summary>Minimum allowed rescues per fight (0 = disabled).</summary>
        public const int MinRebindPerFight = 0;
        /// <summary>Maximum allowed rescues per fight.</summary>
        public const int MaxRebindPerFight = 10;

        /// <summary>English usage hint shown for unknown or malformed commands.</summary>
        public const string UsageHint =
            "Usage: /set bosshp N | /set bosshpfixed N | /set bosswait on|off | /set rebind on|off | /set rebindtime N | /set rebinds N";

        /// <summary>
        /// Returns true when <paramref name="text"/> (after trimming leading whitespace) starts
        /// with the command prefix and should therefore be routed to <see cref="Parse"/>.
        /// </summary>
        public static bool IsCommand(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string trimmed = text!.TrimStart();
            return trimmed.Length > 0 && trimmed[0] == Prefix;
        }

        /// <summary>
        /// Parses a chat input line. Ordinary chat text yields <see cref="ChatCommandKind.None"/>;
        /// command lines yield a validated rule change or an error kind for the UI hint.
        /// </summary>
        public static ChatCommand Parse(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return ChatCommand.NonCommand;

            string trimmed = input!.Trim();
            if (trimmed.Length == 0 || trimmed[0] != Prefix) return ChatCommand.NonCommand;

            string[] tokens = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return ChatCommand.NonCommand;

            if (!string.Equals(tokens[0], "/set", StringComparison.OrdinalIgnoreCase))
                return ChatCommand.Unknown;

            if (tokens.Length < 2) return ChatCommand.Invalid;

            string rule = tokens[1];
            if (!IsKnownRule(rule)) return ChatCommand.Unknown;

            if (tokens.Length != 3) return ChatCommand.Invalid;
            string value = tokens[2];

            if (string.Equals(rule, "bosshp", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseInt(value, MinBossHpPerExtraPlayerPercent, MaxBossHpPerExtraPlayerPercent, out int parsed)
                    ? ChatCommand.FromInt(ChatCommandKind.SetBossHp, parsed)
                    : ChatCommand.Invalid;
            }

            if (string.Equals(rule, "bosshpfixed", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseInt(value, MinBossHpFixedPercent, MaxBossHpFixedPercent, out int parsed)
                    ? ChatCommand.FromInt(ChatCommandKind.SetBossHpFixed, parsed)
                    : ChatCommand.Invalid;
            }

            if (string.Equals(rule, "bosswait", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseBool(value, out bool parsed)
                    ? ChatCommand.FromBool(ChatCommandKind.SetBossWait, parsed)
                    : ChatCommand.Invalid;
            }

            if (string.Equals(rule, "rebind", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseBool(value, out bool parsed)
                    ? ChatCommand.FromBool(ChatCommandKind.SetRebind, parsed)
                    : ChatCommand.Invalid;
            }

            if (string.Equals(rule, "rebindtime", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseInt(value, MinRebindTimeSeconds, MaxRebindTimeSeconds, out int parsed)
                    ? ChatCommand.FromInt(ChatCommandKind.SetRebindTime, parsed)
                    : ChatCommand.Invalid;
            }

            return TryParseInt(value, MinRebindPerFight, MaxRebindPerFight, out int rebinds)
                ? ChatCommand.FromInt(ChatCommandKind.SetRebindPerFight, rebinds)
                : ChatCommand.Invalid;
        }

        private static bool IsKnownRule(string rule)
        {
            return string.Equals(rule, "bosshp", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(rule, "bosshpfixed", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(rule, "bosswait", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(rule, "rebind", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(rule, "rebindtime", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(rule, "rebinds", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseInt(string token, int min, int max, out int value)
        {
            value = 0;
            if (!int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed))
                return false;
            if (parsed < min || parsed > max)
                return false;
            value = parsed;
            return true;
        }

        private static bool TryParseBool(string token, out bool value)
        {
            if (string.Equals(token, "on", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "true", StringComparison.OrdinalIgnoreCase) ||
                token == "1")
            {
                value = true;
                return true;
            }

            if (string.Equals(token, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "false", StringComparison.OrdinalIgnoreCase) ||
                token == "0")
            {
                value = false;
                return true;
            }

            value = false;
            return false;
        }
    }
}
