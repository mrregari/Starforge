using System.Numerics;
using System.Text.Json;
using Engine.Camera;
using Engine.Prototypes;
using Engine.Structures;
using GameShared.Content;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BuilderEditorTests
{
    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: block_core
            name: Core
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "100"
                  isCore: "true"
                  buildable: "false"
            """);
        prototypes.LoadYaml("""
            id: block_hull
            name: Hull
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "50"
                  buildable: "true"
            """);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        return BlockRegistry.Build(prototypes, factories);
    }

    [Fact]
    public void FreeCamera_OrbitsAroundTargetAndKeepsDistance()
    {
        var target = new Vector3(4f, -2f, 7f);
        var camera = new FreeCamera { MouseSensitivity = 0.01f };
        camera.BeginOrbit(target, 15f);

        camera.Rotate(30f, -12f);

        Assert.True(camera.IsOrbiting);
        Assert.Equal(target, camera.OrbitTarget);
        Assert.InRange(Vector3.Distance(camera.Position, target), 14.999f, 15.001f);
        Assert.InRange(Vector3.Distance(camera.Forward, Vector3.Normalize(target - camera.Position)), 0f, 0.0001f);
    }

    [Fact]
    public void FreeCamera_ZoomChangesOrbitDistanceWithoutMovingTarget()
    {
        var target = new Vector3(1f, 2f, 3f);
        var camera = new FreeCamera();
        camera.BeginOrbit(target, 20f);

        camera.Zoom(1f);

        Assert.Equal(target, camera.OrbitTarget);
        Assert.True(camera.OrbitDistance < 20f);
        Assert.InRange(Vector3.Distance(camera.Position, target), camera.OrbitDistance - 0.001f, camera.OrbitDistance + 0.001f);
    }

    [Fact]
    public void InputState_CapturesSelectionModifiersAtClickTime()
    {
        var input = new Starforge.Client.InputState();
        input.OnKey(Brutal.GlfwApi.GlfwKey.LeftShift, Brutal.GlfwApi.GlfwKeyAction.Press);
        input.OnKey(Brutal.GlfwApi.GlfwKey.LeftControl, Brutal.GlfwApi.GlfwKeyAction.Press);
        input.OnMouseButton(Brutal.GlfwApi.GlfwMouseButton.Middle, Brutal.GlfwApi.GlfwButtonAction.Press);
        input.OnKey(Brutal.GlfwApi.GlfwKey.LeftShift, Brutal.GlfwApi.GlfwKeyAction.Release);
        input.OnKey(Brutal.GlfwApi.GlfwKey.LeftControl, Brutal.GlfwApi.GlfwKeyAction.Release);

        Assert.True(input.ConsumeSelectClick(out bool group, out bool additive));
        Assert.True(group);
        Assert.True(additive);
        Assert.False(input.ConsumeSelectClick(out _, out _));
    }

    [Fact]
    public void FreeCamera_ClampsZoomAndPitchToFiniteOrbit()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 10f);

        camera.Zoom(10_000f);
        Assert.Equal(3f, camera.OrbitDistance, 3);

        camera.Zoom(-10_000f);
        Assert.Equal(250f, camera.OrbitDistance, 3);

        camera.Rotate(0f, -100_000f);
        Assert.InRange(camera.Pitch, -1.553344f, 1.553344f);
        Assert.True(float.IsFinite(camera.Position.X));
        Assert.True(float.IsFinite(camera.Position.Y));
        Assert.True(float.IsFinite(camera.Position.Z));
    }

    [Fact]
    public void BlockStructure_PlacesConnectedBatchAtomically()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        bool placed = structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (5, 3, 3, hull),
        ]);

        Assert.True(placed);
        Assert.Equal(3, structure.Stats.BlockCount);
        Assert.True(structure.IsConnected(4, 3, 3));
        Assert.True(structure.IsConnected(5, 3, 3));
    }

    [Fact]
    public void BlockStructure_RollsBackDisconnectedBatch()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        bool placed = structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (6, 3, 3, hull),
        ]);

        Assert.False(placed);
        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.True(structure.Grid.GetBlock(4, 3, 3).IsAir);
        Assert.True(structure.Grid.GetBlock(6, 3, 3).IsAir);
    }

    [Fact]
    public void BlockStructure_RejectsInvalidBatchWithoutPartialChanges()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        Assert.False(structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (4, 3, 3, hull),
        ]));
        Assert.False(structure.TryPlaceBlocks([
            (3, 3, 3, hull),
        ]));
        Assert.False(structure.TryPlaceBlocks([
            (99, 3, 3, hull),
        ]));

        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.True(structure.Grid.GetBlock(4, 3, 3).IsAir);
    }

    [Fact]
    public void ClientBlockBatchCommand_ValidatesAndRoundTrips()
    {
        var message = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            23,
            [new BlockEdit(3, 4, 5, 0), new BlockEdit(4, 4, 5, 0)]);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ClientBlockBatchCommand restored = JsonSerializer.Deserialize<ClientBlockBatchCommand>(json, options)!;

        Assert.True(restored.IsValid);
        Assert.Equal(message.Type, restored.Type);
        Assert.Equal(message.RequestId, restored.RequestId);
        Assert.Equal(message.Edits, restored.Edits);
        Assert.False((message with { RequestId = 0 }).IsValid);
        Assert.False((message with { Edits = [] }).IsValid);
        Assert.False((message with { Edits = [new BlockEdit(1, 1, 1, 0), new BlockEdit(2, 1, 1, 1)] }).IsValid);
    }
}
