using Engine.Entities;
using System.Collections.Concurrent;
using System.Threading;
using GameShared.Content;
using GameShared.Systems;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Загруженное независимое игровое пространство одного сектора.
/// ECS и набор систем принадлежат только этому сектору.
/// </summary>
public sealed class SectorRuntime
{
    private readonly StaticBoxCollisionSystem? _debugArenaCollisionSystem;
    public DynamicShipCollisionSystem DynamicShipCollision { get; }
    public ProjectileSimulationService Projectiles { get; } = new();

    internal SectorRuntime(SectorDescriptor descriptor, GameContent content)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        ArgumentNullException.ThrowIfNull(content);

        ContentHash = content.Hash;
        Entities = content.CreateEntityManager();
        // Физический полигон является временным стендом домашнего сектора.
        // В остальных секторах его коллайдеры отсутствуют.
        Systems = content.CreateSystemRunner(
            enableDebugArenaCollision: descriptor.Id == GalaxyRegistry.HomeSectorId,
            debugArenaCollisionSystem: out StaticBoxCollisionSystem? arenaCollisionSystem,
            dynamicShipCollisionSystem: out DynamicShipCollisionSystem dynamicShipCollisionSystem);
        _debugArenaCollisionSystem = arenaCollisionSystem;
        DynamicShipCollision = dynamicShipCollisionSystem;
    }

    public SectorDescriptor Descriptor { get; }
    public string ContentHash { get; }
    public SectorId Id => Descriptor.Id;
    public EntityManager Entities { get; }
    public EntitySystemRunner Systems { get; }
    public bool DebugArenaCollisionEnabled => _debugArenaCollisionSystem?.Enabled ?? false;

    /// <summary>Проверяет луч оружия против активных статических препятствий сектора.</summary>
    public bool TryRaycastStaticObstacle(
        System.Numerics.Vector3 origin,
        System.Numerics.Vector3 direction,
        float maximumDistance,
        out float hitDistance)
    {
        if (_debugArenaCollisionSystem is null)
        {
            hitDistance = 0f;
            return false;
        }

        return _debugArenaCollisionSystem.TryRaycast(
            origin, direction, maximumDistance, out hitDistance);
    }

    public bool SetDebugArenaCollisionEnabled(bool enabled)
    {
        if (_debugArenaCollisionSystem is null)
            return false;
        _debugArenaCollisionSystem.Enabled = enabled;
        return true;
    }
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
    private readonly ConcurrentDictionary<SectorId, SectorRuntime> _runtimes = new();
    private readonly ConcurrentDictionary<SectorId, Lazy<Task<SectorRuntime>>> _loadingCandidates = new();
    private readonly SemaphoreSlim _sectorLoadSlots = new(4, 4);
    private readonly ConcurrentDictionary<SectorId, SemaphoreSlim> _snapshotSaveLocks = new();
    private volatile SectorRuntime[] _activeRuntimeSnapshot = [];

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

    /// <summary>Количество секторов с игроками; обновляется при изменении членства.</summary>
    public int ActiveRuntimeCount => _activeRuntimeSnapshot.Length;

    /// <summary>
    /// Неизменяемый для вызывающего snapshot активных runtime. ReadOnlySpan позволяет
    /// перебирать его в tick loop без LINQ iterator и без выделения памяти.
    /// </summary>
    public ReadOnlySpan<SectorRuntime> ActiveRuntimes => _activeRuntimeSnapshot;

    public IEnumerable<SectorRuntime> LoadedRuntimes => _runtimes.Values;

    /// <summary>
    /// Синхронная обёртка для начальной загрузки сервера и уже загруженных runtime.
    /// На сетевом пути переходов использовать LoadSectorCandidateAsync.
    /// </summary>
    public SectorRuntime GetOrCreate(SectorId id) =>
        GetOrCreateAsync(id).GetAwaiter().GetResult();

    /// <summary>
    /// Полностью загружает и восстанавливает сектор вне блокировки симуляции,
    /// но не публикует его в списке runtime до RegisterLoadedCandidate.
    /// Повторные запросы одного сектора разделяют одну загрузочную задачу.
    /// </summary>
    public async Task<SectorRuntime> LoadSectorCandidateAsync(
        SectorId id,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_galaxy.TryGet(id, out SectorDescriptor? descriptor) || descriptor is null)
            throw new KeyNotFoundException($"Сектор {id} отсутствует в GalaxyRegistry.");

        if (_runtimes.TryGetValue(id, out SectorRuntime? existing))
            return existing;

        Lazy<Task<SectorRuntime>> loader = _loadingCandidates.GetOrAdd(
            id,
            _ => new Lazy<Task<SectorRuntime>>(
                () => LoadRuntimeCandidateAsync(descriptor),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            // Once a shared disk load starts, wait for it to finish even if this caller
            // is cancelled. This prevents a server shutdown from disposing the snapshot
            // store while an untracked shared load is still using it.
            SectorRuntime candidate = await loader.Value;
            cancellationToken.ThrowIfCancellationRequested();
            return candidate;
        }
        catch
        {
            if (loader.IsValueCreated && loader.Value.IsFaulted)
                _loadingCandidates.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>Публикует ранее загруженный candidate. Вызывается под simulation lock.</summary>
    public SectorRuntime RegisterLoadedCandidate(SectorRuntime candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!_galaxy.TryGet(candidate.Id, out _))
            throw new InvalidOperationException($"Сектор {candidate.Id} отсутствует в GalaxyRegistry.");

        SectorRuntime registered = _runtimes.GetOrAdd(candidate.Id, candidate);
        _loadingCandidates.TryRemove(candidate.Id, out _);
        return registered;
    }

    /// <summary>Удаляет незавершённый кеш candidate, если переход был отменён.</summary>
    public void DiscardLoadedCandidate(SectorId id) =>
        _loadingCandidates.TryRemove(id, out _);

    public async Task<SectorRuntime> GetOrCreateAsync(
        SectorId id,
        CancellationToken cancellationToken = default)
    {
        SectorRuntime candidate = await LoadSectorCandidateAsync(id, cancellationToken);
        return RegisterLoadedCandidate(candidate);
    }

    private async Task<SectorRuntime> LoadRuntimeCandidateAsync(SectorDescriptor descriptor)
    {
        await _sectorLoadSlots.WaitAsync();
        try
        {
            var runtime = new SectorRuntime(descriptor, _content);
            SectorSnapshot? snapshot = _snapshotStore is null
                ? null
                : await _snapshotStore.LoadAsync(descriptor.Id, CancellationToken.None);
            if (snapshot is not null)
            {
                bool contentMigrated = SectorSnapshotService.Restore(snapshot, runtime, _content);
                if (contentMigrated)
                {
                    Console.WriteLine(
                        $"Сектор {runtime.Id} восстановлен после обновления контента. " +
                        $"Сохранённый SHA-256: {snapshot.ContentHash}; текущий: {_content.Hash}. " +
                        "Прототипы и геометрия проверены; следующее автосохранение запишет актуальный hash.");
                }
                runtime.LastSavedAtUtc = snapshot.SavedAtUtc;

                // Snapshots v7+ mark that initial asteroid generation has been applied.
                // Only v1-v6 predate asteroid fields. An empty newer snapshot is
                // authoritative and must never respawn depleted content.
                if (snapshot.Version < SectorSnapshotService.SeventhVersion
                    && !runtime.Entities.All.Any(entity =>
                        string.Equals(entity.PrototypeId, "asteroid_small", StringComparison.Ordinal)))
                {
                    SectorContentSpawnService.InitializeDefaultContent(runtime);
                }
            }
            else
            {
                SectorContentSpawnService.InitializeDefaultContent(runtime);
            }

            return runtime;
        }
        finally
        {
            _sectorLoadSlots.Release();
        }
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
                && _runtimes.TryRemove(id, out _))
            {
                _loadingCandidates.TryRemove(id, out _);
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
        RefreshActiveRuntimeSnapshot();
    }

    public void DetachPlayer(SectorRuntime runtime)
    {
        EnsureOwned(runtime);
        runtime.DetachPlayer();
        RefreshActiveRuntimeSnapshot();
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
        RefreshActiveRuntimeSnapshot();
    }

    private void RefreshActiveRuntimeSnapshot()
    {
        _activeRuntimeSnapshot = _runtimes.Values
            .Where(static runtime => runtime.IsActive)
            .ToArray();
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
