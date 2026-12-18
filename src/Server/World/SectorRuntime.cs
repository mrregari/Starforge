using Engine.Entities;
using GameShared.Content;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Загруженное независимое игровое пространство одного сектора.
/// ECS и набор систем принадлежат только этому сектору.
/// </summary>
public sealed class SectorRuntime
{
    internal SectorRuntime(SectorDescriptor descriptor, GameContent content)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        ArgumentNullException.ThrowIfNull(content);

        ContentHash = content.Hash;
        Entities = content.CreateEntityManager();
        Systems = content.CreateSystemRunner();
    }

    public SectorDescriptor Descriptor { get; }
    public string ContentHash { get; }
    public SectorId Id => Descriptor.Id;
    public EntityManager Entities { get; }
    public EntitySystemRunner Systems { get; }
    public SectorManager Sectors { get; } = new();

    /// <summary>Сектор активен, пока в нём находится хотя бы один подключённый игрок.</summary>
    public bool IsActive => ConnectedPlayerCount > 0;
    public int ConnectedPlayerCount { get; private set; }

    internal void AttachPlayer()
    {
        if (ConnectedPlayerCount == int.MaxValue)
            throw new InvalidOperationException($"Переполнен счётчик игроков сектора {Id}.");

        ConnectedPlayerCount++;
    }

    internal void DetachPlayer()
    {
        if (ConnectedPlayerCount <= 0)
            throw new InvalidOperationException($"В секторе {Id} нет игрока для отключения.");

        ConnectedPlayerCount--;
    }
}

/// <summary>
/// Создаёт SectorRuntime по требованию и отслеживает активность секторов.
/// Runtime неактивных секторов пока остаются в памяти: их сохранение и выгрузка
/// будут добавлены отдельным этапом вместе с persistence.
/// Все операции жизненного цикла вызываются под серверной блокировкой симуляции.
/// </summary>
public sealed class SectorRuntimeManager
{
    private readonly GalaxyRegistry _galaxy;
    private readonly GameContent _content;
    private readonly Dictionary<SectorId, SectorRuntime> _runtimes = [];

    public SectorRuntimeManager(GalaxyRegistry galaxy, GameContent content)
    {
        _galaxy = galaxy ?? throw new ArgumentNullException(nameof(galaxy));
        _content = content ?? throw new ArgumentNullException(nameof(content));
    }

    public int LoadedRuntimeCount => _runtimes.Count;

    public int ActiveRuntimeCount
    {
        get
        {
            int count = 0;
            foreach (SectorRuntime runtime in _runtimes.Values)
            {
                if (runtime.IsActive)
                    count++;
            }

            return count;
        }
    }

    public IEnumerable<SectorRuntime> ActiveRuntimes
    {
        get
        {
            foreach (SectorRuntime runtime in _runtimes.Values)
            {
                if (runtime.IsActive)
                    yield return runtime;
            }
        }
    }

    public IEnumerable<SectorRuntime> LoadedRuntimes => _runtimes.Values;

    /// <summary>Возвращает загруженный runtime или создаёт его для зарегистрированного сектора.</summary>
    public SectorRuntime GetOrCreate(SectorId id)
    {
        if (!_galaxy.TryGet(id, out SectorDescriptor? descriptor) || descriptor is null)
            throw new KeyNotFoundException($"Сектор {id} отсутствует в GalaxyRegistry.");

        if (_runtimes.TryGetValue(id, out SectorRuntime? existing))
            return existing;

        var runtime = new SectorRuntime(descriptor, _content);
        _runtimes.Add(id, runtime);
        return runtime;
    }

    public bool TryGet(SectorId id, out SectorRuntime? runtime) =>
        _runtimes.TryGetValue(id, out runtime);

    public void AttachPlayer(SectorRuntime runtime)
    {
        EnsureOwned(runtime);
        runtime.AttachPlayer();
    }

    public void DetachPlayer(SectorRuntime runtime)
    {
        EnsureOwned(runtime);
        runtime.DetachPlayer();
    }

    /// <summary>Атомарно переносит активность игрока между двумя уже загруженными runtime.</summary>
    public void MovePlayer(SectorRuntime source, SectorRuntime destination)
    {
        EnsureOwned(source);
        EnsureOwned(destination);

        if (ReferenceEquals(source, destination))
            throw new InvalidOperationException("Нельзя переносить игрока в тот же SectorRuntime.");

        if (source.ConnectedPlayerCount <= 0)
            throw new InvalidOperationException($"Исходный сектор {source.Id} не активен для игрока.");

        destination.AttachPlayer();
        source.DetachPlayer();
    }

    private void EnsureOwned(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!_runtimes.TryGetValue(runtime.Id, out SectorRuntime? registered)
            || !ReferenceEquals(runtime, registered))
        {
            throw new InvalidOperationException("SectorRuntime не принадлежит этому менеджеру.");
        }
    }
}
