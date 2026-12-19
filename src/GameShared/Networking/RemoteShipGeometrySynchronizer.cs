using Engine.Structures;
using GameShared.Networking;

namespace GameShared.Networking;

/// <summary>Результат атомарного применения дельты геометрии удалённого корабля.</summary>
public enum RemoteShipGeometryApplyStatus
{
    Applied,
    MissingBaseline,
    RevisionMismatch,
    InvalidDelta
}

/// <summary>
/// Проверка и атомарное применение сетевого состояния геометрии корабля.
/// Кандидат строится отдельно: ошибочная дельта никогда не меняет исходный snapshot.
/// </summary>
public static class RemoteShipGeometrySynchronizer
{
    private const int MaximumReplicatedBlockCount = 4096;
    private const long MaximumGridVolume = 1_000_000;

    public static bool IsValidSnapshot(RemoteShipState? snapshot, BlockRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (snapshot is null
            || snapshot.EntityId <= 0
            || snapshot.GeometryRevision < 0
            || snapshot.SizeX <= 0 || snapshot.SizeY <= 0 || snapshot.SizeZ <= 0
            || (long)snapshot.SizeX * snapshot.SizeY * snapshot.SizeZ > MaximumGridVolume
            || snapshot.Blocks is null
            || snapshot.Blocks.Length is 0 or > MaximumReplicatedBlockCount
            || (snapshot.SpatialBlocks?.Length ?? 0) > BlockStructure.MaximumSpatialBlockCount)
            return false;

        var occupiedCells = new HashSet<(int X, int Y, int Z)>();
        foreach (BlockState block in snapshot.Blocks)
        {
            BlockDefinition? definition = registry.Find(block.BlockId);
            if (block.X < 0 || block.X >= snapshot.SizeX
                || block.Y < 0 || block.Y >= snapshot.SizeY
                || block.Z < 0 || block.Z >= snapshot.SizeZ
                || block.BlockId == 0 || block.Health == 0
                || definition is null || block.Health > definition.MaxHealth
                || !occupiedCells.Add((block.X, block.Y, block.Z)))
                return false;
        }

        var spatialIds = new HashSet<long>();
        foreach (SpatialBlockState block in snapshot.SpatialBlocks ?? [])
        {
            if (!block.TryToSpatialBlock(registry, out SpatialBlock instance)
                || !spatialIds.Add(instance.InstanceId)
                || registry.Find(instance.Block.Id) is not BlockDefinition definition)
                return false;

            int maximumHealth = Math.Clamp(
                (int)Math.Round(
                    definition.MaxHealth * instance.Geometry.Dimensions.Volume,
                    MidpointRounding.AwayFromZero),
                1,
                ushort.MaxValue);
            if (instance.Block.Health > maximumHealth)
                return false;
        }

        return true;
    }

    public static RemoteShipGeometryApplyStatus TryApplyDelta(
        RemoteShipState? current,
        RemoteShipGeometryDelta? delta,
        BlockRegistry registry,
        out RemoteShipState? updated)
    {
        ArgumentNullException.ThrowIfNull(registry);
        updated = null;

        if (current is null)
            return RemoteShipGeometryApplyStatus.MissingBaseline;
        if (delta is null
            || delta.EntityId <= 0
            || delta.EntityId != current.EntityId
            || delta.BaseGeometryRevision < 0
            || delta.GeometryRevision <= delta.BaseGeometryRevision
            || delta.BlockChanges is null
            || delta.SpatialBlockChanges is null
            || delta.RemovedSpatialBlockIds is null
            || delta.BlockChanges.Length > MaximumReplicatedBlockCount * 2
            || delta.SpatialBlockChanges.Length > BlockStructure.MaximumSpatialBlockCount
            || delta.RemovedSpatialBlockIds.Length > BlockStructure.MaximumSpatialBlockCount
            || !IsValidSnapshot(current, registry))
            return RemoteShipGeometryApplyStatus.InvalidDelta;

        if (current.GeometryRevision != delta.BaseGeometryRevision)
            return RemoteShipGeometryApplyStatus.RevisionMismatch;

        var blocks = new Dictionary<(int X, int Y, int Z), BlockState>();
        foreach (BlockState block in current.Blocks)
            blocks.Add((block.X, block.Y, block.Z), block);

        var changedCells = new HashSet<(int X, int Y, int Z)>();
        foreach (BlockState change in delta.BlockChanges)
        {
            var cell = (change.X, change.Y, change.Z);
            if (change.X < 0 || change.X >= current.SizeX
                || change.Y < 0 || change.Y >= current.SizeY
                || change.Z < 0 || change.Z >= current.SizeZ
                || !changedCells.Add(cell))
                return RemoteShipGeometryApplyStatus.InvalidDelta;

            if (change.BlockId == 0)
            {
                if (change.Health != 0 || !blocks.Remove(cell))
                    return RemoteShipGeometryApplyStatus.InvalidDelta;
                continue;
            }

            BlockDefinition? definition = registry.Find(change.BlockId);
            if (change.Health == 0 || definition is null || change.Health > definition.MaxHealth)
                return RemoteShipGeometryApplyStatus.InvalidDelta;

            blocks[cell] = change;
        }

        var spatial = (current.SpatialBlocks ?? []).ToDictionary(block => block.InstanceId);
        var changedSpatialIds = new HashSet<long>();
        foreach (SpatialBlockState change in delta.SpatialBlockChanges)
        {
            if (!change.TryToSpatialBlock(registry, out SpatialBlock instance)
                || !changedSpatialIds.Add(instance.InstanceId)
                || registry.Find(instance.Block.Id) is not BlockDefinition definition)
                return RemoteShipGeometryApplyStatus.InvalidDelta;

            int maximumHealth = Math.Clamp(
                (int)Math.Round(
                    definition.MaxHealth * instance.Geometry.Dimensions.Volume,
                    MidpointRounding.AwayFromZero),
                1,
                ushort.MaxValue);
            if (instance.Block.Health > maximumHealth)
                return RemoteShipGeometryApplyStatus.InvalidDelta;

            spatial[instance.InstanceId] = change;
        }

        var removedSpatialIds = new HashSet<long>();
        foreach (long instanceId in delta.RemovedSpatialBlockIds)
        {
            if (instanceId <= 0
                || changedSpatialIds.Contains(instanceId)
                || !removedSpatialIds.Add(instanceId)
                || !spatial.Remove(instanceId))
                return RemoteShipGeometryApplyStatus.InvalidDelta;
        }

        if (blocks.Count is 0 or > MaximumReplicatedBlockCount
            || spatial.Count > BlockStructure.MaximumSpatialBlockCount)
            return RemoteShipGeometryApplyStatus.InvalidDelta;

        var candidate = current with
        {
            Blocks = blocks.Values
                .OrderBy(block => block.Z)
                .ThenBy(block => block.Y)
                .ThenBy(block => block.X)
                .ToArray(),
            SpatialBlocks = spatial.Values.OrderBy(block => block.InstanceId).ToArray(),
            GeometryRevision = delta.GeometryRevision
        };

        if (!IsValidSnapshot(candidate, registry))
            return RemoteShipGeometryApplyStatus.InvalidDelta;

        updated = candidate;
        return RemoteShipGeometryApplyStatus.Applied;
    }
}
