using System;
using System.Linq;
using SilksongCoop.Core.Chat;
using SilksongCoop.Core.Localization;
using Xunit;

namespace SilksongCoop.Tests.Chat
{
    public class ChatCommandCatalogTests
    {
        private static string[] FilteredRules(string? input) =>
            ChatCommandCatalog.Filter(input).Select(info => info.Rule).ToArray();

        private static string ConcreteCommand(ChatCommandInfo info)
        {
            string[] tokens = info.Usage.Split(' ');
            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i] == "N")
                {
                    tokens[i] = info.Kind switch
                    {
                        ChatCommandKind.SetBossHp => "50",
                        ChatCommandKind.SetBossHpFixed => "100",
                        ChatCommandKind.SetRebindTime => "60",
                        ChatCommandKind.SetRebindPerFight => "2",
                        _ => "1"
                    };
                }
                else if (tokens[i] == "on|off")
                {
                    tokens[i] = "on";
                }
            }
            return string.Join(" ", tokens);
        }

        [Fact]
        public void All_ContainsAllSixCommandsInDocumentedOrder()
        {
            Assert.Equal(6, ChatCommandCatalog.All.Count);
            Assert.Equal(
                new[]
                {
                    ChatCommandKind.SetBossHp,
                    ChatCommandKind.SetBossHpFixed,
                    ChatCommandKind.SetBossWait,
                    ChatCommandKind.SetRebind,
                    ChatCommandKind.SetRebindTime,
                    ChatCommandKind.SetRebindPerFight
                },
                ChatCommandCatalog.All.Select(info => info.Kind).ToArray());
            Assert.Equal(
                new[] { "bosshp", "bosshpfixed", "bosswait", "rebind", "rebindtime", "rebinds" },
                ChatCommandCatalog.All.Select(info => info.Rule).ToArray());
            Assert.Equal(
                ChatCommandCatalog.All.Count,
                ChatCommandCatalog.All.Select(info => info.Usage).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(
                ChatCommandCatalog.All.Count,
                ChatCommandCatalog.All.Select(info => info.DescriptionKey).Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void All_UsagesMatchParserGrammar()
        {
            foreach (var info in ChatCommandCatalog.All)
            {
                Assert.StartsWith("/set " + info.Rule + " ", info.Usage);

                string concrete = ConcreteCommand(info);
                var parsed = ChatCommands.Parse(concrete);
                Assert.True(parsed.IsSetRule);
                Assert.Equal(info.Kind, parsed.Kind);

                var filtered = ChatCommandCatalog.Filter(concrete);
                var match = Assert.Single(filtered);
                Assert.Equal(info.Rule, match.Rule);
                Assert.Equal(info.Kind, match.Kind);
            }
        }

        [Fact]
        public void All_DescriptionKeys_HaveRussianTranslations()
        {
            foreach (var info in ChatCommandCatalog.All)
            {
                Assert.False(string.IsNullOrWhiteSpace(info.DescriptionKey));

                string russian = Loc.Translate(CoopLanguage.Russian, info.DescriptionKey);
                Assert.False(string.IsNullOrWhiteSpace(russian));
                Assert.NotEqual(info.DescriptionKey, russian);

                string description = info.Description;
                Assert.True(description == info.DescriptionKey || description == russian);
            }

            string hint = Loc.Translate(CoopLanguage.Russian, ChatCommandCatalog.HintKey);
            Assert.NotEqual(ChatCommandCatalog.HintKey, hint);
        }

        [Fact]
        public void CommandFeedbackKeys_HaveRussianTranslations()
        {
            Assert.NotEqual("Unknown command. {0}",
                Loc.Translate(CoopLanguage.Russian, "Unknown command. {0}"));
            Assert.NotEqual("Invalid arguments. {0}",
                Loc.Translate(CoopLanguage.Russian, "Invalid arguments. {0}"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("hello")]
        [InlineData("hello /set")]
        [InlineData("/foo")]
        [InlineData("/x")]
        [InlineData("/setx")]
        [InlineData("/set unknown")]
        [InlineData("/set unknown 5")]
        [InlineData("/set b 50")]
        [InlineData("//")]
        public void Filter_NonCommandOrNoMatch_ReturnsEmpty(string? input)
        {
            Assert.Empty(ChatCommandCatalog.Filter(input));
        }

        [Theory]
        [InlineData("/")]
        [InlineData("/s")]
        [InlineData("/S")]
        [InlineData("/se")]
        [InlineData("/set")]
        [InlineData("/SET")]
        [InlineData("/set ")]
        [InlineData("/set\t")]
        [InlineData("  /  ")]
        [InlineData("/s ")]
        public void Filter_CommandPrefix_ReturnsAllSix(string input)
        {
            Assert.Equal(6, ChatCommandCatalog.Filter(input).Count);
        }

        [Theory]
        [InlineData("/set b", new[] { "bosshp", "bosshpfixed", "bosswait" })]
        [InlineData("/SET B", new[] { "bosshp", "bosshpfixed", "bosswait" })]
        [InlineData("/set re", new[] { "rebind", "rebindtime", "rebinds" })]
        [InlineData("/set reb", new[] { "rebind", "rebindtime", "rebinds" })]
        [InlineData("/set bosshp", new[] { "bosshp", "bosshpfixed" })]
        public void Filter_PartialRule_ReturnsMatchingCommands(string input, string[] expected)
        {
            Assert.Equal(expected, FilteredRules(input));
        }

        [Theory]
        [InlineData("/set bosshp ", "bosshp")]
        [InlineData("/set bosshp 50", "bosshp")]
        [InlineData("/set BOSSHp 50", "bosshp")]
        [InlineData("/set bosshp   050", "bosshp")]
        [InlineData("/set\tbosshp\t50", "bosshp")]
        [InlineData("/set bosshpfixed 100", "bosshpfixed")]
        [InlineData("/set bosswait on", "bosswait")]
        [InlineData("/set rebind off", "rebind")]
        [InlineData("/set rebindtime 30", "rebindtime")]
        [InlineData("/set rebinds 2", "rebinds")]
        public void Filter_ExactRuleWithValueOrSeparator_ReturnsOnlyThatCommand(string input, string expectedRule)
        {
            var matches = ChatCommandCatalog.Filter(input);
            var single = Assert.Single(matches);
            Assert.Equal(expectedRule, single.Rule);
        }

        [Fact]
        public void Filter_ReturnsCatalogEntries()
        {
            var matches = ChatCommandCatalog.Filter("/set re");
            Assert.Equal(3, matches.Count);
            foreach (var info in matches)
            {
                Assert.Contains(info, ChatCommandCatalog.All);
            }
        }

        [Fact]
        public void Filter_CaseInsensitive_ForCommandAndRule()
        {
            Assert.Equal(6, ChatCommandCatalog.Filter("/SeT").Count);
            Assert.Equal(
                new[] { "rebind", "rebindtime", "rebinds" },
                FilteredRules("/SET RE"));
            Assert.Equal(new[] { "bosshp" }, FilteredRules("/SeT BoSsHp 25"));
        }
    }
}
