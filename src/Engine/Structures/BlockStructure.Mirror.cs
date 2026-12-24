using System.Numerics;
using Engine.World;

namespace Engine.Structures;

public partial class BlockStructure
{
    /// <summary>
    /// Совместимый overload для зеркалирования относительно ship-local X/Y/Z.
    /// </summary>
    public bool TryMirrorBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        BlockRotationAxis axis,
        float planeCoordinate,
        out string message)
    {
        if (!Enum.IsDefined(axis))
        {
            message = "Зеркалирование отклонено: неизвестная ось плоскости.";
            return false;
        }

        Vector3 normal = axis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => Vector3.Zero
        };
        return TryMirrorBlocks(legacyCells, spatialInstanceIds, normal, planeCoordinate, out message);
    }

    /// <summary>
    /// Отражает смешанную группу legacy-ячеек и spatial-блоков относительно произвольной
    /// ship-local плоскости dot(point, normalize(normal)) = planeOffset; offset задан в метрах.
    /// </summary>
    public bool TryMirrorBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        Vector3 planeNormal,
        float planeOffset,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(legacyCells);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);

        string operationMessage = "Зеркалирование не выполнено.";
        bool accepted = TryExecuteBuilderEdit(() =>
            TryMirrorBlocksCore(
                legacyCells, spatialInstanceIds, planeNormal, planeOffset, out operationMessage));

        message = operationMessage;
        return accepted;
    }

    private bool TryMirrorBlocksCore(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        Vector3 planeNormal,
        float planeOffset,
        out string message)
    {
        message = "Некорректная группа для зеркалирования.";
        int selectedCount = legacyCells.Count + spatialInstanceIds.Count;
        float normalLengthSquared = planeNormal.LengthSquared();
        if (IsDestroyed || Stats.DisconnectedCount != 0
            || selectedCount is < 1 or > MaximumBatchPlacementCount
            || !IsFiniteVector(planeNormal)
            || !float.IsFinite(normalLengthSquared)
            || normalLengthSquared < 1e-12f
            || !float.IsFinite(planeOffset)
            || MathF.Abs(planeOffset) > 1_000_000f)
            return false;

        Vector3 normalizedNormal = planeNormal / MathF.Sqrt(normalLengthSquared);
        SynchronizeLegacyGrid();

        var uniqueCells = new HashSet<(int X, int Y, int Z)>();
        var uniqueInstanceIds = new HashSet<long>();
        var selected = new List<SpatialBlock>(selectedCount);

        foreach (var cell in legacyCells)
        {
            if (!Grid.IsInside(cell.X, cell.Y, cell.Z)
                || cell == Core
                || !uniqueCells.Add(cell))
            {
                message = "Зеркалирование отклонено: legacy-выделение содержит ядро, повтор или координату вне сетки.";
                return false;
            }

            Block block = Grid.GetBlock(cell.X, cell.Y, cell.Z);
            int index = Index(cell.X, cell.Y, cell.Z);
            long instanceId = _legacySpatialIdsByCell[index];
            if (block.IsAir
                || _adaptiveBlocks.ContainsKey(index)
                || instanceId <= 0
                || !uniqueInstanceIds.Add(instanceId)
                || !_spatialWorld.TryGet(instanceId, out SpatialBlock spatial))
            {
                message = "Зеркалирование отклонено: legacy-блок отсутствует, повреждён адаптивными вокселями или потерял spatial-связь.";
                return false;
            }

            selected.Add(spatial);
        }

        foreach (long instanceId in spatialInstanceIds)
        {
            if (instanceId <= 0
                || !uniqueInstanceIds.Add(instanceId)
                || _legacySpatialIds.Contains(instanceId)
                || instanceId == _coreSpatialInstanceId
                || !_spatialWorld.TryGet(instanceId, out SpatialBlock spatial))
            {
                message = "Зеркалирование отклонено: spatial-выделение содержит ядро, legacy ID, повтор или отсутствующий экземпляр.";
                return false;
            }

            selected.Add(spatial);
        }

        var replacements = new List<SpatialBlock>(selected.Count);
        foreach (SpatialBlock current in selected)
        {
            BlockDefinition? definition = Registry.Find(current.Block.Id);
            if (definition is null || definition.IsCore || current.Block.Health == 0)
            {
                message = "Зеркалирование отклонено: выбранный блок не имеет допустимого прототипа или здоровья.";
                return false;
            }

            BlockShapeKind sourceShape = current.ShapeOverride ?? definition.Shape;
            var sourcePlacement = new SpatialBlockPlacement(
                current.Block.Id,
                current.Geometry,
                current.ShapeOverride);
            if (!SpatialBlockMirrorBuilder.TryCreateMirror(
                sourcePlacement,
                sourceShape,
                normalizedNormal,
                planeOffset,
                out SpatialBlockPlacement mirrored))
            {
                message = "Зеркалирование отклонено: не удалось построить отражённую геометрию.";
                return false;
            }

            ushort maximumHealth = definition.GetMaximumHealth(
                mirrored.Geometry.Dimensions,
                mirrored.ShapeOverride);
            if (current.Block.Health > maximumHealth)
            {
                message = "Зеркалирование отклонено: отражённая форма несовместима с текущим здоровьем блока.";
                return false;
            }

            BlockShapeKind mirroredShape = mirrored.ShapeOverride ?? definition.Shape;
            if (SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
                sourcePlacement,
                sourceShape,
                mirrored,
                mirroredShape))
                continue;

            replacements.Add(current with
            {
                Geometry = mirrored.Geometry,
                ShapeOverride = mirrored.ShapeOverride
            });
        }

        if (replacements.Count == 0)
        {
            message = "Зеркалирование не требуется: выбранные блоки уже совпадают со своим отражением.";
            return false;
        }

        var changedById = replacements.ToDictionary(block => block.InstanceId);
        SpatialBlock[] completeSpatialSet = _spatialWorld.Enumerate()
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId))
            .Select(block => changedById.TryGetValue(block.InstanceId, out SpatialBlock changed)
                ? changed
                : block)
            .Concat(replacements.Where(block => _legacySpatialIds.Contains(block.InstanceId)))
            .ToArray();

        if (!TryReplaceSpatialBlocks(completeSpatialSet, promoteMatchingLegacy: true))
        {
            message = "Зеркалирование отклонено: новые позиции пересекают блоки или нарушают контакт группы с ядром.";
            return false;
        }

        message =
            $"Отражено блоков: {replacements.Count} из {selectedCount}, " +
            $"плоскость dot(p, n) = {planeOffset:0.###} м, n = " +
            $"({normalizedNormal.X:0.###}, {normalizedNormal.Y:0.###}, {normalizedNormal.Z:0.###}).";
        return true;
    }

}
