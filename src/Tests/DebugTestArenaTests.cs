using System.Numerics;
using Brutal.GlfwApi;
using Starforge.Client;
using GameShared.Debugging;
using Xunit;

namespace Starforge.Tests;

public sealed class DebugTestArenaTests
{
    [Fact]
    public void Arena_ContainsValidFloorWallsDistanceGatesAndImpactPanels()
    {
        IReadOnlyList<DebugArenaPrimitive> primitives = DebugTestArena.Primitives;

        Assert.Contains(primitives, primitive => primitive.Id == "arena_floor");
        Assert.Contains(primitives, primitive => primitive.Id == "arena_wall_west");
        Assert.Contains(primitives, primitive => primitive.Id == "arena_wall_east");
        Assert.Contains(primitives, primitive => primitive.Id == "arena_wall_north");
        Assert.Contains(primitives, primitive => primitive.Id == "arena_wall_south");

        foreach (int distance in new[] { 10, 20, 30, 40 })
            Assert.Contains(primitives, primitive => primitive.Id == $"gate_{distance}m_top");

        Assert.Contains(primitives, primitive => primitive.Id == "impact_wall_thin_025m");
        Assert.Contains(primitives, primitive => primitive.Id == "impact_wall_medium_1m");
        Assert.Contains(primitives, primitive => primitive.Id == "impact_wall_heavy_2m");
        Assert.Contains(primitives, primitive => primitive.Id == "test_ramp");

        Assert.All(primitives, primitive => Assert.True(primitive.IsValid, primitive.Id));
        Assert.Equal(primitives.Count, primitives.Select(primitive => primitive.Id).Distinct().Count());
        Assert.True(DebugTestArena.ObstacleCount >= 10);
    }

    [Fact]
    public void InputState_EscapeRequestsCancellationWithoutClosingWindow()
    {
        var input = new InputState();
        input.OnKey(GlfwKey.Escape, GlfwKeyAction.Press);
        Assert.True(input.ConsumeCancelAction());
        Assert.False(input.ConsumeCancelAction());
    }

    [Fact]
    public void InputState_ExposesConsumableDeveloperConsoleHotkey()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.F2, GlfwKeyAction.Press);

        Assert.True(input.ConsumeToggleDeveloperConsole());
        Assert.False(input.ConsumeToggleDeveloperConsole());
    }

    [Fact]
    public void AppendDrawItems_AddsArenaGeometryAndAllSpeedometerSegments()
    {
        var drawItems = new List<DrawItem>();

        DebugTestArena.AppendDrawItems(Matrix4x4.Identity, drawItems, 120f);

        Assert.Equal(DebugTestArena.Primitives.Count + DebugTestArena.SpeedometerSegmentCount, drawItems.Count);
        Assert.All(drawItems, item => Assert.Equal(0, item.MeshId));
    }

    [Fact]
    public void InputState_ExposesConsumableDebugArenaAndTelemetryHotkeys()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.F3, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.F4, GlfwKeyAction.Press);

        Assert.True(input.ConsumeToggleDebugArena());
        Assert.True(input.ConsumeToggleDebugTelemetry());
        Assert.False(input.ConsumeToggleDebugArena());
        Assert.False(input.ConsumeToggleDebugTelemetry());
    }
}
