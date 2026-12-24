using Engine.Parameters;
using System.Numerics;
using Engine.World;

namespace Engine.Structures;

public partial class BlockStructure
{
    /// <summary>
    /// Атомарно заменяет тип выбранных legacy и spatial-блоков.
    /// Геометрия и ориентация сохраняются, здоровье переносится в той же доле от максимума.
    /// Вызывать напрямую: метод сам создаёт одну запись Builder Undo/Redo.
    /// </summary>
    public bool TryReplaceBlockTypes(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        ushort replacementBlockId,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(legacyCells);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);

        string operationMessage = "Замена не выполнена.";
        bool accepted = TryExecuteBuilderEdit(
            () => TryReplaceBlockTypesCore(
                legacyCells, spatialInstanceIds, replacementBlockId, out operationMessage));

        message = operationMessage;
        if (!accepted && message.StartsWith("Заменено блоков:", StringComparison.Ordinal))
            message = "Замена отклонена: геометрия могла бы нарушить контакт или связность всей конструкции.";
        return accepted;
    }

    private bool TryReplaceBlockTypesCore(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        ushort replacementBlockId,
        out string message)
    {
        message = "Некорректная группа для замены.";
        int selectedCount = legacyCells.Count + spatialInstanceIds.Count;
        if (IsDestroyed || Stats.DisconnectedCount != 0
            || selectedCount is < 1 or > MaximumBatchPlacementCount
            || replacementBlockId == 0)
            return false;

        BlockDefinition? replacementDefinition = Registry.Find(replacementBlockId);
        if (replacementDefinition is null || !replacementDefinition.Buildable || replacementDefinition.IsCore)
        {
            message = "Замена отклонена: выбранный тип блока недоступен для строительства.";
            return false;
        }

        SynchronizeLegacyGrid();

        var uniqueCells = new HashSet<(int X, int Y, int Z)>();
        var uniqueSpatialIds = new HashSet<long>();
        var legacyUpdates = new List<(int Index, int X, int Y, int Z, Block Replacement, Quaternion Orientation)>(
            legacyCells.Count);

        foreach (var cell in legacyCells)
        {
            if (!Grid.IsInside(cell.X, cell.Y, cell.Z)
                || cell == Core
                || !uniqueCells.Add(cell))
            {
                message = "Замена отклонена: legacy-выделение содержит ядро, повтор или координату вне сетки.";
                return false;
            }

            Block current = Grid.GetBlock(cell.X, cell.Y, cell.Z);
            if (current.IsAir)
            {
                message = "Замена отклонена: одна из выбранных ячеек уже пуста.";
                return false;
            }

            int index = Index(cell.X, cell.Y, cell.Z);
            if (current.Id == replacementBlockId)
                continue;

            if (_adaptiveBlocks.ContainsKey(index))
            {
                message = "Замена отклонена: повреждённые adaptive-voxel блоки пока нельзя заменять без потери дерева повреждений.";
                return false;
            }

            BlockDefinition? currentDefinition = Registry.Find(current.Id);
            if (currentDefinition is null
                || currentDefinition.IsCore
                || !replacementDefinition.AllowsSize(Vector3.One)
                || !TryScaleReplacementHealth(
                    current,
                    currentDefinition.GetMaximumHealth(BlockDimensions.Unit),
                    replacementDefinition.GetMaximumHealth(BlockDimensions.Unit),
                    replacementBlockId,
                    out Block replacement))
            {
                message = "Замена отклонена: новый тип не совместим с одной из legacy-ячеек.";
                return false;
            }

            Quaternion orientation = _blockParameters.TryGetValue(index, out ParameterSet? parameters)
                ? ReadBlockOrientation(parameters)
                : Quaternion.Identity;
            legacyUpdates.Add((index, cell.X, cell.Y, cell.Z, replacement, orientation));
        }

        var spatialUpdates = new Dictionary<long, SpatialBlock>();
        foreach (long instanceId in spatialInstanceIds)
        {
            if (instanceId <= 0
                || !uniqueSpatialIds.Add(instanceId)
                || _legacySpatialIds.Contains(instanceId)
                || instanceId == _coreSpatialInstanceId
                || !_spatialWorld.TryGet(instanceId, out SpatialBlock current))
            {
                message = "Замена отклонена: spatial-выделение содержит ядро, legacy ID, повтор или отсутствующий экземпляр.";
                return false;
            }

            if (current.Block.Id == replacementBlockId)
                continue;

            BlockDefinition? currentDefinition = Registry.Find(current.Block.Id);
            BlockDimensions dimensions = current.Geometry.Dimensions;
            if (currentDefinition is null
                || currentDefinition.IsCore
                || !Enum.IsDefined(current.ShapeOverride ?? replacementDefinition.Shape)
                || !replacementDefinition.AllowsSize(dimensions.Value)
                || !TryScaleReplacementHealth(
                    current.Block,
                    currentDefinition.GetMaximumHealth(dimensions, current.ShapeOverride),
                    replacementDefinition.GetMaximumHealth(dimensions, current.ShapeOverride),
                    replacementBlockId,
                    out Block replacement))
            {
                message = "Замена отклонена: новый тип не поддерживает размер или состояние одного из spatial-блоков.";
                return false;
            }

            spatialUpdates.Add(instanceId, current with { Block = replacement });
        }

        int changedCount = legacyUpdates.Count + spatialUpdates.Count;
        if (changedCount == 0)
        {
            message = "Замена не требуется: все выбранные блоки уже имеют этот тип.";
            return false;
        }

        // До первой мутации проверяем новые convex-формы вместе со всеми нетронутыми блоками.
        // Это обязательно и для legacy-only replacement: одинаковая ячейка сетки не гарантирует,
        // что новая форма не пересечётся с соседним spatial-экземпляром.
        var geometryReplacements = new List<SpatialBlock>(changedCount);
        foreach (var update in legacyUpdates)
        {
            long instanceId = _legacySpatialIdsByCell[update.Index];
            if (instanceId == 0 || !_spatialWorld.TryGet(instanceId, out SpatialBlock current))
            {
                message = "Замена отклонена: legacy-блок потерял связь со spatial-хранилищем.";
                return false;
            }

            geometryReplacements.Add(current with { Block = update.Replacement });
        }
        geometryReplacements.AddRange(spatialUpdates.Values);
        if (!CanReplaceSpatialGeometry(geometryReplacements))
        {
            message = "Замена отклонена: новые convex-формы пересекают блоки или нарушают контакт с ядром.";
            return false;
        }

        // Меняем grid только после полной валидации. Generic параметры старого прототипа
        // удаляем, но сохраняем quaternion ориентации как свойство геометрии legacy-блока.
        foreach (var update in legacyUpdates)
        {
            Grid.SetBlock(update.X, update.Y, update.Z, update.Replacement);
            _blockParameters.Remove(update.Index);
            if (update.Orientation != Quaternion.Identity)
            {
                var parameters = new ParameterSet();
                WriteBlockOrientation(parameters, update.Orientation);
                _blockParameters[update.Index] = parameters;
            }
        }

        Recalculate();

        if (spatialUpdates.Count > 0)
        {
            SpatialBlock[] allFreeformReplacements = _spatialWorld.GetAll()
                .Where(block => !_legacySpatialIds.Contains(block.InstanceId))
                .Select(block => spatialUpdates.TryGetValue(block.InstanceId, out SpatialBlock replacement)
                    ? replacement
                    : block)
                .ToArray();

            // TryReplaceSpatialBlocks validates collisions, convex contact and connectivity
            // against all untouched blocks as one batch. The outer edit-history transaction
            // restores legacy changes if any spatial replacement is rejected.
            if (!TryReplaceSpatialBlocks(allFreeformReplacements))
            {
                message = "Замена отклонена: новая convex-форма пересекает блоки или отсоединяет часть конструкции.";
                return false;
            }
        }

        Recalculate();
        if (IsDestroyed || Stats.DisconnectedCount != 0)
        {
            message = "Замена отклонена: после изменения часть конструкции теряет связь с ядром.";
            return false;
        }

        message = $"Заменено блоков: {changedCount} из {selectedCount} на «{replacementDefinition.Name}».";
        return true;
    }

    private static bool TryScaleReplacementHealth(
        Block current,
        ushort currentMaximum,
        ushort replacementMaximum,
        ushort replacementBlockId,
        out Block replacement)
    {
        replacement = default;
        if (current.Health == 0
            || currentMaximum == 0
            || replacementMaximum == 0
            || current.Health > currentMaximum)
            return false;

        double integrity = current.Health / (double)currentMaximum;
        double scaledHealth = Math.Round(
            replacementMaximum * integrity,
            MidpointRounding.AwayFromZero);
        ushort health = (ushort)Math.Clamp(scaledHealth, 1d, replacementMaximum);
        replacement = new Block(replacementBlockId, health);
        return true;
    }
}
