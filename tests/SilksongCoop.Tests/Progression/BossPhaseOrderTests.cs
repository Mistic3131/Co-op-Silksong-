using System.Collections.Generic;
using SilksongCoop.Core.Progression;
using Xunit;

namespace SilksongCoop.Tests;

public sealed class BossPhaseOrderTests
{
    private static IReadOnlyDictionary<string, IReadOnlyCollection<string>> Graph(
        params (string From, string[] To)[] edges)
    {
        var graph = new Dictionary<string, IReadOnlyCollection<string>>();
        foreach (var edge in edges)
            graph[edge.From] = edge.To;
        return graph;
    }

    [Fact]
    public void Chain_ForwardTransitionsAreFurther_BackwardAreNot()
    {
        var transitions = Graph(
            ("a", new[] { "b" }),
            ("b", new[] { "c" }));

        Assert.True(BossPhaseOrder.IsFurther("c", "a", transitions));
        Assert.False(BossPhaseOrder.IsFurther("a", "c", transitions));
        Assert.True(BossPhaseOrder.IsFurther("b", "a", transitions));
        Assert.True(BossPhaseOrder.IsFurther("c", "b", transitions));
        Assert.False(BossPhaseOrder.IsFurther("b", "c", transitions));
        Assert.False(BossPhaseOrder.IsFurther("a", "b", transitions));
    }

    [Fact]
    public void Cycle_BothDirectionsAreNotFurther()
    {
        var transitions = Graph(
            ("a", new[] { "b" }),
            ("b", new[] { "a" }));

        Assert.False(BossPhaseOrder.IsFurther("a", "b", transitions));
        Assert.False(BossPhaseOrder.IsFurther("b", "a", transitions));
    }

    [Fact]
    public void Branches_SiblingsAreNotFurtherThanEachOther()
    {
        var transitions = Graph(
            ("a", new[] { "b", "c" }));

        Assert.False(BossPhaseOrder.IsFurther("b", "c", transitions));
        Assert.False(BossPhaseOrder.IsFurther("c", "b", transitions));

        Assert.True(BossPhaseOrder.IsFurther("b", "a", transitions));
        Assert.True(BossPhaseOrder.IsFurther("c", "a", transitions));
    }

    [Fact]
    public void EqualEmptyOrNullTransitions_ReturnFalse()
    {
        var transitions = Graph(("a", new[] { "b" }));

        Assert.False(BossPhaseOrder.IsFurther("a", "a", transitions));
        Assert.False(BossPhaseOrder.IsFurther("", "a", transitions));
        Assert.False(BossPhaseOrder.IsFurther("a", "", transitions));
        Assert.False(BossPhaseOrder.IsFurther(null, "a", transitions));
        Assert.False(BossPhaseOrder.IsFurther("a", null, transitions));
        Assert.False(BossPhaseOrder.IsFurther("", "", transitions));
        Assert.False(BossPhaseOrder.IsFurther("b", "a", null));
        Assert.False(BossPhaseOrder.Reaches("a", "b", null));
    }

    [Fact]
    public void TargetOnlyPresentAsDestination_StillWorks()
    {
        var transitions = Graph(("a", new[] { "z" }));

        Assert.True(BossPhaseOrder.IsFurther("z", "a", transitions));
        Assert.False(BossPhaseOrder.IsFurther("a", "z", transitions));
        Assert.True(BossPhaseOrder.Reaches("a", "z", transitions));
        Assert.False(BossPhaseOrder.Reaches("z", "a", transitions));
    }
}