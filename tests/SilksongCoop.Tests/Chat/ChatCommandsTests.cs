using SilksongCoop.Core.Chat;
using SilksongCoop.Core.Localization;
using Xunit;

namespace SilksongCoop.Tests.Chat
{
    public class ChatCommandsTests
    {
        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("hello", false)]
        [InlineData("hello /set bosshp 5", false)]
        [InlineData("/set bosshp 5", true)]
        [InlineData("  /set bosshp 5", true)]
        [InlineData("/", true)]
        public void IsCommand_ClassifiesInput(string? input, bool expected)
        {
            Assert.Equal(expected, ChatCommands.IsCommand(input));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("hello")]
        [InlineData("hello /set bosshp 5")]
        public void Parse_OrdinaryText_ReturnsNone(string? input)
        {
            Assert.Equal(ChatCommandKind.None, ChatCommands.Parse(input).Kind);
            Assert.False(ChatCommands.Parse(input).IsSetRule);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(50)]
        [InlineData(500)]
        public void Parse_BossHp_ValidBoundaries(int value)
        {
            var command = ChatCommands.Parse($"/set bosshp {value}");
            Assert.Equal(ChatCommandKind.SetBossHp, command.Kind);
            Assert.Equal(value, command.IntValue);
            Assert.True(command.IsSetRule);
        }

