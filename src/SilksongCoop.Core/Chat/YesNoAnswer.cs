using System;

namespace SilksongCoop.Core.Chat
{
    /// <summary>Interpretation of a plain one-word chat answer.</summary>
    public enum YesNoAnswer
    {
        /// <summary>Not an answer (any other text).</summary>
        None,
        Yes,
        No
    }

    /// <summary>
    /// Pure parser for the yes/no chat answer used by the late-join teleport prompt: the
    /// guest is asked in chat whether to move to the host and answers with one word
    /// ("yes" / "no", plus short forms and the Russian "да" / "нет"). Exact match after
    /// trimming and case folding: anything else is an ordinary chat message.
    /// </summary>
    public static class YesNoAnswerParser
    {
        public static YesNoAnswer Parse(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return YesNoAnswer.None;
            string text = raw!.Trim().ToLowerInvariant();
            // Tolerate trailing punctuation ("да!", "нет.", "yes?"): people type it in chat.
            text = text.TrimEnd('.', ',', '!', '?', '…', ')', ';', ':', '"');
            switch (text)
            {
                case "yes":
                case "y":
                case "да":
                case "д":
                case "1":
                case "+":
                    return YesNoAnswer.Yes;
                case "no":
                case "n":
                case "нет":
                case "н":
                case "0":
                case "-":
                    return YesNoAnswer.No;
                default:
                    return YesNoAnswer.None;
            }
        }
    }
}
