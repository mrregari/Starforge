using Engine.Prototypes;
using Engine.Structures;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Systems;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BuilderTransformCommandServiceTests
{
    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            name: Core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
                  canResize: "false"
            """);
        prototypes.LoadYaml("""
            id: hull
            name: Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
            """);

        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure()
    {
        var structure = new BlockStructure("builder-transform-test", 5, 5, 5, CreateRegistry());
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1,
            structure.Core.Y,
            structure.Core.Z,
            "hull"));
        return structure;
    }

    [Fact]
    public void ExecuteMove_ValidatesAndAppliesLegacyBlockTranslation()
    {
        BlockStructure world = CreateStructure();
        var source = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientBlockMoveCommand(
            NetworkMessageTypes.MoveBlocks,
            RequestId: 1,
            Sources: [source],
            DeltaX: -2,
            DeltaY: 0,
            DeltaZ: 0);

        BuilderTransformCommandResult result =
            BuilderTransformCommandService.ExecuteMove(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains("Перемещено блоков: 1", result.Message, StringComparison.Ordinal);
        Assert.True(world.Grid.GetBlock(source.X, source.Y, source.Z).IsAir);
        Assert.False(world.Grid.GetBlock(source.X - 2, source.Y, source.Z).IsAir);
    }

    [Fact]
    public void ExecuteMove_RejectsMalformedCommandWithoutChangingStructure()
    {
        BlockStructure world = CreateStructure();
        var source = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        BlockCell[] before = CaptureOccupiedCells(world);
        var command = new ClientBlockMoveCommand(
            NetworkMessageTypes.MoveBlocks,
            RequestId: 0,
            Sources: [source],
            DeltaX: 0,
            DeltaY: 0,
            DeltaZ: 0);

        BuilderTransformCommandResult result =
            BuilderTransformCommandService.ExecuteMove(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда переноса.", result.Message);
        BlockCell[] after = CaptureOccupiedCells(world);
        Assert.Equal(before, after);
    }

    [Fact]
    public void ExecuteRotate_AppliesQuarterTurnAroundExplicitPivot()
    {
        BlockStructure world = CreateStructure();
        var pivot = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var source = new BlockCell(world.Core.X + 2, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(source.X, source.Y, source.Z, "hull"));
        var command = new ClientBlockRotateCommand(
            NetworkMessageTypes.RotateBlocks,
            RequestId: 2,
            Sources: [pivot, source],
            Pivot: pivot,
            Axis: BlockRotationAxis.Z,
            QuarterTurns: 1);

        BuilderTransformCommandResult result =
            BuilderTransformCommandService.ExecuteRotate(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.True(world.Grid.GetBlock(source.X, source.Y, source.Z).IsAir);
        Assert.False(world.Grid.GetBlock(world.Core.X + 1, world.Core.Y + 1, world.Core.Z).IsAir);
    }

    [Fact]
    public void ExecuteMixedMove_RejectsEmptyMixedSelection()
    {
        BlockStructure world = CreateStructure();
        var command = new ClientMixedBlockMoveCommand(
            NetworkMessageTypes.MoveMixedBlocks,
            RequestId: 3,
            LegacySources: [],
            SpatialInstanceIds: [],
            DeltaX: 1,
            DeltaY: 0,
            DeltaZ: 0);

        BuilderTransformCommandResult result =
            BuilderTransformCommandService.ExecuteMixedMove(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда смешанного перемещения.", result.Message);
    }

    [Fact]
    public void ExecuteMixedRotate_RejectsInvalidPivotSelection()
    {
        BlockStructure world = CreateStructure();
        var source = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientMixedBlockRotateCommand(
            NetworkMessageTypes.RotateMixedBlocks,
            RequestId: 4,
            LegacySources: [source],
            SpatialInstanceIds: [],
            Pivot: new BlockCell(world.Core.X, world.Core.Y, world.Core.Z),
            Axis: BlockRotationAxis.Z,
            QuarterTurns: 1);

        BuilderTransformCommandResult result =
            BuilderTransformCommandService.ExecuteMixedRotate(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда смешанного поворота.", result.Message);
    }
    private static BlockCell[] CaptureOccupiedCells(BlockStructure world)
    {
        var occupied = new List<BlockCell>();
        for (int z = 0; z < world.Grid.SizeZ; z++)
        for (int y = 0; y < world.Grid.SizeY; y++)
        for (int x = 0; x < world.Grid.SizeX; x++)
        {
            if (!world.Grid.GetBlock(x, y, z).IsAir)
                occupied.Add(new BlockCell(x, y, z));
        }

        return occupied
            .OrderBy(cell => cell.X)
            .ThenBy(cell => cell.Y)
            .ThenBy(cell => cell.Z)
            .ToArray();
    }


}