        [Theory]
        [InlineData("/SET BOSSHp 75")]
        [InlineData("/Set Bosshp +75")]
        [InlineData("/set\tbosshp\t75")]
        [InlineData("  /set   bosshp   75  ")]
        public void Parse_BossHp_CaseAndWhitespaceInsensitive(string input)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(ChatCommandKind.SetBossHp, command.Kind);
            Assert.Equal(75, command.IntValue);
        }

        [Theory]
        [InlineData("/set bosshp -1")]
        [InlineData("/set bosshp 501")]
        [InlineData("/set bosshp abc")]
        [InlineData("/set bosshp 50.5")]
        [InlineData("/set bosshp 50%")]
        [InlineData("/set bosshp")]
        [InlineData("/set bosshp 50 60")]
        public void Parse_BossHp_InvalidArguments(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set bosshpfixed 0", 0)]
        [InlineData("/set bosshpfixed 200", 200)]
        [InlineData("/set BossHpFixed 1000", 1000)]
        public void Parse_BossHpFixed_Valid(string input, int expected)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(ChatCommandKind.SetBossHpFixed, command.Kind);
            Assert.Equal(expected, command.IntValue);
        }

        [Theory]
        [InlineData("/set bosshpfixed -1")]
        [InlineData("/set bosshpfixed 1001")]
        [InlineData("/set bosshpfixed nope")]
        [InlineData("/set bosshpfixed")]
        [InlineData("/set bosshpfixed 100 extra")]
        public void Parse_BossHpFixed_Invalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set bosswait on", true)]
        [InlineData("/set bosswait ON", true)]
        [InlineData("/set bosswait true", true)]
        [InlineData("/set bosswait 1", true)]
        [InlineData("/set bosswait off", false)]
        [InlineData("/set bosswait OFF", false)]
        [InlineData("/set bosswait false", false)]
        [InlineData("/set bosswait 0", false)]
        public void Parse_BossWait_Valid(string input, bool expected)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(ChatCommandKind.SetBossWait, command.Kind);
            Assert.Equal(expected, command.BoolValue);
        }

        [Theory]
        [InlineData("/set bosswait maybe")]
        [InlineData("/set bosswait")]
        [InlineData("/set bosswait on off")]
        [InlineData("/set bosswait 2")]
        public void Parse_BossWait_Invalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set rebind on", true)]
        [InlineData("/set REBIND ON", true)]
        [InlineData("/set rebind off", false)]
        [InlineData("/set rebind False", false)]
        public void Parse_Rebind_Valid(string input, bool expected)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(ChatCommandKind.SetRebind, command.Kind);
            Assert.Equal(expected, command.BoolValue);
        }

        [Theory]
        [InlineData("/set rebind maybe")]
        [InlineData("/set rebind")]
        [InlineData("/set rebind yes")]
        public void Parse_Rebind_Invalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set rebindtime 0", 0)]
        [InlineData("/set rebindtime 60", 60)]
        [InlineData("/set RebindTime 3600", 3600)]
        public void Parse_RebindTime_Valid(string input, int expected)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(ChatCommandKind.SetRebindTime, command.Kind);
            Assert.Equal(expected, command.IntValue);
            Assert.Equal((float)expected, command.FloatValue);
        }

        [Theory]
        [InlineData("/set rebindtime -1")]
        [InlineData("/set rebindtime 3601")]
        [InlineData("/set rebindtime 1.5")]
        [InlineData("/set rebindtime")]
        public void Parse_RebindTime_Invalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set rebinds 0", 0)]
        [InlineData("/set rebinds 1", 1)]
        [InlineData("/set rebounds 1", null)]
        [InlineData("/set rebinds 10", 10)]
        public void Parse_Rebinds_Valid(string input, int? expected)
        {
            var command = ChatCommands.Parse(input);
            if (expected == null)
            {
                Assert.Equal(ChatCommandKind.UnknownCommand, command.Kind);
                return;
            }
            Assert.Equal(ChatCommandKind.SetRebindPerFight, command.Kind);
            Assert.Equal(expected.Value, command.IntValue);
        }

        [Theory]
        [InlineData("/set rebinds -1")]
        [InlineData("/set rebinds 11")]
        [InlineData("/set rebinds many")]
        [InlineData("/set rebinds")]
        public void Parse_Rebinds_Invalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/foo")]
        [InlineData("/say hello")]
        [InlineData("/set")]
        [InlineData("/set unknown 5")]
        [InlineData("/set unknown")]
        [InlineData("/help")]
        public void Parse_UnknownOrMalformedCommands(string input)
        {
            var kind = ChatCommands.Parse(input).Kind;
            Assert.True(kind == ChatCommandKind.UnknownCommand || kind == ChatCommandKind.InvalidArguments);
            Assert.False(ChatCommands.Parse(input).IsSetRule);
        }

        [Fact]
        public void Parse_SetWithoutArguments_IsInvalid()
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse("/set").Kind);
        }

        [Fact]
        public void Parse_UnknownCommand_IsUnknownCommand()
        {
            Assert.Equal(ChatCommandKind.UnknownCommand, ChatCommands.Parse("/foo").Kind);
            Assert.Equal(ChatCommandKind.UnknownCommand, ChatCommands.Parse("/set unknown 5").Kind);
            Assert.Equal(ChatCommandKind.UnknownCommand, ChatCommands.Parse("/set unknown").Kind);
        }

        [Fact]
        public void UsageHint_ListsEveryRuleCommand()
        {
            Assert.Contains("/set bosshp", ChatCommands.UsageHint);
            Assert.Contains("/set bosshpfixed", ChatCommands.UsageHint);
            Assert.Contains("/set bosswait", ChatCommands.UsageHint);
            Assert.Contains("/set rebind", ChatCommands.UsageHint);
            Assert.Contains("/set rebindtime", ChatCommands.UsageHint);
            Assert.Contains("/set rebinds", ChatCommands.UsageHint);
        }

        [Fact]
        public void UsageHint_HasRussianTranslation()
        {
            string russian = Loc.Translate(CoopLanguage.Russian, ChatCommands.UsageHint);
            Assert.NotEqual(ChatCommands.UsageHint, russian);
        }

        [Theory]
        [InlineData("/set bosshp 050", ChatCommandKind.SetBossHp, 50)]
        [InlineData("/set bosshp +0", ChatCommandKind.SetBossHp, 0)]
        [InlineData("/set bosshp +500", ChatCommandKind.SetBossHp, 500)]
        [InlineData("/set bosshp 00050", ChatCommandKind.SetBossHp, 50)]
        [InlineData("/set bosshpfixed 0100", ChatCommandKind.SetBossHpFixed, 100)]
        [InlineData("/set rebindtime 0060", ChatCommandKind.SetRebindTime, 60)]
        [InlineData("/set rebinds 01", ChatCommandKind.SetRebindPerFight, 1)]
        public void Parse_Integer_AcceptsLeadingZerosAndPlusSign(
            string input, ChatCommandKind expectedKind, int expected)
        {
            var command = ChatCommands.Parse(input);
            Assert.Equal(expectedKind, command.Kind);
            Assert.Equal(expected, command.IntValue);
            Assert.True(command.IsSetRule);
        }

        [Theory]
        [InlineData("/set bosshp 2147483647")]
        [InlineData("/set bosshp 2147483648")]
        [InlineData("/set bosshp -2147483648")]
        [InlineData("/set bosshp -2147483649")]
        [InlineData("/set bosshp 99999999999999999999")]
        [InlineData("/set bosshp +99999999999999999999")]
        [InlineData("/set bosshpfixed 2147483647")]
        [InlineData("/set bosshpfixed 4294967296")]
        [InlineData("/set rebindtime 2147483648")]
        [InlineData("/set rebinds 2147483647")]
        [InlineData("/set rebinds 9999999999999")]
        public void Parse_IntegerOverflowOrOutOfRange_IsInvalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Theory]
        [InlineData("/set bosshp 5e1")]
        [InlineData("/set bosshp 0x10")]
        [InlineData("/set bosshp ++1")]
        [InlineData("/set bosshp --1")]
        [InlineData("/set bosshp +")]
        [InlineData("/set bosshp -")]
        [InlineData("/set bosshp 50,0")]
        [InlineData("/set bosshp 5 0")]
        [InlineData("/set bosswait 01")]
        [InlineData("/set rebind 10")]
        public void Parse_MalformedIntegerOrBool_IsInvalid(string input)
        {
            Assert.Equal(ChatCommandKind.InvalidArguments, ChatCommands.Parse(input).Kind);
        }

        [Fact]
        public void IsSetRule_TrueOnlyForRuleChanges()
        {
            Assert.True(ChatCommands.Parse("/set bosshp 50").IsSetRule);
            Assert.True(ChatCommands.Parse("/set bosshpfixed 100").IsSetRule);
            Assert.True(ChatCommands.Parse("/set bosswait on").IsSetRule);
            Assert.True(ChatCommands.Parse("/set rebind off").IsSetRule);
            Assert.True(ChatCommands.Parse("/set rebindtime 30").IsSetRule);
            Assert.True(ChatCommands.Parse("/set rebinds 2").IsSetRule);

            Assert.False(ChatCommands.Parse("hello").IsSetRule);
            Assert.False(ChatCommands.Parse("/foo").IsSetRule);
            Assert.False(ChatCommands.Parse("/set bosshp 999").IsSetRule);
        }
    }
}
