using Engine.Entities;
using GameShared.Debugging;
using GameShared.World;

namespace Starforge.Server.Debugging;

/// <summary>Список постоянных PlayerId, которым администратор сервера разрешил developer-команды.</summary>
public static class DeveloperAccessList
{
    public const string EnvironmentVariableName = "STARFORGE_DEVELOPER_PLAYER_IDS";

    public static IReadOnlySet<Guid> Parse(string? value)
    {
        var result = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(value))
            return result;

        string[] entries = value.Split(
            [',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string entry in entries)
        {
            if (!Guid.TryParse(entry, out Guid playerId) || playerId == Guid.Empty)
                throw new FormatException($"«{entry}» не является допустимым PlayerId.");

            result.Add(playerId);
        }

        return result;
    }
}

/// <summary>
/// Маркер временной сущности, созданной developer-командой. Такие сущности участвуют
/// в симуляции и репликации, но не попадают в постоянные snapshots секторов.
/// </summary>
public sealed class DeveloperSpawnedEntityComponent : IComponent
{
}

/// <summary>Минимальный снимок серверного состояния для developer-команд.</summary>
public readonly record struct DeveloperCommandContext(
    Guid PlayerId,
    bool IsBuilderMode,
    bool IsHomeSector,
    SectorId SectorId,
    long ControlledEntityId,
    int ConnectedClients,
    int LoadedSectors,
    int ActiveSectors);

/// <summary>
/// Серверный реестр диагностических команд. Обработчики получают только контекст чтения:
/// изменение ECS из сетевого потока этим API намеренно не поддерживается.
/// </summary>
public sealed class DeveloperCommandRegistry
{
    public const int MaximumCommandLength = 256;

    private readonly Dictionary<string, Func<DeveloperCommandContext, string>> _commands =
        new(StringComparer.OrdinalIgnoreCase);

    public DeveloperCommandRegistry()
    {
        Register("help", _ =>
            "Доступные команды: help, status, arena, spawnship, arena_reset. Изменяющие команды доступны только в Home Sector.");

        Register("status", context =>
            $"PlayerId={context.PlayerId:D}; mode={(context.IsBuilderMode ? "Builder" : "Gameplay")}; " +
            $"sector={context.SectorId}; entity={context.ControlledEntityId}; " +
            $"clients={context.ConnectedClients}; sectors={context.ActiveSectors}/{context.LoadedSectors} active/loaded.");

        Register("arena", context =>
            context.IsHomeSector
                ? $"Home Sector: серверная физика тестового полигона включена; " +
                  $"препятствий={DebugArenaGeometry.ObstacleCount}, примитивов={DebugArenaGeometry.Primitives.Count}."
                : "Тестовый полигон доступен только в Home Sector.");
    }

    public bool TryExecute(
        string commandLine,
        DeveloperCommandContext context,
        out string response)
    {
        response = "Некорректная developer-команда.";
        if (string.IsNullOrWhiteSpace(commandLine)
            || commandLine.Length > MaximumCommandLength
            || commandLine.Any(char.IsControl))
            return false;

        string[] parts = commandLine.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 1)
        {
            response = "На этом этапе команда должна содержать одно имя без аргументов.";
            return false;
        }

        if (!_commands.TryGetValue(parts[0], out Func<DeveloperCommandContext, string>? handler))
        {
            response = $"Неизвестная команда «{parts[0]}». Используйте help.";
            return false;
        }

        response = handler(context);
        return true;
    }

    private void Register(string name, Func<DeveloperCommandContext, string> handler)
    {
        if (!_commands.TryAdd(name, handler))
            throw new InvalidOperationException($"Developer-команда «{name}» уже зарегистрирована.");
    }
}
