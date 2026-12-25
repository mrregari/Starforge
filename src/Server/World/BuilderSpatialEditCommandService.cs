using System.Numerics;
using Engine.Structures;
using Engine.World;
using GameShared.Networking;

namespace Starforge.Server.World;

/// <summary>Результат обычного spatial place/resize edit.</summary>
internal readonly record struct BuilderSpatialEditCommandResult(bool Accepted, string Message);

/// <summary>
/// Применяет DTO размещения и изменения размера freeform OBB-блоков к BlockStructure.
/// Не управляет Builder-mode, undo transaction, persistence, revision или сетевым ответом.
/// </summary>
internal static class BuilderSpatialEditCommandService
{
    internal static BuilderSpatialEditCommandResult ExecutePlace(
        BlockStructure world,
        ClientSpatialBlockPlaceCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.Placements is null)
            return Reject("Некорректная команда размещения свободных блоков.");

        var placements = new SpatialBlockPlacement[command.Placements.Length];
        for (int i = 0; i < command.Placements.Length; i++)
        {
            if (!command.Placements[i].TryToPlacement(world.Registry, out placements[i]))
            {
                return Reject("Размещение отклонено: тип блока, размеры или ориентация недопустимы.");
            }
        }

        if (!world.TryPlaceSpatialBlocks(placements, out long[] instanceIds))
        {
            return Reject(
                "Размещение отклонено: блоки пересекаются, не соединяются с ядром или превышают лимиты структуры.");
        }

        return Accept($"Размещено свободных блоков: {instanceIds.Length}.");
    }

    internal static BuilderSpatialEditCommandResult ExecuteResize(
        BlockStructure world,
        ClientSpatialBlockResizeCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid
            || !BlockDimensions.TryCreate(
                new Vector3(command.SizeX, command.SizeY, command.SizeZ),
                out BlockDimensions dimensions))
        {
            return Reject("Некорректная команда изменения размера свободного блока.");
        }

        if (!world.TryResizeSpatialBlock(command.InstanceId, dimensions, command.Face))
        {
            return Reject(
                "Изменение размера отклонено: экземпляр не найден, грань недопустима, блок пересекает другие блоки или теряет связь с ядром.");
        }

        return Accept($"Размер свободного блока {command.InstanceId} изменён.");
    }

    internal static BuilderSpatialEditCommandResult ExecuteReplaceBlockTypes(
        BlockStructure world,
        ClientReplaceBlockTypesCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.LegacyCells is null || command.SpatialInstanceIds is null)
        {
            return Reject("Запрос замены содержит некорректное выделение или тип блока.");
        }

        bool accepted = world.TryReplaceBlockTypes(
            command.LegacyCells.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
            command.SpatialInstanceIds,
            command.ReplacementBlockId,
            out string message);
        return new BuilderSpatialEditCommandResult(accepted, message);
    }

    internal static BuilderSpatialEditCommandResult ExecuteMirror(
        BlockStructure world,
        ClientBlockMirrorCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.LegacyCells is null || command.SpatialInstanceIds is null)
        {
            return Reject("Запрос зеркалирования содержит некорректное выделение или плоскость.");
        }

        bool accepted = world.TryMirrorBlocks(
            command.LegacyCells.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
            command.SpatialInstanceIds,
            new Vector3(command.PlaneNormalX, command.PlaneNormalY, command.PlaneNormalZ),
            command.PlaneOffset,
            out string message);
        return new BuilderSpatialEditCommandResult(accepted, message);
    }

    internal static BuilderSpatialEditCommandResult ExecuteMixedPlace(
        BlockStructure world,
        ClientMixedBlockPlaceCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid
            || command.LegacyEdits is null
            || command.SpatialPlacements is null)
        {
            return Reject("Некорректная команда смешанной вставки.");
        }

        var spatialPlacements = new SpatialBlockPlacement[command.SpatialPlacements.Length];
        for (int i = 0; i < command.SpatialPlacements.Length; i++)
        {
            if (!command.SpatialPlacements[i].TryToPlacement(world.Registry, out spatialPlacements[i]))
            {
                return Reject(
                    "Смешанная вставка отклонена: проверь размеры, коллизии и связность всей группы.");
            }
        }

        var legacyPlacements = command.LegacyEdits
            .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
            .ToArray();

        // BlockStructure owns the single edit transaction and rollback for both geometry types.
        if (!world.TryPlaceMixedBlocks(legacyPlacements, spatialPlacements))
        {
            return Reject(
                "Смешанная вставка отклонена: проверь размеры, коллизии и связность всей группы.");
        }

        return Accept(
            $"Смешанно размещено блоков: {command.LegacyEdits.Length + command.SpatialPlacements.Length}.");
    }

    internal static BuilderSpatialEditCommandResult ExecuteRemove(
        BlockStructure world,
        ClientSpatialBlockRemoveCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.InstanceIds is null)
            return Reject("Некорректная команда удаления свободных блоков.");

        // BlockStructure validates the complete selection before mutating, then removes all
        // selected instances and any parts disconnected by that group operation.
        int removed = world.RemoveSpatialBlocks(command.InstanceIds);
        if (removed == 0)
        {
            return Reject(
                "Удаление отклонено: экземпляры не существуют, выбрано ядро/legacy-блок или структура потеряет допустимое состояние.");
        }

        return Accept($"Удалено свободных блоков и отсоединённых частей: {removed}.");
    }

    internal static BuilderSpatialEditCommandResult ExecuteMixedRemove(
        BlockStructure world,
        ClientMixedBlockRemoveCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.LegacyCells is null || command.SpatialInstanceIds is null)
            return Reject("Некорректная команда смешанного удаления.");

        int requestedCount = command.LegacyCells.Length + command.SpatialInstanceIds.Length;
        int removed = world.RemoveMixedBlocks(
            command.LegacyCells.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
            command.SpatialInstanceIds);
        if (removed < requestedCount)
        {
            return Reject("Удаление отклонено: выбранные экземпляры изменились или содержат ядро.");
        }

        return Accept($"Удалено блоков: {removed}, включая отсоединённые части.");
    }

    private static BuilderSpatialEditCommandResult Accept(string message) => new(true, message);
    private static BuilderSpatialEditCommandResult Reject(string message) => new(false, message);
}
