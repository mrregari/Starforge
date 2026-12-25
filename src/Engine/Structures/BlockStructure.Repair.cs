using Engine.World;

namespace Engine.Structures;

/// <summary>Результат ремонта обычной целостности блоков без adaptive voxel-фрагментов.</summary>
public readonly record struct ScalarBlockRepairResult(
    int RepairedBlocks,
    int RestoredHealth,
    int SkippedAdaptiveBlocks);

public partial class BlockStructure
{
    /// <summary>
    /// Восстанавливает обычную целочисленную прочность legacy- и freeform-блоков.
    /// Adaptive voxel-блоки пропускаются: их листья нельзя считать восстановленными этой операцией.
    /// Бюджет задаёт максимальное число единиц здоровья, которое можно восстановить за вызов.
    /// </summary>
    public ScalarBlockRepairResult RepairScalarDamage(int maximumHealthToRestore)
    {
        if (maximumHealthToRestore < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumHealthToRestore));
        if (maximumHealthToRestore == 0 || IsDestroyed)
            return default;

        int remainingBudget = maximumHealthToRestore;
        int repairedBlocks = 0;
        int restoredHealth = 0;
        int skippedAdaptiveBlocks = 0;

        for (int z = 0; z < Grid.SizeZ && remainingBudget > 0; z++)
        for (int y = 0; y < Grid.SizeY && remainingBudget > 0; y++)
        for (int x = 0; x < Grid.SizeX && remainingBudget > 0; x++)
        {
            Block block = Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            BlockDefinition? definition = Registry.Find(block.Id);
            if (definition is null || block.Health == 0)
                continue;

            int index = Index(x, y, z);
            // Adaptive state хранит прочность в листьях дерева; базовый Block.Health
            // может оставаться максимальным и не отражать потерю материала.
            if (_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock adaptiveBlock))
            {
                if (adaptiveBlock.RemainingVolume < 1f - 1e-6f)
                    skippedAdaptiveBlocks++;
                continue;
            }

            ushort maximumHealth = definition.GetMaximumHealth(BlockDimensions.Unit);
            long spatialInstanceId = _legacySpatialIdsByCell[index];
            if (spatialInstanceId > 0
                && _spatialWorld.TryGet(spatialInstanceId, out SpatialBlock legacySpatial))
            {
                maximumHealth = definition.GetMaximumHealth(
                    legacySpatial.Geometry.Dimensions,
                    legacySpatial.ShapeOverride);
            }

            if (block.Health >= maximumHealth)
                continue;

            int repair = Math.Min(maximumHealth - block.Health, remainingBudget);
            if (!Grid.SetBlock(x, y, z, block.WithHealth((ushort)(block.Health + repair))))
                throw new InvalidOperationException("Не удалось обновить здоровье legacy-блока во время ремонта.");

            repairedBlocks++;
            restoredHealth += repair;
            remainingBudget -= repair;
        }

        // Свободные OBB-экземпляры не представлены в legacy grid и требуют отдельного обновления.
        // Legacy spatial mirrors будут синхронизированы одним Recalculate ниже.
        foreach (SpatialBlock spatial in _spatialWorld.GetAll())
        {
            if (remainingBudget <= 0)
                break;
            if (_legacySpatialIds.Contains(spatial.InstanceId))
                continue;

            BlockDefinition? definition = Registry.Find(spatial.Block.Id);
            if (definition is null || spatial.Block.Health == 0)
                continue;

            ushort maximumHealth = definition.GetMaximumHealth(
                spatial.Geometry.Dimensions,
                spatial.ShapeOverride);
            if (spatial.Block.Health >= maximumHealth)
                continue;

            int repair = Math.Min(maximumHealth - spatial.Block.Health, remainingBudget);
            if (!_spatialWorld.TrySetBlock(
                spatial.InstanceId,
                spatial.Block.WithHealth((ushort)(spatial.Block.Health + repair))))
            {
                throw new InvalidOperationException(
                    $"Не удалось обновить здоровье spatial-блока #{spatial.InstanceId} во время ремонта.");
            }

            repairedBlocks++;
            restoredHealth += repair;
            remainingBudget -= repair;
        }

        if (restoredHealth > 0)
            Recalculate();

        return new ScalarBlockRepairResult(repairedBlocks, restoredHealth, skippedAdaptiveBlocks);
    }
}
