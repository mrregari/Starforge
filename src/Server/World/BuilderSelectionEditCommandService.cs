using System.Numerics;
using Engine.Structures;
using GameShared.Networking;

namespace Starforge.Server.World;

/// <summary>Результат преобразования выделенной группы в Builder.</summary>
internal readonly record struct BuilderSelectionEditCommandResult(bool Accepted, string Message);

/// <summary>
/// Преобразует replace/mirror DTO в вызовы атомарных BlockStructure operations.
/// Undo snapshot/rollback принадлежат самим engine methods; вызывающий сервер управляет
/// Builder-mode, lock, persistence, revision и сетевым ответом.
/// </summary>
internal static class BuilderSelectionEditCommandService
{
    internal static BuilderSelectionEditCommandResult ExecuteReplace(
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

        return new BuilderSelectionEditCommandResult(accepted, message);
    }

    internal static BuilderSelectionEditCommandResult ExecuteMirror(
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

        return new BuilderSelectionEditCommandResult(accepted, message);
    }

    private static BuilderSelectionEditCommandResult Reject(string message) => new(false, message);
}
