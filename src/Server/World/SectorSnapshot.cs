using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Engine.Entities;
using Engine.Parameters;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.Debugging;

namespace Starforge.Server.World;

/// <summary>Стабильный формат сохранения одного сектора. При несовместимых изменениях увеличивается Version.</summary>
public sealed record SectorSnapshot(
    int Version,
    SectorId SectorId,
    SectorCoordinates Coordinates,
    SectorType Type,
    long Seed,
    string Name,
    string ContentHash,
    DateTimeOffset SavedAtUtc,
    SectorEntitySnapshot[] Entities);

/// <summary>Сохраняемая часть одной ECS-сущности. Статические компоненты повторно создаются из прототипа.</summary>
public sealed record SectorEntitySnapshot(
    long Id,
    string PrototypeId,
    string Name,
    TransformSnapshot? Transform,
    PhysicsSnapshot? Physics,
    ShipControlSnapshot? Control,
    ShipStructureSnapshot? Structure = null,
    Guid? ShipId = null,
    Guid? OwnerPlayerId = null,
    AsteroidSnapshot? Asteroid = null,
    CargoSnapshot? Cargo = null,
    StationStorageSnapshot? StationStorage = null,
    Guid? PersistentEntityId = null);

public sealed record AsteroidSnapshot(
    string ResourceId,
    int MaximumReserve,
    int RemainingReserve,
    int MaximumIntegrity = AsteroidComponent.DefaultMaximumIntegrity,
    int RemainingIntegrity = AsteroidComponent.DefaultMaximumIntegrity);
public sealed record CargoResourceSnapshot(string ResourceId, int Amount);
public sealed record CargoSnapshot(int Capacity, CargoResourceSnapshot[] Resources);
public sealed record StationStorageSnapshot(int Capacity, CargoResourceSnapshot[] Resources);

public readonly record struct Vector3Snapshot(float X, float Y, float Z)
{
    public Vector3 ToVector3() => new(X, Y, Z);
    public static Vector3Snapshot From(Vector3 value) => new(value.X, value.Y, value.Z);
}

public readonly record struct QuaternionSnapshot(float X, float Y, float Z, float W)
{
    public Quaternion ToQuaternion() => new(X, Y, Z, W);
    public static QuaternionSnapshot From(Quaternion value) => new(value.X, value.Y, value.Z, value.W);
}

public sealed record TransformSnapshot(
    Vector3Snapshot Position,
    QuaternionSnapshot Rotation,
    Vector3Snapshot Scale);

public sealed record PhysicsSnapshot(
    float Mass,
    Vector3Snapshot LinearVelocity,
    Vector3Snapshot AngularVelocity);

public sealed record ShipControlSnapshot(float Throttle, float Pitch, float Yaw, float Roll, float Strafe = 0f);

public sealed record ShipStructureSnapshot(
    int SizeX,
    int SizeY,
    int SizeZ,
    int SubdivisionBudgetCapacity,
    BlockCellSnapshot[] Blocks,
    SpatialBlockSnapshot[]? SpatialBlocks = null);

/// <summary>Полное сохраняемое состояние одного свободного OBB-экземпляра.</summary>
public readonly record struct SpatialBlockSnapshot(
    long InstanceId,
    string PrototypeId,
    ushort Health,
    Vector3Snapshot Center,
    Vector3Snapshot Size,
    QuaternionSnapshot Orientation,
    BlockShapeKind? ShapeOverride = null,
    BlockParameterSnapshot[]? Parameters = null);

public sealed record BlockParameterSnapshot(string Name, ParameterType Type, double Number = 0, string? Text = null, Vector3Snapshot? Vector = null, bool Boolean = false);

public readonly record struct BlockCellSnapshot(int X, int Y, int Z, ushort BlockId, ushort Health, string? PrototypeId = null, AdaptiveVoxelBlockSnapshot? Adaptive = null, BlockParameterSnapshot[]? Parameters = null);

/// <summary>Создание и восстановление версионированных ECS-снимков секторов.</summary>
public static class SectorSnapshotService
{
    public const int LegacyVersion = 1;
    public const int PreviousVersion = 2;
    public const int ThirdVersion = 3;
    public const int FourthVersion = 4;
    public const int FifthVersion = 5;
    public const int SixthVersion = 6;
    public const int SeventhVersion = 7;
    public const int EighthVersion = 8;
    public const int NinthVersion = 9;
    public const int TenthVersion = 10;
    public const int EleventhVersion = 11;
    public const int TwelfthVersion = 12;
    public const int ThirteenthVersion = 13;
    public const int FourteenthVersion = 14;
    public const int CurrentVersion = FourteenthVersion;

    /// <summary>Создаёт независимый сохраняемый снимок личной Builder-комнаты.</summary>
    public static ShipStructureSnapshot CaptureBuilderRoom(BlockStructure structure) =>
        CaptureStructure(structure ?? throw new ArgumentNullException(nameof(structure)));

    /// <summary>Проверяет структуру Builder-снимка без привязки к конкретному реестру блоков.</summary>
    public static void ValidateBuilderRoomStructure(ShipStructureSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateStructure(snapshot, 0, CurrentVersion);
    }

