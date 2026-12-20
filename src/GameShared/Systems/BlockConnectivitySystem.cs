using System.Numerics;
using Engine.Structures;
using Engine.World;

namespace GameShared.Systems;

/// <summary>Общие правила связности блочных конструкций. Должны применяться и клиентом, и сервером.</summary>
public static class BlockConnectivitySystem
{
    /// <summary>Размещает блок только если после установки он связан с ядром.</summary>
    public static bool TryPlace(BlockStructure structure, Vector3 worldOrigin, Vector3 worldDirection,
        float reach, ushort blockId, out (int X, int Y, int Z) placed)
    {
        ArgumentNullException.ThrowIfNull(structure);
        placed = default;

        if (structure.IsDestroyed)
            return false;

        // Убираем возможные старые отсоединённые секции до новой операции.
        if (structure.Stats.DisconnectedCount > 0)
            DestroyDisconnected(structure);

        if (!structure.TryPlace(worldOrigin, worldDirection, reach, blockId, out placed))
            return false;

        if (structure.IsConnected(placed.X, placed.Y, placed.Z))
            return true;

        structure.RemoveBlocks([placed], notifyDestroyed: false);
        placed = default;
        return false;
    }

    /// <summary>Удаляет блок и уничтожает все секции, потерявшие связь с ядром.</summary>
    public static bool TryRemove(BlockStructure structure, Vector3 worldOrigin, Vector3 worldDirection,
        float reach, out BlockRaycastHit removed)
    {
        ArgumentNullException.ThrowIfNull(structure);
        if (!structure.TryRemove(worldOrigin, worldDirection, reach, out removed))
            return false;

        DestroyDisconnected(structure);
        return true;
    }

    /// <summary>Наносит урон; после уничтожения блока очищает все оторвавшиеся секции.</summary>
    public static DamageOutcome DamageBlock(BlockStructure structure, int x, int y, int z, int amount)
    {
        ArgumentNullException.ThrowIfNull(structure);
        var outcome = structure.DamageBlock(x, y, z, amount);
        if (outcome == DamageOutcome.Destroyed)
            DestroyDisconnected(structure);

        return outcome;
    }

    /// <summary>
    /// Наносит урон конкретному пространственному блоку в локальной точке конструкции,
    /// затем удаляет части, потерявшие связь с ядром.
    /// </summary>
    public static DamageOutcome DamageSpatialBlock(
        BlockStructure structure,
        long instanceId,
        Vector3 localHitPoint,
        float amount)
    {
        ArgumentNullException.ThrowIfNull(structure);
        DamageOutcome outcome = structure.DamageSpatialBlock(instanceId, localHitPoint, amount);
        if (outcome == DamageOutcome.Destroyed)
            DestroyDisconnected(structure);

        return outcome;
    }

    /// <summary>
    /// Applies a projectile/beam hit using the structure raycast and then removes sections disconnected by a destroyed block.
    /// </summary>
    public static DamageOutcome DamageBlockFromRay(
        BlockStructure structure,
        Vector3 worldOrigin,
        Vector3 worldDirection,
        float reach,
        float amount,
        out BlockRaycastHit hit)
    {
        ArgumentNullException.ThrowIfNull(structure);
        DamageOutcome outcome = structure.DamageBlockFromRay(
            worldOrigin, worldDirection, reach, amount, out hit);
        if (outcome == DamageOutcome.Destroyed)
            DestroyDisconnected(structure);

        return outcome;
    }

    /// <summary>
    /// Alpha combat path: scalar block integrity changes are represented by the existing
    /// network BlockState, then disconnected cells are removed with the usual core rule.
    /// </summary>
    public static DamageOutcome DamageBlockFromRayScalar(
        BlockStructure structure,
        Vector3 worldOrigin,
        Vector3 worldDirection,
        float reach,
        float amount,
        out BlockRaycastHit hit)
    {
        ArgumentNullException.ThrowIfNull(structure);
        DamageOutcome outcome = structure.DamageBlockFromRayScalar(
            worldOrigin, worldDirection, reach, amount, out hit);
        if (outcome == DamageOutcome.Destroyed)
            DestroyDisconnected(structure);

        return outcome;
    }

    /// <summary>Удаляет все блоки без пути к ядру. При гибели ядра удаляет всю конструкцию.</summary>
    public static int DestroyDisconnected(BlockStructure structure)
    {
        ArgumentNullException.ThrowIfNull(structure);
        var grid = structure.Grid;
        var toRemove = new List<(int X, int Y, int Z)>();

        for (int z = 0; z < grid.SizeZ; z++)
        for (int y = 0; y < grid.SizeY; y++)
        for (int x = 0; x < grid.SizeX; x++)
        {
            if (grid.GetBlock(x, y, z).IsAir)
                continue;

            if (structure.IsDestroyed || !structure.IsConnected(x, y, z))
                toRemove.Add((x, y, z));
        }

        int legacyRemoved = structure.RemoveBlocks(toRemove);
        int spatialRemoved = structure.RemoveDisconnectedSpatialBlocks();
        return legacyRemoved + spatialRemoved;
    }
}
