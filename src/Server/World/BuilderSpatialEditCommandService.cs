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

    private static BuilderSpatialEditCommandResult Accept(string message) => new(true, message);
    private static BuilderSpatialEditCommandResult Reject(string message) => new(false, message);
}