    /// <summary>Проверяет прототипы и восстанавливает Builder-структуру из полного снимка.</summary>
    public static BlockStructure RestoreBuilderRoom(
        ShipStructureSnapshot snapshot,
        BlockRegistry registry,
        string name)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateStructureAgainstRegistry(snapshot, registry, CurrentVersion);
        return RestoreStructure(snapshot, registry, name);
    }

    public static SectorSnapshot Capture(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var entities = new List<SectorEntitySnapshot>();
        foreach (Entity entity in runtime.Entities.All.OrderBy(entity => entity.Id))
        {
            // Projectiles and their one-shot visual effects are transient world entities.
            // Never resurrect them after a sector restart as inert Transform-only objects.
            if (entity.HasComponent<ProjectileComponent>()
                || entity.HasComponent<CombatEffectComponent>())
            {
                continue;
            }

            // Developer-spawned test entities are intentionally transient: they take part
            // in physics and network replication but never enter durable sector snapshots.
            if (entity.HasComponent<DeveloperSpawnedEntityComponent>())
                continue;

            // Уничтоженный корпус пока не имеет отдельного wreck lifecycle и не сохраняется.
            // Чертёж принадлежащего игроку корабля хранится отдельно в BuilderRoom.
            if (entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? destroyedShip)
                && destroyedShip is not null
                && destroyedShip.Structure.IsDestroyed)
            {
                continue;
            }

            foreach (IComponent component in entity.Components)
            {
                ComponentStatePolicy policy = ComponentStatePolicyContract.GetRequiredPolicy(component.GetType());
                if ((policy & ComponentStatePolicy.Persisted) == 0)
                    continue;

                // Persisted means the component must have an explicit, versioned codec below.
                // Runtime-only and prototype-only components are reconstructed elsewhere.
                if (component is not TransformComponent
                    and not PhysicsComponent
                    and not ShipControlComponent
                    and not ShipStructureComponent
                    and not ShipOwnershipComponent
                    and not AsteroidComponent
                    and not ShipCargoComponent
                    and not StationStorageComponent
                    and not PersistentEntityIdComponent)
                {
                    throw new NotSupportedException(
                        $"Для Persisted-компонента {component.GetType().FullName} ещё нет snapshot codec (Entity {entity.Id}).");
                }
            }

            TransformSnapshot? transform = null;
            if (entity.TryGetComponent(out TransformComponent? transformComponent) && transformComponent is not null)
            {
                transform = new TransformSnapshot(
                    Vector3Snapshot.From(transformComponent.Position),
                    QuaternionSnapshot.From(transformComponent.Rotation),
                    Vector3Snapshot.From(transformComponent.Scale));
            }

            if (transform is null)
                throw new InvalidDataException($"Entity {entity.Id} не содержит Transform и не может быть сохранена в секторе.");

            PhysicsSnapshot? physics = null;
            if (entity.TryGetComponent(out PhysicsComponent? physicsComponent) && physicsComponent is not null)
            {
                physics = new PhysicsSnapshot(
                    physicsComponent.Mass,
                    Vector3Snapshot.From(physicsComponent.LinearVelocity),
                    Vector3Snapshot.From(physicsComponent.AngularVelocity));
            }

            if (!entity.TryGetComponent(out SectorComponent? sectorComponent)
                || sectorComponent is null
                || sectorComponent.Id != runtime.Id
                || !runtime.Sectors.TryGetSector(entity.Id, out SectorId trackedSector)
                || trackedSector != runtime.Id)
            {
                throw new InvalidDataException(
                    $"Entity {entity.Id} не зарегистрирована в SectorManager runtime {runtime.Id}.");
            }

            if (!entity.TryGetComponent(out PersistentEntityIdComponent? persistentEntityId)
                || persistentEntityId is null
                || persistentEntityId.Value == Guid.Empty)
            {
                throw new InvalidDataException(
                    $"Entity {entity.Id} не имеет постоянного идентификатора; сначала зарегистрируйте её в SectorManager.");
            }

            ShipControlSnapshot? control = null;
            if (entity.TryGetComponent(out ShipControlComponent? controlComponent) && controlComponent is not null)
            {
                ShipControlState input = controlComponent.Input;
                control = new ShipControlSnapshot(input.Throttle, input.Pitch, input.Yaw, input.Roll, input.Strafe);
            }

            ShipStructureSnapshot? structure = null;
            if (entity.TryGetComponent(out ShipStructureComponent? structureComponent) && structureComponent is not null)
                structure = CaptureStructure(structureComponent.Structure);

            Guid? shipId = null;
            Guid? ownerPlayerId = null;
            if (entity.TryGetComponent(out ShipOwnershipComponent? ownership) && ownership is not null)
            {
                shipId = ownership.ShipId;
                ownerPlayerId = ownership.OwnerPlayerId;
            }

            AsteroidSnapshot? asteroid = null;
            if (entity.TryGetComponent(out AsteroidComponent? asteroidComponent) && asteroidComponent is not null)
            {
                asteroid = new AsteroidSnapshot(
                    asteroidComponent.ResourceId,
                    asteroidComponent.MaximumReserve,
                    asteroidComponent.RemainingReserve,
                    asteroidComponent.MaximumIntegrity,
                    asteroidComponent.RemainingIntegrity);
            }

            CargoSnapshot? cargo = null;
            if (entity.TryGetComponent(out ShipCargoComponent? cargoComponent) && cargoComponent is not null)
            {
                cargo = new CargoSnapshot(
                    cargoComponent.Capacity,
                    cargoComponent.Resources
                        .OrderBy(resource => resource.Key, StringComparer.Ordinal)
                        .Select(resource => new CargoResourceSnapshot(resource.Key, resource.Value))
                        .ToArray());
            }

            StationStorageSnapshot? stationStorage = null;
            if (entity.TryGetComponent(out StationStorageComponent? storageComponent) && storageComponent is not null)
            {
                stationStorage = new StationStorageSnapshot(
                    storageComponent.Capacity,
                    storageComponent.Resources
                        .OrderBy(resource => resource.Key, StringComparer.Ordinal)
                        .Select(resource => new CargoResourceSnapshot(resource.Key, resource.Value))
                        .ToArray());
            }

            entities.Add(new SectorEntitySnapshot(
                entity.Id,
                entity.PrototypeId,
                entity.Name,
                transform,
                physics,
                control,
                structure,
                shipId,
                ownerPlayerId,
                asteroid,
                cargo,
                stationStorage,
                persistentEntityId.Value));
        }

        var snapshot = new SectorSnapshot(
            CurrentVersion,
            runtime.Id,
            runtime.Descriptor.Coordinates,
            runtime.Descriptor.Type,
            runtime.Descriptor.Seed,
            runtime.Descriptor.Name,
            runtime.ContentHash,
            DateTimeOffset.UtcNow,
            entities.ToArray());

        Validate(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Восстанавливает сектор. Возвращает true, если snapshot был записан с другим content hash
    /// и успешно мигрирован на текущие PrototypeId/BlockId.
    /// </summary>
    public static bool Restore(SectorSnapshot snapshot, SectorRuntime runtime, GameContent content)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(content);
        Validate(snapshot);

        var descriptorMismatches = new List<string>();
        if (snapshot.SectorId != runtime.Id)
            descriptorMismatches.Add($"SectorId: сохранение {snapshot.SectorId}, runtime {runtime.Id}");
        if (snapshot.Coordinates != runtime.Descriptor.Coordinates)
            descriptorMismatches.Add($"Coordinates: сохранение {snapshot.Coordinates}, runtime {runtime.Descriptor.Coordinates}");
        if (snapshot.Type != runtime.Descriptor.Type)
            descriptorMismatches.Add($"Type: сохранение {snapshot.Type}, runtime {runtime.Descriptor.Type}");
        if (snapshot.Seed != runtime.Descriptor.Seed)
            descriptorMismatches.Add($"Seed: сохранение {snapshot.Seed}, runtime {runtime.Descriptor.Seed}");

        if (descriptorMismatches.Count > 0)
        {
            throw new InvalidDataException(
                $"Снимок сектора {snapshot.SectorId} не соответствует целевому сектору: " +
                string.Join("; ", descriptorMismatches) + ".");
        }

        bool contentHashChanged =
            !string.Equals(snapshot.ContentHash, content.Hash, StringComparison.Ordinal);

        if (runtime.Entities.Count != 0)
            throw new InvalidOperationException("Восстановление разрешено только в пустой SectorRuntime.");

        // Имя — отображаемые метаданные и может меняться независимо от постоянного SectorId.
        // Перед восстановлением проверяем все ссылки на текущие прототипы и блоки.
        // При любом несовместимом ID выходим до создания первой ECS-сущности.
        foreach (SectorEntitySnapshot entitySnapshot in snapshot.Entities)
        {
            PrototypeDefinition prototype;
            try
            {
                prototype = content.Prototypes.Get(entitySnapshot.PrototypeId);
            }
            catch (KeyNotFoundException exception)
            {
                throw new InvalidDataException(
                    $"Снимок сектора {snapshot.SectorId} содержит неизвестный в текущем контенте прототип " +
                    $"«{entitySnapshot.PrototypeId}» (EntityId {entitySnapshot.Id}).",
                    exception);
            }

            if (prototype.IsAbstract)
                throw new InvalidDataException($"Нельзя восстановить абстрактный прототип «{prototype.Id}».");
            if (entitySnapshot.Structure is { } shipStructure)
                ValidateStructureAgainstRegistry(shipStructure, content.Blocks, snapshot.Version);
        }

        foreach (SectorEntitySnapshot entitySnapshot in snapshot.Entities)
        {
            Entity entity = runtime.Entities.Restore(
                entitySnapshot.PrototypeId,
                entitySnapshot.Id,
                entitySnapshot.Name);

            Guid persistentId = entitySnapshot.PersistentEntityId
                ?? CreateLegacyPersistentEntityId(snapshot.SectorId, entitySnapshot.Id, entitySnapshot.PrototypeId);
            entity.SetComponent(new PersistentEntityIdComponent(persistentId));

            if (entitySnapshot.Transform is { } transform)
            {
                TransformComponent component = entity.TryGetComponent<TransformComponent>(out TransformComponent? existingTransform)
                    ? existingTransform!
                    : new TransformComponent();
                entity.SetComponent(component);
                component.Position = transform.Position.ToVector3();
                component.Rotation = transform.Rotation.ToQuaternion();
                component.Scale = transform.Scale.ToVector3();
            }

            if (entitySnapshot.Physics is { } physics)
            {
                entity.SetComponent(new PhysicsComponent(
                    physics.Mass,
                    physics.LinearVelocity.ToVector3(),
                    physics.AngularVelocity.ToVector3()));
            }

            if (entitySnapshot.Control is { } control)
            {
                ShipControlComponent component = entity.TryGetComponent<ShipControlComponent>(out ShipControlComponent? existingControl)
                    ? existingControl!
                    : new ShipControlComponent();
                component.SetInput(new ShipControlState(control.Throttle, control.Pitch, control.Yaw, control.Roll, control.Strafe));
                entity.SetComponent(component);
            }

            if (entitySnapshot.Structure is { } shipStructure)
                entity.SetComponent(new ShipStructureComponent(RestoreStructure(shipStructure, content.Blocks, entitySnapshot.Name)));

            if (entitySnapshot.ShipId is Guid shipId && entitySnapshot.OwnerPlayerId is Guid ownerPlayerId)
                entity.SetComponent(new ShipOwnershipComponent(shipId, ownerPlayerId));

            if (entitySnapshot.Asteroid is { } asteroid)
            {
                var asteroidComponent = new AsteroidComponent(
                    asteroid.ResourceId,
                    asteroid.MaximumReserve,
                    asteroid.RemainingReserve,
                    asteroid.MaximumIntegrity,
                    asteroid.RemainingIntegrity);
                entity.SetComponent(asteroidComponent);
                if (asteroidComponent.IsFractured)
                    entity.RemoveComponent<DynamicColliderComponent>();
            }
            else if (snapshot.Version < EighthVersion
                && string.Equals(entitySnapshot.PrototypeId, "asteroid_small", StringComparison.Ordinal))
            {
                // v7 and older snapshots stored only asteroid transforms/physics.
                // Give their existing asteroids the initial reserve once, then v8 persists it.
                entity.SetComponent(new AsteroidComponent());
            }

            if (entitySnapshot.Cargo is { } cargo)
            {
                entity.SetComponent(new ShipCargoComponent(
                    cargo.Capacity,
                    cargo.Resources.Select(resource =>
                        new KeyValuePair<string, int>(resource.ResourceId, resource.Amount))));
            }

            if (entitySnapshot.StationStorage is { } stationStorage)
            {
                entity.SetComponent(new StationStorageComponent(
                    stationStorage.Capacity,
                    stationStorage.Resources.Select(resource =>
                        new KeyValuePair<string, int>(resource.ResourceId, resource.Amount))));
            }

            SectorEntityLifecycleService.RegisterExisting(runtime, entity);
        }

        return contentHashChanged;
    }

    public static void Validate(SectorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version != LegacyVersion
            && snapshot.Version != PreviousVersion
            && snapshot.Version != ThirdVersion
            && snapshot.Version != FourthVersion
            && snapshot.Version != FifthVersion
            && snapshot.Version != SixthVersion
            && snapshot.Version != SeventhVersion
            && snapshot.Version != EighthVersion
            && snapshot.Version != NinthVersion
            && snapshot.Version != TenthVersion
            && snapshot.Version != EleventhVersion
            && snapshot.Version != TwelfthVersion
            && snapshot.Version != ThirteenthVersion
            && snapshot.Version != FourteenthVersion)
            throw new InvalidDataException(
                $"Неподдерживаемая версия снимка сектора {snapshot.Version}; поддерживаются версии {LegacyVersion}–{FourteenthVersion}.");
        if (!snapshot.SectorId.IsValid)
            throw new InvalidDataException("Снимок содержит пустой SectorId.");
        if (!Enum.IsDefined(snapshot.Type))
            throw new InvalidDataException("Снимок содержит неизвестный тип сектора.");
        if (string.IsNullOrWhiteSpace(snapshot.Name))
            throw new InvalidDataException("У сектора отсутствует имя.");
        if (string.IsNullOrWhiteSpace(snapshot.ContentHash))
            throw new InvalidDataException("Снимок не содержит hash игрового контента.");
        if (snapshot.SavedAtUtc == default || snapshot.Entities is null)
            throw new InvalidDataException("Снимок не содержит времени сохранения или списка сущностей.");

        var ids = new HashSet<long>();
        var persistentEntityIds = new HashSet<Guid>();
        var shipIds = new HashSet<Guid>();
        var shipOwners = new HashSet<Guid>();
        foreach (SectorEntitySnapshot entity in snapshot.Entities)
        {
            if (entity is null || entity.Id <= 0 || !ids.Add(entity.Id))
                throw new InvalidDataException("Снимок содержит пустой или повторяющийся EntityId.");
            if (string.IsNullOrWhiteSpace(entity.PrototypeId) || string.IsNullOrWhiteSpace(entity.Name))
                throw new InvalidDataException($"Сущность {entity.Id} содержит пустой прототип или имя.");

            if (snapshot.Version < TwelfthVersion && entity.PersistentEntityId is not null)
                throw new InvalidDataException("Старая версия снимка не может содержать PersistentEntityId.");

            if (snapshot.Version >= TwelfthVersion
                && (entity.PersistentEntityId is not Guid persistentId
                    || persistentId == Guid.Empty
                    || !persistentEntityIds.Add(persistentId)))
            {
                throw new InvalidDataException(
                    $"Снимок содержит пустой или повторяющийся PersistentEntityId (Entity {entity.Id}).");
            }

            if (entity.Transform is not { } transform)
                throw new InvalidDataException($"Сущность {entity.Id} не содержит обязательный Transform.");

            if (!IsFinite(transform.Position) || !IsFinite(transform.Scale)
                || !IsFinite(transform.Rotation)
                || transform.Rotation.X * transform.Rotation.X
                + transform.Rotation.Y * transform.Rotation.Y
                + transform.Rotation.Z * transform.Rotation.Z
                + transform.Rotation.W * transform.Rotation.W < 1e-8f)
            {
                throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный Transform.");
            }

            if (entity.Id == long.MaxValue)
                throw new InvalidDataException("EntityId достиг предельного значения и исчерпывает генератор ID.");

            if (entity.Physics is { } physics
                && (!float.IsFinite(physics.Mass) || physics.Mass <= 0f
                    || !IsFinite(physics.LinearVelocity) || !IsFinite(physics.AngularVelocity)))
            {
                throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный Physics.");
            }

            if (entity.Control is { } control
                && (!IsAxisValid(control.Throttle) || !IsAxisValid(control.Pitch)
                    || !IsAxisValid(control.Yaw) || !IsAxisValid(control.Roll)
                    || !IsAxisValid(control.Strafe)))
            {
                throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный ShipControl.");
            }

            if (snapshot.Version < SixthVersion && (entity.ShipId is not null || entity.OwnerPlayerId is not null))
                throw new InvalidDataException("Старая версия снимка не может содержать идентичность владельца корабля.");

            if (entity.ShipId.HasValue || entity.OwnerPlayerId.HasValue)
            {
                if (entity.ShipId is not Guid shipId || entity.OwnerPlayerId is not Guid ownerPlayerId
                    || shipId == Guid.Empty || ownerPlayerId == Guid.Empty
                    || !shipIds.Add(shipId) || !shipOwners.Add(ownerPlayerId)
                    || entity.Structure is null)
                {
                    throw new InvalidDataException("Снимок содержит некорректную или повторную идентичность корабля/владельца.");
                }
            }

            if (snapshot.Version < EighthVersion && (entity.Asteroid is not null || entity.Cargo is not null))
                throw new InvalidDataException("Старая версия снимка не может содержать состояние руды или грузового отсека.");

            if (entity.Asteroid is { } asteroidState)
            {
                if (!string.Equals(entity.PrototypeId, "asteroid_small", StringComparison.Ordinal)
                    || !AsteroidComponent.IsValidResourceId(asteroidState.ResourceId)
                    || asteroidState.MaximumReserve <= 0
                    || asteroidState.MaximumReserve > 1_000_000_000
                    || asteroidState.RemainingReserve < 0
                    || asteroidState.RemainingReserve > asteroidState.MaximumReserve
                    || asteroidState.MaximumIntegrity <= 0
                    || asteroidState.MaximumIntegrity > 1_000_000
                    || asteroidState.RemainingIntegrity < 0
                    || asteroidState.RemainingIntegrity > asteroidState.MaximumIntegrity
                    || (snapshot.Version < FourteenthVersion
                        && (asteroidState.MaximumIntegrity != AsteroidComponent.DefaultMaximumIntegrity
                            || asteroidState.RemainingIntegrity != AsteroidComponent.DefaultMaximumIntegrity)))
                {
                    throw new InvalidDataException($"Сущность {entity.Id} содержит некорректную целостность, запас или прототип астероида.");
                }
            }

            if (snapshot.Version < EleventhVersion && entity.StationStorage is not null)
                throw new InvalidDataException("Старая версия снимка не может содержать состояние станционного хранилища.");

            if (entity.StationStorage is { } stationStorageState)
            {
                if (!string.Equals(entity.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)
                    || stationStorageState.Capacity <= 0
                    || stationStorageState.Capacity > StationStorageComponent.MaximumCapacity
                    || stationStorageState.Resources is null
                    || stationStorageState.Resources.Length > StationStorageComponent.MaximumResourceKinds)
                {
                    throw new InvalidDataException($"Сущность {entity.Id} содержит некорректное станционное хранилище.");
                }

                var stationResourceIds = new HashSet<string>(StringComparer.Ordinal);
                long stationUnits = 0;
                foreach (CargoResourceSnapshot resource in stationStorageState.Resources)
                {
                    if (resource is null
                        || !AsteroidComponent.IsValidResourceId(resource.ResourceId)
                        || resource.Amount <= 0
                        || !stationResourceIds.Add(resource.ResourceId))
                    {
                        throw new InvalidDataException($"Сущность {entity.Id} содержит повторный или некорректный ресурс в хранилище.");
                    }

                    stationUnits += resource.Amount;
                }

                if (stationUnits > stationStorageState.Capacity)
                    throw new InvalidDataException($"Сущность {entity.Id} содержит ресурсы сверх вместимости хранилища.");
            }

            if (entity.Cargo is { } cargoState)
            {
                if (cargoState.Capacity <= 0
                    || cargoState.Capacity > ShipCargoComponent.MaximumCapacity
                    || cargoState.Resources is null
                    || cargoState.Resources.Length > ShipCargoComponent.MaximumResourceKinds
                    || entity.Structure is null)
                {
                    throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный грузовой отсек.");
                }

                var resourceIds = new HashSet<string>(StringComparer.Ordinal);
                long cargoUnits = 0;
                foreach (CargoResourceSnapshot resource in cargoState.Resources)
                {
                    if (resource is null
                        || !AsteroidComponent.IsValidResourceId(resource.ResourceId)
                        || resource.Amount <= 0
                        || !resourceIds.Add(resource.ResourceId))
                    {
                        throw new InvalidDataException($"Сущность {entity.Id} содержит повторный или некорректный ресурс в трюме.");
                    }
                    cargoUnits += resource.Amount;
                }

                if (cargoUnits > cargoState.Capacity)
                    throw new InvalidDataException($"Сущность {entity.Id} содержит груз сверх вместимости отсека.");
            }

            if (entity.Structure is { } structure)
            {
                if (snapshot.Version < ThirdVersion)
                    throw new InvalidDataException("Старая версия снимка не может содержать блочную сетку.");
                ValidateStructure(structure, entity.Id, snapshot.Version);
            }
        }
    }

    /// <summary>
    /// Создаёт постоянный ID для старого snapshot, в котором ещё не было отдельной
    /// идентичности world entity. Одинаковый legacy snapshot всегда мигрирует одинаково.
    /// </summary>
    private static Guid CreateLegacyPersistentEntityId(SectorId sectorId, long entityId, string prototypeId)
    {
        ReadOnlySpan<byte> domain = "Starforge.PersistentEntityId.v1"u8;
        byte[] prototypeBytes = Encoding.UTF8.GetBytes(prototypeId);
        int sectorOffset = domain.Length;
        int entityOffset = sectorOffset + 16;
        int lengthOffset = entityOffset + sizeof(long);
        int prototypeOffset = lengthOffset + sizeof(int);
        byte[] payload = new byte[prototypeOffset + prototypeBytes.Length];
        domain.CopyTo(payload.AsSpan());
        sectorId.Value.TryWriteBytes(payload.AsSpan(sectorOffset, 16));
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(entityOffset, sizeof(long)), entityId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(lengthOffset, sizeof(int)), prototypeBytes.Length);
        prototypeBytes.AsSpan().CopyTo(payload.AsSpan(prototypeOffset));

        byte[] hash = SHA256.HashData(payload);
        CryptographicOperations.ZeroMemory(payload);
        CryptographicOperations.ZeroMemory(prototypeBytes);

        // Mark this deterministic value as a custom UUID version 8 identifier.
        hash[7] = (byte)((hash[7] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        Guid result = new(hash.AsSpan(0, 16));
        CryptographicOperations.ZeroMemory(hash);
        if (result == Guid.Empty)
            throw new InvalidDataException("Не удалось создать legacy PersistentEntityId.");

        return result;
    }

    private static ShipStructureSnapshot CaptureStructure(BlockStructure structure)
    {
        if (structure.IsDestroyed || structure.Stats.DisconnectedCount != 0)
            throw new InvalidDataException("Нельзя сохранить уничтоженную или несвязанную конструкцию корабля.");
        if (structure.Grid.SizeX > 256 || structure.Grid.SizeY > 256 || structure.Grid.SizeZ > 256
            || (long)structure.Grid.SizeX * structure.Grid.SizeY * structure.Grid.SizeZ > 1_000_000)
            throw new InvalidDataException("Размер сетки корабля превышает лимит сохранения.");
        if (structure.Stats.BlockCount is 0 or > 4096)
            throw new InvalidDataException("Количество блоков корабля выходит за лимит сохранения 1..4096.");

        var blocks = new List<BlockCellSnapshot>(structure.Stats.BlockCount);
        for (int z = 0; z < structure.Grid.SizeZ; z++)
        for (int y = 0; y < structure.Grid.SizeY; y++)
        for (int x = 0; x < structure.Grid.SizeX; x++)
        {
            Block block = structure.Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            BlockDefinition definition = structure.Registry.Find(block.Id)
                ?? throw new InvalidDataException($"Неизвестный тип блока {block.Id} в сетке корабля.");
            AdaptiveVoxelBlockSnapshot? adaptive = structure.TryGetAdaptiveBlock(x, y, z, out AdaptiveVoxelBlock adaptiveBlock)
                ? adaptiveBlock.CaptureSnapshot()
                : null;
            BlockParameterSnapshot[]? parameters = null;
            if (structure.TryGetBlockParameters(x, y, z, out ParameterSet parameterSet))
                parameters = parameterSet.Names.Order(StringComparer.Ordinal)
                    .Select(name => ToParameterSnapshot(name, parameterSet.Get(name))).ToArray();

            blocks.Add(new BlockCellSnapshot(x, y, z, block.Id, block.Health, definition.PrototypeId, adaptive, parameters));
        }

        var spatialBlocks = new List<SpatialBlockSnapshot>();
        foreach (SpatialBlock spatial in structure.EnumerateSpatialBlocks())
        {
            if (structure.IsLegacySpatialBlock(spatial.InstanceId))
                continue;

            BlockDefinition definition = structure.Registry.Find(spatial.Block.Id)
                ?? throw new InvalidDataException($"Неизвестный тип freeform-блока {spatial.Block.Id}.");
            BlockParameterSnapshot[]? parameters = null;
            if (structure.TryGetSpatialBlockParameters(spatial.InstanceId, out ParameterSet parameterSet))
                parameters = parameterSet.Names.Order(StringComparer.Ordinal)
                    .Select(name => ToParameterSnapshot(name, parameterSet.Get(name))).ToArray();

            spatialBlocks.Add(new SpatialBlockSnapshot(
                spatial.InstanceId,
                definition.PrototypeId,
                spatial.Block.Health,
                Vector3Snapshot.From(spatial.Geometry.Center),
                Vector3Snapshot.From(spatial.Geometry.Dimensions.Value),
                QuaternionSnapshot.From(spatial.Geometry.Orientation),
                spatial.ShapeOverride,
                parameters));
        }

        if (blocks.Count + spatialBlocks.Count > BlockStructure.MaximumSpatialBlockCount)
            throw new InvalidDataException("Количество grid и freeform блоков превышает лимит сохранения.");

        return new ShipStructureSnapshot(
            structure.Grid.SizeX, structure.Grid.SizeY, structure.Grid.SizeZ,
            structure.SubdivisionBudget.Capacity, blocks.ToArray(), spatialBlocks.ToArray());
    }

    private static BlockStructure RestoreStructure(ShipStructureSnapshot snapshot, BlockRegistry registry, string name)
    {
        var structure = new BlockStructure(name, snapshot.SizeX, snapshot.SizeY, snapshot.SizeZ, registry,
            subdivisionBudgetCapacity: snapshot.SubdivisionBudgetCapacity);
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            ushort blockId = cell.PrototypeId is { } prototypeId ? registry.Get(prototypeId).Id : cell.BlockId;
            structure.Grid.SetBlock(cell.X, cell.Y, cell.Z, new Block(blockId, cell.Health));
        }

        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            if (cell.Adaptive is { } adaptive && !structure.TryRestoreAdaptiveBlock(cell.X, cell.Y, cell.Z, adaptive))
                throw new InvalidDataException("Не удалось восстановить adaptive voxel tree блока.");
            if (cell.Parameters is { } parameters)
            foreach (BlockParameterSnapshot parameter in parameters)
                if (!structure.SetBlockParameter(cell.X, cell.Y, cell.Z, parameter.Name, FromParameterSnapshot(parameter)))
                    throw new InvalidDataException("Не удалось восстановить параметры блока.");
        }

        structure.Refresh();

        SpatialBlockSnapshot[] spatialSnapshots = snapshot.SpatialBlocks ?? [];
        if (spatialSnapshots.Length > 0)
        {
            var spatialBlocks = new SpatialBlock[spatialSnapshots.Length];
            for (int i = 0; i < spatialSnapshots.Length; i++)
            {
                SpatialBlockSnapshot saved = spatialSnapshots[i];
                BlockDefinition definition = registry.Get(saved.PrototypeId);
                if (!BlockDimensions.TryCreate(saved.Size.ToVector3(), out BlockDimensions dimensions))
                    throw new InvalidDataException("Сохранённый freeform-блок содержит недопустимые размеры.");

                Quaternion orientation = saved.Orientation.ToQuaternion();
                var geometry = new BlockInstanceGeometry(saved.Center.ToVector3(), dimensions, orientation);
                spatialBlocks[i] = new SpatialBlock(
                    saved.InstanceId,
                    new Block(definition.Id, saved.Health),
                    geometry,
                    saved.ShapeOverride);
            }

            if (!structure.TryReplaceSpatialBlocks(spatialBlocks))
                throw new InvalidDataException("Не удалось восстановить freeform-блоки: пересечение, недопустимая геометрия или потеря связи с ядром.");

            foreach (SpatialBlockSnapshot saved in spatialSnapshots)
            {
                if (saved.Parameters is not { } parameters)
                    continue;

                foreach (BlockParameterSnapshot parameter in parameters)
                    if (!structure.SetSpatialBlockParameter(
                            saved.InstanceId, parameter.Name, FromParameterSnapshot(parameter)))
                        throw new InvalidDataException("Не удалось восстановить параметры freeform-блока.");
            }
        }

        structure.Refresh();
        if (structure.IsDestroyed || structure.Stats.DisconnectedCount != 0)
            throw new InvalidDataException("Сохранённая конструкция корабля не связана с ядром.");
        return structure;
    }

    private static void ValidateStructureAgainstRegistry(ShipStructureSnapshot snapshot, BlockRegistry registry, int version)
    {
        ValidateStructure(snapshot, 0, version);
        int coreCount = 0;
        int adaptiveSplitCount = 0;
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            BlockDefinition? definition = version >= FourthVersion && cell.PrototypeId is { } stableId
                ? registry.TryGet(stableId, out BlockDefinition found) ? found : null
                : registry.Find(cell.BlockId);
            if (definition is null || cell.Health == 0 || cell.Health > definition.MaxHealth
                || (version >= FourthVersion && string.IsNullOrWhiteSpace(cell.PrototypeId)))
                throw new InvalidDataException($"Снимок корабля содержит неизвестный или повреждённый тип блока {cell.BlockId}.");
            if (definition.IsCore)
            {
                coreCount++;
                if ((cell.X, cell.Y, cell.Z) != (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2))
                    throw new InvalidDataException("Блок-ядро может находиться только в центральной ячейке.");
            }
            if (cell.Adaptive is { } adaptive)
            {
                var expectedMaterial = new VoxelMaterial(definition.Mass, 1f, definition.MaxHealth);
                if (adaptive.Size != Vector3.One)
                    throw new InvalidDataException("Размер adaptive voxel tree должен совпадать с размером ячейки блока.");
                _ = AdaptiveVoxelBlock.RestoreSnapshot(adaptive, expectedMaterial: expectedMaterial);
                adaptiveSplitCount += CountAdaptiveSplits(adaptive.Root);
            }
            if ((cell.X, cell.Y, cell.Z) == (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2)
                && !definition.IsCore)
                throw new InvalidDataException("В центре конструкции должен находиться блок-ядро.");
        }
        if (coreCount != 1)
            throw new InvalidDataException("Конструкция должна содержать ровно одно ядро.");
        if (adaptiveSplitCount > snapshot.SubdivisionBudgetCapacity)
            throw new InvalidDataException("Суммарное дерево корабля превышает общий subdivision budget.");

        // Legacy-only snapshots use the original grid connectivity check. When freeform blocks
        // exist, they may legitimately connect two grid regions, so validate the complete OBB
        // contact graph below instead of rejecting an otherwise valid mixed structure here.
        if (snapshot.SpatialBlocks is not { Length: > 0 })
        {
            int coreIndex = snapshot.SizeX / 2
                + snapshot.SizeX * (snapshot.SizeY / 2 + snapshot.SizeY * (snapshot.SizeZ / 2));
        var occupied = new HashSet<int>(snapshot.Blocks.Select(block =>
            block.X + snapshot.SizeX * (block.Y + snapshot.SizeY * block.Z)));
        var connected = new HashSet<int> { coreIndex };
        var queue = new Queue<int>();
        queue.Enqueue(coreIndex);
        ReadOnlySpan<(int X, int Y, int Z)> directions =
            [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

        while (queue.Count > 0)
        {
            int index = queue.Dequeue();
            int x = index % snapshot.SizeX;
            int y = index / snapshot.SizeX % snapshot.SizeY;
            int z = index / (snapshot.SizeX * snapshot.SizeY);
            foreach (var (dx, dy, dz) in directions)
            {
                int nx = x + dx, ny = y + dy, nz = z + dz;
                if ((uint)nx >= (uint)snapshot.SizeX || (uint)ny >= (uint)snapshot.SizeY
                    || (uint)nz >= (uint)snapshot.SizeZ)
                    continue;

                int neighbor = nx + snapshot.SizeX * (ny + snapshot.SizeY * nz);
                if (occupied.Contains(neighbor) && connected.Add(neighbor))
                    queue.Enqueue(neighbor);
            }
        }

            if (connected.Count != occupied.Count)
                throw new InvalidDataException("Сохранённая конструкция содержит блоки, не связанные с ядром.");
        }

        ValidateSpatialBlocksAgainstRegistry(snapshot, registry);
    }

    private static void ValidateSpatialBlocksAgainstRegistry(ShipStructureSnapshot snapshot, BlockRegistry registry)
    {
        SpatialBlockSnapshot[] spatialSnapshots = snapshot.SpatialBlocks ?? [];
        if (spatialSnapshots.Length == 0)
            return;

        var validation = new BlockStructure(
            "Spatial persistence validation",
            snapshot.SizeX,
            snapshot.SizeY,
            snapshot.SizeZ,
            registry,
            subdivisionBudgetCapacity: snapshot.SubdivisionBudgetCapacity);

        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            BlockDefinition definition = cell.PrototypeId is { } prototypeId
                ? registry.Get(prototypeId)
                : registry.Find(cell.BlockId)
                    ?? throw new InvalidDataException("Снимок содержит неизвестный legacy-прототип блока.");
            validation.Grid.SetBlock(cell.X, cell.Y, cell.Z, new Block(definition.Id, cell.Health));
            if (cell.Parameters is { } parameters)
            foreach (BlockParameterSnapshot parameter in parameters)
                if (!validation.SetBlockParameter(cell.X, cell.Y, cell.Z, parameter.Name, FromParameterSnapshot(parameter)))
                    throw new InvalidDataException("Не удалось применить параметры при проверке spatial-геометрии.");
        }

        validation.Refresh();
        var spatialBlocks = new SpatialBlock[spatialSnapshots.Length];
        for (int i = 0; i < spatialSnapshots.Length; i++)
        {
            SpatialBlockSnapshot saved = spatialSnapshots[i];
            BlockDefinition? definition = registry.TryGet(saved.PrototypeId, out BlockDefinition found)
                ? found
                : null;
            if (definition is null || !definition.Buildable
                || definition.IsCore || saved.Health == 0
                || (saved.ShapeOverride is { } shape && !Enum.IsDefined(shape))
                || !BlockDimensions.TryCreate(saved.Size.ToVector3(), out BlockDimensions dimensions))
                throw new InvalidDataException("Снимок содержит недопустимый freeform prototype, размер или здоровье.");

            ushort maximumHealth = definition.GetMaximumHealth(dimensions, saved.ShapeOverride);
            if (saved.Health > maximumHealth)
                throw new InvalidDataException("Здоровье freeform-блока превышает его физическую прочность.");

            var geometry = new BlockInstanceGeometry(
                saved.Center.ToVector3(),
                dimensions,
                saved.Orientation.ToQuaternion());
            spatialBlocks[i] = new SpatialBlock(
                saved.InstanceId,
                new Block(definition.Id, saved.Health),
                geometry,
                saved.ShapeOverride);
        }

        if (!validation.TryReplaceSpatialBlocks(spatialBlocks))
            throw new InvalidDataException("Freeform-блоки содержат пересечения или не соединены с ядром корабля.");

        foreach (SpatialBlockSnapshot saved in spatialSnapshots)
        {
            if (saved.Parameters is not { } parameters)
                continue;

            foreach (BlockParameterSnapshot parameter in parameters)
                if (!validation.SetSpatialBlockParameter(
                        saved.InstanceId, parameter.Name, FromParameterSnapshot(parameter)))
                    throw new InvalidDataException("Не удалось проверить параметры freeform-блока.");
        }
    }

    private static void ValidateStructure(ShipStructureSnapshot snapshot, long entityId, int version)
    {
        if (snapshot.SizeX <= 0 || snapshot.SizeY <= 0 || snapshot.SizeZ <= 0
            || snapshot.SizeX > 256 || snapshot.SizeY > 256 || snapshot.SizeZ > 256
            || (long)snapshot.SizeX * snapshot.SizeY * snapshot.SizeZ > 1_000_000
            || snapshot.SubdivisionBudgetCapacity is < 0 or > 1_000_000
            || snapshot.Blocks is null || snapshot.Blocks.Length is 0 or > 4096
            || (snapshot.SpatialBlocks?.Length ?? 0) > BlockStructure.MaximumSpatialBlockCount
            || snapshot.Blocks.Length + (snapshot.SpatialBlocks?.Length ?? 0) > BlockStructure.MaximumSpatialBlockCount
            || (version < FifthVersion && snapshot.SpatialBlocks is { Length: > 0 }))
            throw new InvalidDataException($"Сущность {entityId} содержит недопустимую сетку корабля.");

        var indexes = new HashSet<int>();
        bool hasCore = false;
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            if ((uint)cell.X >= (uint)snapshot.SizeX || (uint)cell.Y >= (uint)snapshot.SizeY
                || (uint)cell.Z >= (uint)snapshot.SizeZ
                || (version < FourthVersion ? cell.BlockId == 0 : string.IsNullOrWhiteSpace(cell.PrototypeId))
                || cell.Health == 0)
                throw new InvalidDataException($"Сущность {entityId} содержит некорректную ячейку корабля.");

            int index = cell.X + snapshot.SizeX * (cell.Y + snapshot.SizeY * cell.Z);
            if (!indexes.Add(index))
                throw new InvalidDataException($"Сущность {entityId} содержит повторяющуюся ячейку корабля.");

            if (version < FourthVersion && (cell.Adaptive is not null || cell.Parameters is not null || cell.PrototypeId is not null))
                throw new InvalidDataException("Старая версия снимка содержит поля блочной сетки из будущего формата.");
            if (cell.Parameters is { } parameters)
            {
                if (parameters.Length > 128 || parameters.Select(parameter => parameter.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Length)
                    throw new InvalidDataException("Снимок содержит слишком много или повторяющиеся параметры блока.");
                foreach (BlockParameterSnapshot parameter in parameters)
                    ValidateParameter(parameter);
            }
            if (cell.Adaptive is { } adaptive)
            {
                if (adaptive.Size != Vector3.One)
                    throw new InvalidDataException("Размер adaptive voxel tree должен совпадать с размером ячейки блока.");
                _ = AdaptiveVoxelBlock.RestoreSnapshot(adaptive);
            }

            if ((cell.X, cell.Y, cell.Z) == (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2))
                hasCore = true;
        }

        if (!hasCore)
            throw new InvalidDataException($"Сущность {entityId} не содержит ядро корабля.");

        SpatialBlockSnapshot[] spatialBlocks = snapshot.SpatialBlocks ?? [];
        var spatialIds = new HashSet<long>();
        foreach (SpatialBlockSnapshot spatial in spatialBlocks)
        {
            if (spatial.InstanceId <= 0 || spatial.InstanceId == long.MaxValue || !spatialIds.Add(spatial.InstanceId)
                || string.IsNullOrWhiteSpace(spatial.PrototypeId)
                || spatial.PrototypeId.Length > 256
                || spatial.Health == 0
                || !IsFinite(spatial.Center)
                || !IsFinite(spatial.Size)
                || !BlockDimensions.IsSupported(spatial.Size.ToVector3())
                || !IsFinite(spatial.Orientation)
                || (spatial.ShapeOverride is { } shape && !Enum.IsDefined(shape)))
                throw new InvalidDataException($"Сущность {entityId} содержит некорректный freeform-блок.");

            Quaternion rotation = spatial.Orientation.ToQuaternion();
            float rotationLength = rotation.LengthSquared();
            if (!float.IsFinite(rotationLength) || rotationLength < 1e-12f)
                throw new InvalidDataException($"Сущность {entityId} содержит некорректную ориентацию freeform-блока.");

            if (spatial.Parameters is { } parameters)
            {
                if (version < ThirteenthVersion)
                    throw new InvalidDataException("Старая версия снимка содержит параметры freeform-блоков из будущего формата.");
                if (parameters.Length > 128
                    || parameters.Select(parameter => parameter.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Length)
                    throw new InvalidDataException("Снимок содержит слишком много или повторяющиеся параметры freeform-блока.");
                foreach (BlockParameterSnapshot parameter in parameters)
                    ValidateParameter(parameter);
            }
        }
    }


    private static int CountAdaptiveSplits(AdaptiveVoxelNodeSnapshot node) =>
        (node.Children is null ? 0 : 1 + node.Children.Sum(CountAdaptiveSplits));

    private static BlockParameterSnapshot ToParameterSnapshot(string name, ParameterValue value) => value.Type switch
    {
        ParameterType.Number => new(name, value.Type, Number: value.AsNumber()),
        ParameterType.Text => new(name, value.Type, Text: value.AsText()),
        ParameterType.Vector3 => new(name, value.Type, Vector: Vector3Snapshot.From(value.AsVector())),
        ParameterType.Boolean => new(name, value.Type, Boolean: value.AsBoolean()),
        _ => throw new InvalidDataException($"Неизвестный тип параметра {value.Type}.")
    };

    private static ParameterValue FromParameterSnapshot(BlockParameterSnapshot value) => value.Type switch
    {
        ParameterType.Number => ParameterValue.Number(value.Number),
        ParameterType.Text => ParameterValue.Text(value.Text ?? string.Empty),
        ParameterType.Vector3 when value.Vector is { } vector => ParameterValue.Vector(vector.ToVector3()),
        ParameterType.Boolean => ParameterValue.Boolean(value.Boolean),
        _ => throw new InvalidDataException($"Некорректное значение параметра {value.Name}.")
    };

    private static void ValidateParameter(BlockParameterSnapshot value)
    {
        if (string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 256)
            throw new InvalidDataException("Имя параметра блока недопустимо.");
        bool valid = value.Type switch
        {
            ParameterType.Number => double.IsFinite(value.Number) && value.Text is null && value.Vector is null,
            ParameterType.Text => value.Text is not null && value.Text.Length <= 4096 && value.Vector is null,
            ParameterType.Vector3 => value.Vector is { } vector && IsFinite(vector),
            ParameterType.Boolean => value.Text is null && value.Vector is null,
            _ => false
        };
        if (!valid)
            throw new InvalidDataException($"Параметр блока «{value.Name}» содержит неверное значение.");
    }

    private static bool IsAxisValid(float value) => float.IsFinite(value) && value is >= -1f and <= 1f;

    private static bool IsFinite(Vector3Snapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(QuaternionSnapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}

