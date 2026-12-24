using System.Numerics;
using Engine.World;

namespace Engine.Structures;

public partial class BlockStructure
{
    /// <summary>Получает spatial-проекцию legacy-ячейки для совместных builder-операций.</summary>
    public bool TryGetLegacySpatialBlockForCell(
        int x,
        int y,
        int z,
        out SpatialBlock spatialBlock)
    {
        spatialBlock = default;
        if (!Grid.IsInside(x, y, z))
            return false;

        SynchronizeLegacyGrid();
        long instanceId = _legacySpatialIdsByCell[Index(x, y, z)];
        return instanceId > 0
            && _legacySpatialIds.Contains(instanceId)
            && _spatialWorld.TryGet(instanceId, out spatialBlock);
    }

    /// <summary>
    /// Создаёт зеркальную копию выбранной mixed-группы в ship-local пространстве.
    /// Исходные блоки остаются на месте; новые экземпляры добавляются одной Undo/Redo-транзакцией.
    /// </summary>
    public bool TryMirrorSpatialBlocks(
        IReadOnlyList<long> sourceInstanceIds,
        Vector3 planeNormal,
        float planeOffset,
        out long[] createdInstanceIds,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(sourceInstanceIds);
        long[] created = [];
        string operationMessage = "Зеркальное копирование не выполнено.";
        bool accepted = TryExecuteBuilderEdit(() => TryMirrorSpatialBlocksCore(
            sourceInstanceIds, planeNormal, planeOffset, out created, out operationMessage));

        createdInstanceIds = accepted ? created : [];
        message = operationMessage;
        if (!accepted && message.StartsWith("Зеркально скопировано:", StringComparison.Ordinal))
            message = "Зеркальное копирование отклонено: итоговая геометрия не прошла проверку.";
        return accepted;
    }

    private bool TryMirrorSpatialBlocksCore(
        IReadOnlyList<long> sourceInstanceIds,
        Vector3 planeNormal,
        float planeOffset,
        out long[] createdInstanceIds,
        out string message)
    {
        createdInstanceIds = [];
        message = "Некорректная группа для зеркального копирования.";
        float normalLengthSquared = planeNormal.LengthSquared();
        if (IsDestroyed
            || Stats.DisconnectedCount != 0
            || sourceInstanceIds.Count is < 1 or > MaximumBatchPlacementCount
            || !IsFinitePlaneNormal(planeNormal)
            || !float.IsFinite(normalLengthSquared)
            || normalLengthSquared < 1e-12f
            || !float.IsFinite(planeOffset))
            return false;

        SynchronizeLegacyGrid();
        Vector3 normalizedNormal = Vector3.Normalize(planeNormal);
        var uniqueSources = new HashSet<long>();
        var candidates = new List<SpatialBlock>(sourceInstanceIds.Count);
        SpatialBlock[] existingBlocks = _spatialWorld.GetAll();

        foreach (long instanceId in sourceInstanceIds)
        {
            if (instanceId <= 0
                || !uniqueSources.Add(instanceId)
                || !_spatialWorld.TryGet(instanceId, out SpatialBlock source)
                || source.InstanceId == _coreSpatialInstanceId)
            {
                message = "Зеркальное копирование отклонено: выделение содержит ядро, повтор или отсутствующий блок.";
                return false;
            }

            BlockDefinition? definition = Registry.Find(source.Block.Id);
            if (definition is null || definition.IsCore || source.Block.Health == 0)
            {
                message = "Зеркальное копирование отклонено: прототип блока недоступен или блок уничтожен.";
                return false;
            }

            if (TryGetLegacyCell(instanceId, out var legacyCell))
            {
                int legacyIndex = Index(legacyCell.X, legacyCell.Y, legacyCell.Z);
                if (_adaptiveBlocks.ContainsKey(legacyIndex))
                {
                    message = "Зеркальное копирование отклонено: adaptive-voxel damage tree нельзя безопасно продублировать.";
                    return false;
                }

                if (_blockParameters.ContainsKey(legacyIndex))
                {
                    message = "Зеркальное копирование отклонено: выбранный legacy-блок содержит per-cell параметры, которые пока нельзя перенести в spatial-копию.";
                    return false;
                }
            }

            BlockShapeKind sourceShape = source.ShapeOverride ?? definition.Shape;
            var placement = new SpatialBlockPlacement(
                source.Block.Id,
                source.Geometry,
                source.ShapeOverride);
            if (!SpatialBlockMirrorBuilder.TryCreateMirror(
                placement, sourceShape, normalizedNormal, planeOffset,
                out SpatialBlockPlacement mirroredPlacement))
            {
                message = "Зеркальное копирование отклонено: не удалось отразить геометрию выбранного блока.";
                return false;
            }

            BlockShapeKind mirroredShape = mirroredPlacement.ShapeOverride ?? definition.Shape;
            bool alreadyExists = existingBlocks.Any(existing =>
            {
                if (existing.Block.Id != source.Block.Id)
                    return false;
                BlockDefinition? existingDefinition = Registry.Find(existing.Block.Id);
                if (existingDefinition is null)
                    return false;
                BlockShapeKind existingShape = existing.ShapeOverride ?? existingDefinition.Shape;
                return SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
                    mirroredPlacement,
                    mirroredShape,
                    new SpatialBlockPlacement(existing.Block.Id, existing.Geometry, existing.ShapeOverride),
                    existingShape);
            });
            if (alreadyExists)
                continue;

            bool alreadyQueued = candidates.Any(existing =>
                existing.Block.Id == source.Block.Id
                && SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
                    mirroredPlacement,
                    mirroredShape,
                    new SpatialBlockPlacement(existing.Block.Id, existing.Geometry, existing.ShapeOverride),
                    existing.ShapeOverride ?? definition.Shape));
            if (alreadyQueued)
                continue;

            candidates.Add(new SpatialBlock(
                0,
                source.Block,
                mirroredPlacement.Geometry,
                mirroredPlacement.ShapeOverride));
        }

        if (candidates.Count == 0)
        {
            message = "Зеркальное копирование не требуется: все отражённые блоки уже существуют.";
            return false;
        }

        if (_spatialWorld.Count > MaximumSpatialBlockCount - candidates.Count
            || _nextSpatialInstanceId >= long.MaxValue - candidates.Count)
        {
            message = "Зеркальное копирование отклонено: превышен лимит блоков конструкции.";
            return false;
        }

        var created = new List<SpatialBlock>(candidates.Count);
        var createdIds = new long[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            long newId = _nextSpatialInstanceId + i + 1;
            SpatialBlock candidate = candidates[i] with { InstanceId = newId };
            created.Add(candidate);
            createdIds[i] = newId;
        }

        SpatialBlock[] allFreeformBlocks = existingBlocks
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId))
            .Concat(created)
            .ToArray();
        if (!TryReplaceSpatialBlocks(allFreeformBlocks))
        {
            message = "Зеркальное копирование отклонено: отражённые блоки пересекаются или не имеют контакта с ядром.";
            return false;
        }

        createdInstanceIds = createdIds;
        message = $"Зеркально скопировано: {createdIds.Length} блок(ов).";
        return true;
    }

    private static bool IsFinitePlaneNormal(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
