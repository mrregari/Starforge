using System.Numerics;
using Engine.Parameters;

namespace Engine.Structures;

/// <summary>
/// Атомарные трансформации смешанной группы: обычные grid-ячейки и свободные OBB-блоки.
/// Snapshot включает параметры, adaptive voxel trees и spatial geometry; проверяется итоговая
/// конструкция целиком, поэтому перемещение обеих частей группы может проходить через исходные
/// позиции друг друга без ложного конфликта промежуточного состояния.
/// </summary>
public partial class BlockStructure
{
    /// <summary>Проверяет смешанный перенос без добавления записи в Undo/Redo и без изменения результата.</summary>
    public bool CanMoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        int deltaX,
        int deltaY,
        int deltaZ)
    {
        if (!TryValidateMixedSources(legacySources, spatialInstanceIds)
            || (deltaX == 0 && deltaY == 0 && deltaZ == 0))
            return false;

        lock (_builderHistoryLock)
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            if (!TryCreateMixedMoveSnapshot(
                before, legacySources, spatialInstanceIds, deltaX, deltaY, deltaZ,
                out BuilderEditSnapshot candidate))
                return false;

            bool valid = TryApplyBuilderEditSnapshot(candidate);
            if (!TryApplyBuilderEditSnapshot(before))
                throw new InvalidOperationException("Не удалось восстановить исходную конструкцию после preview смешанного переноса.");

            return valid;
        }
    }

    /// <summary>
    /// Выполняет mixed grid+OBB перенос как одну строительную транзакцию и одну запись Undo.
    /// Grid двигается на целые ячейки; OBB получает тот же метрический вектор.
    /// </summary>
    public bool TryMoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        int deltaX,
        int deltaY,
        int deltaZ)
    {
        if (!TryValidateMixedSources(legacySources, spatialInstanceIds)
            || (deltaX == 0 && deltaY == 0 && deltaZ == 0))
            return false;

        return TryExecuteBuilderEdit(() =>
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            return TryCreateMixedMoveSnapshot(
                    before, legacySources, spatialInstanceIds, deltaX, deltaY, deltaZ,
                    out BuilderEditSnapshot candidate)
                && TryApplyBuilderEditSnapshot(candidate);
        });
    }

    /// <summary>Проверяет смешанный поворот legacy+OBB вокруг pivot-ячейки без записи в историю.</summary>
    public bool CanRotateMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        if (!TryValidateMixedSources(legacySources, spatialInstanceIds)
            || !IsValidMixedRotation(legacySources, pivot, axis, quarterTurns))
            return false;

        lock (_builderHistoryLock)
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            if (!TryCreateMixedRotationSnapshot(
                before, legacySources, spatialInstanceIds, pivot, axis, quarterTurns,
                out BuilderEditSnapshot candidate))
                return false;

            bool valid = TryApplyBuilderEditSnapshot(candidate);
            if (!TryApplyBuilderEditSnapshot(before))
                throw new InvalidOperationException("Не удалось восстановить исходную конструкцию после preview смешанного поворота.");

            return valid;
        }
    }

    /// <summary>
    /// Выполняет смешанный поворот одной транзакцией. Pivot — legacy ячейка, поэтому grid
    /// остаётся целочисленным; выбранные OBB поворачиваются вокруг её геометрического центра.
    /// Adaptive trees, block parameters, здоровье и orientation parameters перемещаются вместе.
    /// </summary>
    public bool TryRotateMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        if (!TryValidateMixedSources(legacySources, spatialInstanceIds)
            || !IsValidMixedRotation(legacySources, pivot, axis, quarterTurns))
            return false;

        return TryExecuteBuilderEdit(() =>
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            return TryCreateMixedRotationSnapshot(
                    before, legacySources, spatialInstanceIds, pivot, axis, quarterTurns,
                    out BuilderEditSnapshot candidate)
                && TryApplyBuilderEditSnapshot(candidate);
        });
    }

    private bool TryValidateMixedSources(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds)
    {
        if (legacySources is null || spatialInstanceIds is null
            || legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > MaximumBatchPlacementCount
            || legacySources.Distinct().Count() != legacySources.Count
            || spatialInstanceIds.Any(id => id <= 0)
            || spatialInstanceIds.Distinct().Count() != spatialInstanceIds.Count)
            return false;

        return true;
    }

    private bool IsValidMixedRotation(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns) =>
        Enum.IsDefined(axis)
        && quarterTurns is >= -3 and <= 3 and not 0
        && legacySources.Contains(pivot)
        && Grid.IsInside(pivot.X, pivot.Y, pivot.Z);

    private bool TryCreateMixedMoveSnapshot(
        BuilderEditSnapshot before,
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        int deltaX,
        int deltaY,
        int deltaZ,
        out BuilderEditSnapshot candidate)
    {
        candidate = before;
        var sourceSet = new HashSet<(int X, int Y, int Z)>(legacySources);
        var cells = before.GridBlocks.ToDictionary(
            block => (block.X, block.Y, block.Z));

        var moves = new Dictionary<(int X, int Y, int Z), (int X, int Y, int Z)>();
        foreach (var source in legacySources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z)
                || source == Core
                || !cells.TryGetValue(source, out BuilderGridBlock block)
                || Registry.Find(block.Block.Id)?.IsCore == true)
                return false;

            var destination = (source.X + deltaX, source.Y + deltaY, source.Z + deltaZ);
            if (!Grid.IsInside(destination.Item1, destination.Item2, destination.Item3)
                || !moves.TryAdd(source, destination))
                return false;
        }

        var remainingCells = new HashSet<(int X, int Y, int Z)>(cells.Keys);
        foreach (var source in sourceSet)
            remainingCells.Remove(source);

        var destinationSet = new HashSet<(int X, int Y, int Z)>();
        foreach (var destination in moves.Values)
        {
            if (remainingCells.Contains(destination) || !destinationSet.Add(destination))
                return false;
        }

        var movedGridBlocks = new List<BuilderGridBlock>(before.GridBlocks.Length);
        foreach (BuilderGridBlock block in before.GridBlocks)
        {
            var source = (block.X, block.Y, block.Z);
            if (!moves.TryGetValue(source, out var destination))
            {
                movedGridBlocks.Add(block);
                continue;
            }

            movedGridBlocks.Add(new BuilderGridBlock(
                destination.X, destination.Y, destination.Z, block.Block));
        }

        var parameters = before.Parameters.Select(state =>
        {
            var source = (state.X, state.Y, state.Z);
            return moves.TryGetValue(source, out var destination)
                ? state with { X = destination.X, Y = destination.Y, Z = destination.Z }
                : state;
        }).ToArray();

        var adaptive = before.AdaptiveBlocks.Select(state =>
        {
            var source = (state.X, state.Y, state.Z);
            return moves.TryGetValue(source, out var destination)
                ? state with { X = destination.X, Y = destination.Y, Z = destination.Z }
                : state;
        }).ToArray();

        var spatialIdSet = new HashSet<long>(spatialInstanceIds);
        var foundSpatialIds = new HashSet<long>();
        Vector3 offset = new(deltaX, deltaY, deltaZ);
        var movedSpatial = new SpatialBlock[before.SpatialBlocks.Length];
        for (int i = 0; i < before.SpatialBlocks.Length; i++)
        {
            SpatialBlock block = before.SpatialBlocks[i];
            if (!spatialIdSet.Contains(block.InstanceId))
            {
                movedSpatial[i] = block;
                continue;
            }

            foundSpatialIds.Add(block.InstanceId);
            Vector3 center = block.Geometry.Center + offset;
            if (!IsFiniteVector(center))
                return false;

            movedSpatial[i] = block with
            {
                Geometry = new BlockInstanceGeometry(
                    center,
                    block.Geometry.Dimensions,
                    block.Geometry.Orientation)
            };
        }

        if (foundSpatialIds.Count != spatialIdSet.Count)
            return false;

        candidate = before with
        {
            GridBlocks = movedGridBlocks.ToArray(),
            SpatialBlocks = movedSpatial,
            Parameters = parameters,
            AdaptiveBlocks = adaptive
        };
        return true;
    }

    private bool TryCreateMixedRotationSnapshot(
        BuilderEditSnapshot before,
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns,
        out BuilderEditSnapshot candidate)
    {
        candidate = before;
        if (!TryGetLegacySpatialBlock(pivot.X, pivot.Y, pivot.Z, out SpatialBlock pivotBlock))
            return false;

        var sourceSet = new HashSet<(int X, int Y, int Z)>(legacySources);
        var cells = before.GridBlocks.ToDictionary(
            block => (block.X, block.Y, block.Z));
        var rotatedCells = new Dictionary<(int X, int Y, int Z), (int X, int Y, int Z)>();

        foreach (var source in legacySources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z)
                || source == Core
                || !cells.TryGetValue(source, out BuilderGridBlock block)
                || Registry.Find(block.Block.Id)?.IsCore == true
                || !TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination)
                || !Grid.IsInside(destination.X, destination.Y, destination.Z))
                return false;

            if (!rotatedCells.TryAdd(source, destination))
                return false;
        }

        var remainingCells = new HashSet<(int X, int Y, int Z)>(cells.Keys);
        foreach (var source in sourceSet)
            remainingCells.Remove(source);

        var destinationSet = new HashSet<(int X, int Y, int Z)>();
        foreach (var destination in rotatedCells.Values)
        {
            if (remainingCells.Contains(destination) || !destinationSet.Add(destination))
                return false;
        }

        var rotatedGrid = new List<BuilderGridBlock>(before.GridBlocks.Length);
        foreach (BuilderGridBlock block in before.GridBlocks)
        {
            var source = (block.X, block.Y, block.Z);
            if (!rotatedCells.TryGetValue(source, out var destination))
            {
                rotatedGrid.Add(block);
                continue;
            }

            rotatedGrid.Add(new BuilderGridBlock(
                destination.X, destination.Y, destination.Z, block.Block));
        }

        var parameterStates = before.Parameters.ToDictionary(
            state => (state.X, state.Y, state.Z));
        var rotatedParameterUpdates = new Dictionary<
            (int X, int Y, int Z), BuilderParameterState>();
        var localRotations = new Dictionary<
            (int X, int Y, int Z), (BlockRotationAxis Axis, int Turns)>();
        Quaternion rotation = Quaternion.CreateFromAxisAngle(
            axis switch
            {
                BlockRotationAxis.X => Vector3.UnitX,
                BlockRotationAxis.Y => Vector3.UnitY,
                BlockRotationAxis.Z => Vector3.UnitZ,
                _ => Vector3.Zero
            },
            quarterTurns * (MathF.PI * 0.5f));

        foreach (var pair in rotatedCells)
        {
            ParameterSet values = new();
            if (parameterStates.TryGetValue(pair.Key, out BuilderParameterState? oldState))
            {
                foreach ((string name, ParameterValue value) in oldState.Values)
                    values.Set(name, value);
            }

            Quaternion previousOrientation = ReadBlockOrientation(values);
            (BlockRotationAxis localAxis, int localTurns) =
                GetLocalRotation(previousOrientation, axis, quarterTurns);
            localRotations[pair.Key] = (localAxis, localTurns);
            WriteBlockOrientation(values, Quaternion.Normalize(rotation * previousOrientation));
            rotatedParameterUpdates[pair.Value] = new BuilderParameterState(
                pair.Value.X,
                pair.Value.Y,
                pair.Value.Z,
                values.Entries.ToArray());
        }

        BuilderParameterState[] rotatedParameters = before.Parameters
            .Where(state => !rotatedCells.ContainsKey((state.X, state.Y, state.Z)))
            .Concat(rotatedParameterUpdates.Values)
            .ToArray();

        var adaptiveUpdates = new Dictionary<
            (int X, int Y, int Z), BuilderAdaptiveState>();
        foreach (BuilderAdaptiveState state in before.AdaptiveBlocks)
        {
            var source = (state.X, state.Y, state.Z);
            if (!rotatedCells.TryGetValue(source, out var destination))
                continue;

            if (!localRotations.TryGetValue(source, out var localRotation))
                return false;

            AdaptiveVoxelBlock adaptiveBlock;
            try
            {
                adaptiveBlock = AdaptiveVoxelBlock.RestoreSnapshot(state.Snapshot);
                adaptiveBlock.RotateQuarterTurns(localRotation.Axis, localRotation.Turns);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException or InvalidOperationException)
            {
                return false;
            }

            adaptiveUpdates[destination] = new BuilderAdaptiveState(
                destination.X, destination.Y, destination.Z, adaptiveBlock.CaptureSnapshot());
        }

        BuilderAdaptiveState[] rotatedAdaptive = before.AdaptiveBlocks
            .Where(state => !rotatedCells.ContainsKey((state.X, state.Y, state.Z)))
            .Concat(adaptiveUpdates.Values)
            .ToArray();

        var spatialIdSet = new HashSet<long>(spatialInstanceIds);
        var foundSpatialIds = new HashSet<long>();
        var rotatedSpatial = new SpatialBlock[before.SpatialBlocks.Length];
        for (int i = 0; i < before.SpatialBlocks.Length; i++)
        {
            SpatialBlock block = before.SpatialBlocks[i];
            if (!spatialIdSet.Contains(block.InstanceId))
            {
                rotatedSpatial[i] = block;
                continue;
            }

            foundSpatialIds.Add(block.InstanceId);
            Vector3 center = pivotBlock.Geometry.Center
                + Vector3.Transform(block.Geometry.Center - pivotBlock.Geometry.Center, rotation);
            if (!IsFiniteVector(center))
                return false;

            rotatedSpatial[i] = block with
            {
                Geometry = new BlockInstanceGeometry(
                    center,
                    block.Geometry.Dimensions,
                    Quaternion.Normalize(rotation * block.Geometry.Orientation))
            };
        }

        if (foundSpatialIds.Count != spatialIdSet.Count)
            return false;

        candidate = before with
        {
            GridBlocks = rotatedGrid.ToArray(),
            SpatialBlocks = rotatedSpatial,
            Parameters = rotatedParameters,
            AdaptiveBlocks = rotatedAdaptive
        };
        return true;
    }

    private bool ValidateMixedSnapshotWithoutHistory(BuilderEditSnapshot candidate)
    {
        lock (_builderHistoryLock)
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            bool valid = TryApplyBuilderEditSnapshot(candidate);
            if (!TryApplyBuilderEditSnapshot(before))
                throw new InvalidOperationException("Не удалось восстановить исходную конструкцию после проверки смешанного Transform.");
            return valid;
        }
    }
}
