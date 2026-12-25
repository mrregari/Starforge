using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Components;
using GameShared.Networking;
using GameShared.Systems;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BuilderSpatialEditCommandServiceTests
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
                  buildable: "true"
                  canResize: "true"
            """);

        prototypes.LoadYaml("""
            id: reinforced_hull
            name: Reinforced Hull
            components:
              - type: shipBlock
                properties:
                  mass: "3"
                  maxHealth: "200"
                  buildable: "true"
                  canResize: "true"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure() =>
        new("builder-spatial-edit-test", 5, 5, 5, CreateRegistry());

    private static ClientSpatialBlockPlaceCommand CreateValidPlaceCommand(BlockStructure world)
    {
        var geometry = new BlockInstanceGeometry(
            world.CellToLocal(world.Core.X + 1, world.Core.Y, world.Core.Z),
            BlockDimensions.Unit,
            Quaternion.Identity);
        var placement = new SpatialBlockPlacement(
            world.Registry.Get("hull").Id,
            geometry);
        return new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 1,
            Placements: [SpatialBlockPlacementData.From(placement)]);
    }

    private static SpatialBlock PlaceOneBlock(BlockStructure world)
    {
        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecutePlace(world, CreateValidPlaceCommand(world));
        Assert.True(result.Accepted, result.Message);
        return Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id);
    }

    [Fact]
    public void ExecutePlace_ValidatesAndPlacesSupportedFreeformBlock()
    {
        BlockStructure world = CreateStructure();
        ClientSpatialBlockPlaceCommand command = CreateValidPlaceCommand(world);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecutePlace(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains("Размещено свободных блоков: 1", result.Message, StringComparison.Ordinal);
        SpatialBlock placed = Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id);
        SpatialBlock core = Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("core").Id);
        Assert.True(placed.Geometry.TouchesFace(core.Geometry));
    }

    [Fact]
    public void ExecutePlace_RejectsInvalidRotationWithoutChangingWorld()
    {
        BlockStructure world = CreateStructure();
        ClientSpatialBlockPlaceCommand valid = CreateValidPlaceCommand(world);
        SpatialBlockPlacementData invalidPlacement = valid.Placements![0] with
        {
            RotationW = 0f
        };
        var command = valid with { Placements = [invalidPlacement] };
        int before = world.EnumerateSpatialBlocks().Count();

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecutePlace(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда размещения свободных блоков.", result.Message);
        Assert.Equal(before, world.EnumerateSpatialBlocks().Count());
    }

    [Fact]
    public void ExecuteResize_ChangesDimensionsWhilePreservingSupportContact()
    {
        BlockStructure world = CreateStructure();
        SpatialBlock placed = PlaceOneBlock(world);
        var command = new ClientSpatialBlockResizeCommand(
            NetworkMessageTypes.ResizeSpatialBlock,
            RequestId: 2,
            InstanceId: placed.InstanceId,
            Face: SpatialBlockFace.PositiveX,
            SizeX: 1.5f,
            SizeY: 1f,
            SizeZ: 1f);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteResize(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.True(world.TryGetSpatialBlock(placed.InstanceId, out SpatialBlock resized));
        Assert.Equal(new Vector3(1.5f, 1f, 1f), resized.Geometry.Dimensions.Value);
        SpatialBlock core = Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("core").Id);
        Assert.True(resized.Geometry.TouchesFace(core.Geometry));
    }

    [Fact]
    public void ExecuteResize_RejectsInvalidFaceWithoutChangingDimensions()
    {
        BlockStructure world = CreateStructure();
        SpatialBlock placed = PlaceOneBlock(world);
        var command = new ClientSpatialBlockResizeCommand(
            NetworkMessageTypes.ResizeSpatialBlock,
            RequestId: 3,
            InstanceId: placed.InstanceId,
            Face: (SpatialBlockFace)int.MaxValue,
            SizeX: 1.5f,
            SizeY: 1f,
            SizeZ: 1f);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteResize(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда изменения размера свободного блока.", result.Message);
        Assert.True(world.TryGetSpatialBlock(placed.InstanceId, out SpatialBlock unchanged));
        Assert.Equal(Vector3.One, unchanged.Geometry.Dimensions.Value);
    }
    private static SpatialBlock PlaceFreeformAt(BlockStructure world, Vector3 center)
    {
        var placement = new SpatialBlockPlacement(
            world.Registry.Get("hull").Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity));
        var command = new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 20,
            Placements: [SpatialBlockPlacementData.From(placement)]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecutePlace(world, command);
        Assert.True(result.Accepted, result.Message);
        return Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id
            && Vector3.DistanceSquared(block.Geometry.Center, center) < 1e-6f);
    }

    [Fact]
    public void ExecuteRemove_RemovesSelectedFreeformBlockAndDisconnectedChildren()
    {
        BlockStructure world = CreateStructure();
        Vector3 firstCenter = world.CellToLocal(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Vector3 childCenter = world.CellToLocal(world.Core.X + 2, world.Core.Y, world.Core.Z);
        SpatialBlock first = PlaceFreeformAt(world, firstCenter);
        SpatialBlock child = PlaceFreeformAt(world, childCenter);

        var command = new ClientSpatialBlockRemoveCommand(
            NetworkMessageTypes.RemoveSpatialBlocks,
            RequestId: 21,
            InstanceIds: [first.InstanceId]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteRemove(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains("Удалено свободных блоков и отсоединённых частей: 2", result.Message, StringComparison.Ordinal);
        Assert.False(world.TryGetSpatialBlock(first.InstanceId, out _));
        Assert.False(world.TryGetSpatialBlock(child.InstanceId, out _));
        Assert.True(world.EnumerateSpatialBlocks().Any(block =>
            block.Block.Id == world.Registry.Get("core").Id));
        Assert.False(world.IsDestroyed);
    }

    [Fact]
    public void ExecuteRemove_RejectsUnknownInstanceWithoutChangingStructure()
    {
        BlockStructure world = CreateStructure();
        SpatialBlock placed = PlaceOneBlock(world);
        var command = new ClientSpatialBlockRemoveCommand(
            NetworkMessageTypes.RemoveSpatialBlocks,
            RequestId: 22,
            InstanceIds: [long.MaxValue]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteRemove(world, command);

        Assert.False(result.Accepted);
        Assert.Equal(
            "Удаление отклонено: экземпляры не существуют, выбрано ядро/legacy-блок или структура потеряет допустимое состояние.",
            result.Message);
        Assert.True(world.TryGetSpatialBlock(placed.InstanceId, out _));
    }

    [Fact]
    public void ExecuteMixedRemove_RemovesLegacyAndFreeformSelectionAtomically()
    {
        BlockStructure world = CreateStructure();
        SpatialBlock placed = PlaceOneBlock(world);
        var legacyCell = new BlockCell(world.Core.X, world.Core.Y + 1, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        var command = new ClientMixedBlockRemoveCommand(
            NetworkMessageTypes.RemoveMixedBlocks,
            RequestId: 23,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [placed.InstanceId]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMixedRemove(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains("Удалено блоков: 2", result.Message, StringComparison.Ordinal);
        Assert.True(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(world.TryGetSpatialBlock(placed.InstanceId, out _));
        Assert.True(world.EnumerateSpatialBlocks().Any(block =>
            block.Block.Id == world.Registry.Get("core").Id));
        Assert.False(world.IsDestroyed);
    }

    [Fact]
    public void ExecuteMixedRemove_RejectsInvalidSpatialIdWithoutRemovingLegacySelection()
    {
        BlockStructure world = CreateStructure();
        SpatialBlock placed = PlaceOneBlock(world);
        var legacyCell = new BlockCell(world.Core.X, world.Core.Y + 1, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        var command = new ClientMixedBlockRemoveCommand(
            NetworkMessageTypes.RemoveMixedBlocks,
            RequestId: 24,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [long.MaxValue]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMixedRemove(world, command);

        Assert.False(result.Accepted);
        Assert.Equal(
            "Удаление отклонено: выбранные экземпляры изменились или содержат ядро.",
            result.Message);
        Assert.False(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(world.TryGetSpatialBlock(placed.InstanceId, out _));
    }


    private static SpatialBlockPlacementData CreatePlacementData(BlockStructure world, Vector3 center)
    {
        var placement = new SpatialBlockPlacement(
            world.Registry.Get("hull").Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity));
        return SpatialBlockPlacementData.From(placement);
    }

    [Fact]
    public void ExecuteMixedPlace_AppliesLegacyAndSpatialBlocksAsOneConnectedGroup()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            RequestId: 30,
            LegacyEdits: [new BlockEdit(
                legacyCell.X,
                legacyCell.Y,
                legacyCell.Z,
                world.Registry.Get("hull").Id)],
            SpatialPlacements: [CreatePlacementData(world, new Vector3(0f, 1f, 0f))]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMixedPlace(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("Смешанно размещено блоков: 2.", result.Message);
        Assert.Equal(world.Registry.Get("hull").Id, world.Grid.GetBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        SpatialBlock spatial = Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id
            && Vector3.DistanceSquared(block.Geometry.Center, new Vector3(0f, 1f, 0f)) < 1e-6f);
        SpatialBlock core = Assert.Single(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("core").Id);
        Assert.True(spatial.Geometry.TouchesFace(core.Geometry));
        Assert.False(world.IsDestroyed);
    }

    [Fact]
    public void ExecuteMixedPlace_RejectsOverlapWithoutLeavingHalfTheGroup()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Vector3 overlappingCenter = world.CellToLocal(
            legacyCell.X, legacyCell.Y, legacyCell.Z);
        var command = new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            RequestId: 31,
            LegacyEdits: [new BlockEdit(
                legacyCell.X,
                legacyCell.Y,
                legacyCell.Z,
                world.Registry.Get("hull").Id)],
            SpatialPlacements: [CreatePlacementData(world, overlappingCenter)]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMixedPlace(world, command);

        Assert.False(result.Accepted);
        Assert.Equal(
            "Смешанная вставка отклонена: проверь размеры, коллизии и связность всей группы.",
            result.Message);
        Assert.True(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.DoesNotContain(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id);
        Assert.False(world.IsDestroyed);
    }

    [Fact]
    public void ExecuteMixedPlace_RejectsMalformedCommandWithoutChangingStructure()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            RequestId: 0,
            LegacyEdits: [new BlockEdit(
                legacyCell.X,
                legacyCell.Y,
                legacyCell.Z,
                world.Registry.Get("hull").Id)],
            SpatialPlacements: [CreatePlacementData(world, new Vector3(0f, 1f, 0f))]);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMixedPlace(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная команда смешанной вставки.", result.Message);
        Assert.True(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.DoesNotContain(world.EnumerateSpatialBlocks(), block =>
            block.Block.Id == world.Registry.Get("hull").Id);
    }


    [Fact]
    public void ExecuteBatchEdit_PlacesConnectedLegacyBlockGroup()
    {
        BlockStructure world = CreateStructure();
        var cell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 40,
            Edits: [new BlockEdit(cell.X, cell.Y, cell.Z, world.Registry.Get("hull").Id)]);

        BuilderBatchEditCommandResult result =
            BuilderBatchEditCommandService.Execute(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("Вставлено блоков: 1.", result.Message);
        Assert.Equal(world.Registry.Get("hull").Id, world.Grid.GetBlock(cell.X, cell.Y, cell.Z).Id);
        Assert.True(world.IsConnected(cell.X, cell.Y, cell.Z));
    }

    [Fact]
    public void ExecuteBatchEdit_RemovesLegacyBlockGroup()
    {
        BlockStructure world = CreateStructure();
        var cell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        var command = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 41,
            Edits: [new BlockEdit(cell.X, cell.Y, cell.Z, BlockId: 0)]);

        BuilderBatchEditCommandResult result =
            BuilderBatchEditCommandService.Execute(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("Удалено блоков: 1.", result.Message);
        Assert.True(world.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
        Assert.False(world.IsDestroyed);
    }

    [Fact]
    public void ExecuteBatchEdit_RejectsDuplicateCoordinatesWithoutPartialPlacement()
    {
        BlockStructure world = CreateStructure();
        var cell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        ushort hullId = world.Registry.Get("hull").Id;
        var command = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 42,
            Edits:
            [
                new BlockEdit(cell.X, cell.Y, cell.Z, hullId),
                new BlockEdit(cell.X, cell.Y, cell.Z, hullId)
            ]);

        BuilderBatchEditCommandResult result =
            BuilderBatchEditCommandService.Execute(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Пакет содержит координаты вне сетки или повторяющиеся ячейки.", result.Message);
        Assert.True(world.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
    }

    [Fact]
    public void ExecuteBatchEdit_RejectsMixedInsertAndRemoveWithoutChangingWorld()
    {
        BlockStructure world = CreateStructure();
        var cell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        var command = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 43,
            Edits:
            [
                new BlockEdit(cell.X, cell.Y, cell.Z, world.Registry.Get("hull").Id),
                new BlockEdit(cell.X, cell.Y, cell.Z + 1, BlockId: 0)
            ]);

        BuilderBatchEditCommandResult result =
            BuilderBatchEditCommandService.Execute(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Некорректная пакетная команда редактора.", result.Message);
        Assert.True(world.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
        Assert.True(world.Grid.GetBlock(cell.X, cell.Y, cell.Z + 1).IsAir);
    }

    [Fact]
    public void ExecuteBatchEdit_RejectsRemovingCore()
    {
        BlockStructure world = CreateStructure();
        var core = new BlockCell(world.Core.X, world.Core.Y, world.Core.Z);
        var command = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 44,
            Edits: [new BlockEdit(core.X, core.Y, core.Z, BlockId: 0)]);

        BuilderBatchEditCommandResult result =
            BuilderBatchEditCommandService.Execute(world, command);

        Assert.False(result.Accepted);
        Assert.Equal(
            "Удаление отклонено: одна из ячеек пуста или содержит ядро корабля.",
            result.Message);
        Assert.False(world.Grid.GetBlock(core.X, core.Y, core.Z).IsAir);
        Assert.False(world.IsDestroyed);
    }


    private static SpatialBlockPlacement MakePlacement(BlockStructure world, Vector3 center) =>
        new(
            world.Registry.Get("hull").Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity));

    [Fact]
    public void ExecuteReplaceBlockTypes_ReplacesMixedSelectionWithOneUndoTransaction()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(world.TryPlaceSpatialBlocks(
            [MakePlacement(world, Vector3.UnitY)],
            out long[] spatialIds));
        long spatialId = Assert.Single(spatialIds);
        ushort replacementId = world.Registry.Get("reinforced_hull").Id;

        var command = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes,
            RequestId: 50,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [spatialId],
            ReplacementBlockId: replacementId);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteReplaceBlockTypes(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(replacementId, world.Grid.GetBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        Assert.True(world.TryGetSpatialBlock(spatialId, out SpatialBlock replaced));
        Assert.Equal(replacementId, replaced.Block.Id);
        Assert.True(world.UndoBuilderEdit());
        Assert.Equal(world.Registry.Get("hull").Id, world.Grid.GetBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        Assert.True(world.TryGetSpatialBlock(spatialId, out SpatialBlock restored));
        Assert.Equal(world.Registry.Get("hull").Id, restored.Block.Id);
    }

    [Fact]
    public void ExecuteReplaceBlockTypes_RejectsUnknownReplacementWithoutMutation()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Block before = world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z);

        var command = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes,
            RequestId: 51,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [],
            ReplacementBlockId: ushort.MaxValue);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteReplaceBlockTypes(world, command);

        Assert.False(result.Accepted);
        Assert.Equal(before, world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z));
        Assert.False(world.CanUndoBuilderEdit);
    }

    [Fact]
    public void ExecuteMirror_ReflectsMixedLegacyAndSpatialSelectionAndCanUndo()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(world.TryPlaceSpatialBlocks(
            [
                MakePlacement(world, Vector3.UnitY),
                MakePlacement(world, new Vector3(1f, 1f, 0f))
            ],
            out long[] spatialIds));
        long supportId = spatialIds[0];
        long selectedId = spatialIds[1];

        var command = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            RequestId: 52,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [selectedId],
            PlaneNormalX: 1f,
            PlaneNormalY: 0f,
            PlaneNormalZ: 0f,
            PlaneOffset: 0f);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMirror(world, command);

        Assert.True(result.Accepted, result.Message);
        Assert.True(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(world.TryGetSpatialBlock(selectedId, out SpatialBlock mirrored));
        Assert.Equal(new Vector3(-1f, 1f, 0f), mirrored.Geometry.Center);
        Assert.True(world.TryGetSpatialBlock(supportId, out SpatialBlock support));
        Assert.Equal(Vector3.UnitY, support.Geometry.Center);
        Assert.Equal(0, world.Stats.DisconnectedCount);

        Assert.True(world.UndoBuilderEdit());
        Assert.False(world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(world.TryGetSpatialBlock(selectedId, out SpatialBlock restored));
        Assert.Equal(new Vector3(1f, 1f, 0f), restored.Geometry.Center);
        Assert.Equal(0, world.Stats.DisconnectedCount);
    }

    [Fact]
    public void ExecuteMirror_RejectsInvalidPlaneWithoutChangingSelection()
    {
        BlockStructure world = CreateStructure();
        var legacyCell = new BlockCell(world.Core.X + 1, world.Core.Y, world.Core.Z);
        Assert.True(world.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Block before = world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z);

        var command = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            RequestId: 53,
            LegacyCells: [legacyCell],
            SpatialInstanceIds: [],
            PlaneNormalX: float.NaN,
            PlaneNormalY: 0f,
            PlaneNormalZ: 0f,
            PlaneOffset: 0f);

        BuilderSpatialEditCommandResult result =
            BuilderSpatialEditCommandService.ExecuteMirror(world, command);

        Assert.False(result.Accepted);
        Assert.Equal("Запрос зеркалирования содержит некорректное выделение или плоскость.", result.Message);
        Assert.Equal(before, world.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z));
        Assert.False(world.CanUndoBuilderEdit);
    }


}
