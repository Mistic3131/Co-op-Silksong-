using System;
using System.Collections.Generic;
using System.Linq;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests;

public sealed class SharePolicyExtensionsTests
{
    [Fact]
    public void MapBools_ContainsExactly34UniqueNames()
    {
        Assert.Equal(34, SharedSaveBoolPolicy.MapBools.Length);
        Assert.Equal(34, SharedSaveBoolPolicy.MapBools.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(MapBoolNames))]
    public void IsMapBool_AcceptsEveryExplicitMapBool(string name)
    {
        Assert.True(SharedSaveBoolPolicy.IsMapBool(name));
    }

    public static IEnumerable<object[]> MapBoolNames()
    {
        foreach (string name in SharedSaveBoolPolicy.MapBools)
            yield return new object[] { name };
    }

    [Theory]
    [InlineData("hasDash")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("hasdocksmap")]
    [InlineData("HasDocksMap ")]
    public void IsMapBool_RejectsNonMapNames(string? name)
    {
        Assert.False(SharedSaveBoolPolicy.IsMapBool(name));
    }

    [Fact]
    public void IsMapBool_RejectsNull()
    {
        Assert.False(SharedSaveBoolPolicy.IsMapBool(null));
    }

    [Fact]
    public void MapBools_AreAllowedOnlyAsAbility()
    {
        foreach (string map in SharedSaveBoolPolicy.MapBools)
        {
            Assert.True(SharedSaveBoolPolicy.IsAllowed(map, ItemCategory.Ability), map);

            for (int raw = byte.MinValue; raw <= byte.MaxValue; raw++)
            {
                var category = (ItemCategory)raw;
                if (category == ItemCategory.Ability) continue;
                Assert.False(SharedSaveBoolPolicy.IsAllowed(map, category), $"{map} / {(byte)category}");
            }
        }
    }

    [Fact]
    public void IsAllowed_UnknownCategory_DoesNotThrowAndReturnsFalse()
    {
        string map = SharedSaveBoolPolicy.MapBools[0];
        Assert.False(SharedSaveBoolPolicy.IsAllowed(map, (ItemCategory)99));
    }

    [Fact]
        public void MetBools_ContainsUniqueNamesAndAllAreAllowed()
        {
            Assert.Equal(SharedDialogueFlagPolicy.MetBools.Length, SharedDialogueFlagPolicy.MetBools.Distinct(StringComparer.Ordinal).Count());
            Assert.True(SharedDialogueFlagPolicy.MetBools.Length >= 63);
        foreach (string met in SharedDialogueFlagPolicy.MetBools)
            Assert.True(SharedDialogueFlagPolicy.IsAllowed(met), met);
    }

    [Theory]
    [InlineData("metSherma ")]
    [InlineData("MetSherma")]
    [InlineData("hasDash")]
    [InlineData(null)]
    [InlineData("")]
    public void DialoguePolicy_RejectsInvalidNames(string? name)
    {
        Assert.False(SharedDialogueFlagPolicy.IsAllowed(name));
    }
}