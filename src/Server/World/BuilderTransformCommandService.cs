using Engine.Structures;
using GameShared.Networking;

namespace Starforge.Server.World;

/// <summary>Результат одной операции перемещения или поворота строительной структуры.</summary>
internal readonly record struct BuilderTransformCommandResult(bool Accepted, string Message);

/// <summary>
/// Валидирует DTO перемещения/поворота и применяет операцию к BlockStructure.
/// Не управляет Builder-mode, undo transaction, persistence, revision или сетевым ответом.
/// </summary>
internal static class BuilderTransformCommandService
{
    internal static BuilderTransformCommandResult ExecuteMove(
        BlockStructure world,
        ClientBlockMoveCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.Sources is null)
            return Reject("Некорректная команда переноса.");

        var sources = command.Sources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        if (!world.TryMoveBlocks(sources, command.DeltaX, command.DeltaY, command.DeltaZ))
        {
            return Reject(
                "Перенос отклонён: исходные блоки должны существовать, цель — быть свободной, а весь корабль — оставаться связанным с ядром.");
        }

        return Accept($"Перемещено блоков: {sources.Length}.");
    }

    internal static BuilderTransformCommandResult ExecuteRotate(
        BlockStructure world,
        ClientBlockRotateCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.Sources is null)
            return Reject("Некорректная команда поворота.");

        var sources = command.Sources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        var pivot = (command.Pivot.X, command.Pivot.Y, command.Pivot.Z);
        if (!world.TryRotateBlocks(sources, pivot, command.Axis, command.QuarterTurns))
        {
            return Reject(
                "Поворот отклонён: проверь границы сетки, свободное место и связность корабля с ядром.");
        }

        return Accept(
            $"Повернуто блоков: {sources.Length} ({command.Axis}, {command.QuarterTurns * 90}°).");
    }

    internal static BuilderTransformCommandResult ExecuteMixedMove(
        BlockStructure world,
        ClientMixedBlockMoveCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid
            || command.LegacySources is null
            || command.SpatialInstanceIds is null)
        {
            return Reject("Некорректная команда смешанного перемещения.");
        }

        var legacySources = command.LegacySources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        var offset = new System.Numerics.Vector3(command.DeltaX, command.DeltaY, command.DeltaZ);
        bool accepted = world.TryMoveMixedBlocks(
            legacySources,
            command.SpatialInstanceIds,
            offset);

        return accepted
            ? Accept($"Смешанно перемещено блоков: {legacySources.Length + command.SpatialInstanceIds.Length}.")
            : Reject("Смешанное перемещение отклонено: проверь границы, коллизии и связность всей конструкции.");
    }

    internal static BuilderTransformCommandResult ExecuteMixedRotate(
        BlockStructure world,
        ClientMixedBlockRotateCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid
            || command.LegacySources is null
            || command.SpatialInstanceIds is null)
        {
            return Reject("Некорректная команда смешанного поворота.");
        }

        var legacySources = command.LegacySources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        var pivot = (command.Pivot.X, command.Pivot.Y, command.Pivot.Z);
        bool accepted = world.TryRotateMixedBlocks(
            legacySources,
            command.SpatialInstanceIds,
            pivot,
            command.Axis,
            command.QuarterTurns);

        return accepted
            ? Accept($"Смешанно повернуто блоков: {legacySources.Length + command.SpatialInstanceIds.Length}.")
            : Reject("Смешанный поворот отклонён: проверь pivot, коллизии и связность всей конструкции.");
    }

    private static BuilderTransformCommandResult Accept(string message) => new(true, message);
    private static BuilderTransformCommandResult Reject(string message) => new(false, message);
}
