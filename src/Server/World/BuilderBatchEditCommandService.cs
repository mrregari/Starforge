using Engine.Structures;
using Engine.World;
using GameShared.Networking;
using GameShared.Systems;

namespace Starforge.Server.World;

/// <summary>Результат массовой операции над legacy grid blocks.</summary>
internal readonly record struct BuilderBatchEditCommandResult(bool Accepted, string Message);

/// <summary>
/// Валидирует и выполняет атомарную пакетную вставку/удаление legacy-блоков.
/// Вызывающая сторона владеет Builder-mode, undo transaction, persistence, revision и сетевым ответом.
/// </summary>
internal static class BuilderBatchEditCommandService
{
    internal static BuilderBatchEditCommandResult Execute(
        BlockStructure world,
        ClientBlockBatchCommand command)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(command);

        if (!command.IsValid || command.Edits is null)
            return Reject("Некорректная пакетная команда редактора.");

        BlockEdit[] edits = command.Edits;
        bool remove = edits[0].BlockId == 0;
        var positions = new List<(int X, int Y, int Z)>(edits.Length);
        var unique = new HashSet<(int X, int Y, int Z)>();

        foreach (BlockEdit edit in edits)
        {
            var position = (edit.X, edit.Y, edit.Z);
            if (!world.Grid.IsInside(edit.X, edit.Y, edit.Z) || !unique.Add(position))
                return Reject("Пакет содержит координаты вне сетки или повторяющиеся ячейки.");

            Block current = world.Grid.GetBlock(edit.X, edit.Y, edit.Z);
            if (remove)
            {
                if (current.IsAir || world.Registry.Find(current.Id)?.IsCore == true)
                {
                    return Reject(
                        "Удаление отклонено: одна из ячеек пуста или содержит ядро корабля.");
                }
            }
            else
            {
                var definition = world.Registry.Find(edit.BlockId);
                if (!current.IsAir || definition is null || !definition.Buildable)
                {
                    return Reject(
                        "Вставка отклонена: ячейка занята или тип блока недоступен для стройки.");
                }
            }

            positions.Add(position);
        }

        if (remove)
        {
            int removed = world.RemoveBlocks(positions, notifyDestroyed: false);
            if (removed != edits.Length)
                return Reject("Удаление отклонено: состояние песочницы изменилось.");

            BlockConnectivitySystem.DestroyDisconnected(world);
            return Accept($"Удалено блоков: {removed}.");
        }

        // Preserve the existing cleanup order before trying the new connected grid group.
        BlockConnectivitySystem.DestroyDisconnected(world);
        var placements = edits
            .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
            .ToArray();

        if (!world.TryPlaceBlocks(placements))
        {
            return Reject(
                "Вставка отклонена: группа должна помещаться в пустые ячейки и соединяться с ядром.");
        }

        return Accept($"Вставлено блоков: {placements.Length}.");
    }

    private static BuilderBatchEditCommandResult Accept(string message) => new(true, message);
    private static BuilderBatchEditCommandResult Reject(string message) => new(false, message);
}
