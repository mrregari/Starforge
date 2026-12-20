using Engine.Entities;
using System.Collections.Concurrent;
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
        // Физический полигон является временным стендом домашнего сектора.
        // В остальных секторах его коллайдеры отсутствуют.
        Systems = content.CreateSystemRunner(
            enableDebugArenaCollision: descriptor.Id == GalaxyRegistry.HomeSectorId);
    }

    public SectorDescriptor Descriptor { get; }
    public string ContentHash { get; }
    public SectorId Id => Descriptor.Id;
    public EntityManager Entities { get; }
    public EntitySystemRunner Systems { get; }
    public SectorManager Sectors { get; } = new();
    public DateTimeOffset LastSavedAtUtc { get; internal set; }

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
/// Создаёт SectorRuntime по требованию, восстанавливает его из зашифрованного snapshot
/// и выгружает неактивные runtime только после успешного сохранения.
/// Все операции с реестром и ECS вызываются под серверной блокировкой симуляции.
/// </summary>
public sealed class SectorRuntimeManager
{
    private readonly GalaxyRegistry _galaxy;
    private readonly GameContent _content;
    private readonly FileSectorSnapshotStore? _snapshotStore;
    private readonly Dictionary<SectorId, SectorRuntime> _runtimes = [];
    private readonly ConcurrentDictionary<SectorId, SemaphoreSlim> _snapshotSaveLocks = new();

    public SectorRuntimeManager(
        GalaxyRegistry galaxy,
        GameContent content,
        FileSectorSnapshotStore? snapshotStore = null)
    {
        _galaxy = galaxy ?? throw new ArgumentNullException(nameof(galaxy));
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _snapshotStore = snapshotStore;
    }

    public bool PersistenceEnabled => _snapshotStore is not null;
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

    /// <summary>
    /// Возвращает загруженный runtime или создаёт его для зарегистрированного сектора.
    /// При включённом persistence сначала полностью проверяет и восстанавливает snapshot.
    /// Ошибка загрузки не заменяется пустым сектором, чтобы не скрыть повреждение сохранения.
    /// </summary>
    public SectorRuntime GetOrCreate(SectorId id)
    {
        if (!_galaxy.TryGet(id, out SectorDescriptor? descriptor) || descriptor is null)
            throw new KeyNotFoundException($"Сектор {id} отсутствует в GalaxyRegistry.");

        if (_runtimes.TryGetValue(id, out SectorRuntime? existing))
            return existing;

        var runtime = new SectorRuntime(descriptor, _content);
        if (_snapshotStore is not null)
        {
            SectorSnapshot? snapshot = _snapshotStore.LoadAsync(id).GetAwaiter().GetResult();
            if (snapshot is not null)
            {
                SectorSnapshotService.Restore(snapshot, runtime, _content);
                runtime.LastSavedAtUtc = snapshot.SavedAtUtc;
            }
        }

        _runtimes.Add(id, runtime);
        return runtime;
    }

    public bool TryGet(SectorId id, out SectorRuntime? runtime) =>
        _runtimes.TryGetValue(id, out runtime);

    /// <summary>Создаёт неизменяемые снимки всех загруженных секторов под блокировкой симуляции.</summary>
    public SectorSnapshot[] CaptureSnapshots() =>
        _runtimes.Values
            .OrderBy(runtime => runtime.Id.Value)
            .Select(SectorSnapshotService.Capture)
            .ToArray();

    /// <summary>Сохраняет переданные снимки; без настроенного хранилища операция запрещена.</summary>
    public async Task SaveSnapshotsAsync(
        IReadOnlyList<SectorSnapshot> snapshots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        if (_snapshotStore is null)
            throw new InvalidOperationException("Хранилище снимков секторов не настроено.");

        foreach (SectorSnapshot snapshot in snapshots)
        {
            SemaphoreSlim saveLock = _snapshotSaveLocks.GetOrAdd(
                snapshot.SectorId,
                static _ => new SemaphoreSlim(1, 1));
            await saveLock.WaitAsync(cancellationToken);
            try
            {
                SectorSnapshot durableSnapshot = snapshot;
                if (_runtimes.TryGetValue(snapshot.SectorId, out SectorRuntime? runtime))
                {
                    long requestedMilliseconds = snapshot.SavedAtUtc.ToUnixTimeMilliseconds();
                    long lastSavedMilliseconds = runtime.LastSavedAtUtc.ToUnixTimeMilliseconds();
                    if (requestedMilliseconds <= lastSavedMilliseconds)
                    {
                        // Файловый формат хранит timestamp с точностью до миллисекунды.
                        // Две реальные записи могут попасть в один ms; продвигаем следующую
                        // версию, чтобы FileSectorSnapshotStore не принял её за старую.
                        durableSnapshot = snapshot with
                        {
                            SavedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(
                                checked(lastSavedMilliseconds + 1))
                        };
                    }
                }

                await _snapshotStore.SaveAsync(durableSnapshot, cancellationToken);
                if (_runtimes.TryGetValue(snapshot.SectorId, out SectorRuntime? savedRuntime)
                    && durableSnapshot.SavedAtUtc > savedRuntime.LastSavedAtUtc)
                {
                    savedRuntime.LastSavedAtUtc = durableSnapshot.SavedAtUtc;
                }
            }
            finally
            {
                saveLock.Release();
            }
        }
    }

    /// <summary>Выгружает только существующие неактивные runtime; вызывающий отвечает за успешный save.</summary>
    public int UnloadInactive(IEnumerable<SectorId> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        int unloaded = 0;
        foreach (SectorId id in candidates.Distinct())
        {
            if (_runtimes.TryGetValue(id, out SectorRuntime? runtime)
                && !runtime.IsActive
                && _runtimes.Remove(id))
            {
                unloaded++;
            }
        }

        return unloaded;
    }

    public bool TryGet(SectorId id, out SectorRuntime? runtime, out bool isActive)
    {
        bool found = _runtimes.TryGetValue(id, out runtime);
        isActive = found && runtime!.IsActive;
        return found;
    }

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
