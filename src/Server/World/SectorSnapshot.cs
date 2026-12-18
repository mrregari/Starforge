using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.Entities;
using Engine.Prototypes;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;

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
    ShipControlSnapshot? Control);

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

public sealed record ShipControlSnapshot(float Throttle, float Pitch, float Yaw, float Roll);

/// <summary>Создание и восстановление версионированных ECS-снимков секторов.</summary>
public static class SectorSnapshotService
{
    public const int CurrentVersion = 1;

    public static SectorSnapshot Capture(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var entities = new List<SectorEntitySnapshot>();
        foreach (Entity entity in runtime.Entities.All.OrderBy(entity => entity.Id))
        {
            foreach (IComponent component in entity.Components)
            {
                if (component is not TransformComponent
                    and not PhysicsComponent
                    and not SectorComponent
                    and not ShipControlComponent
                    and not ShipBlockComponent)
                {
                    throw new NotSupportedException(
                        $"Сохранение компонента {component.GetType().FullName} пока не реализовано (Entity {entity.Id}).");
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

            if (entity.TryGetComponent(out SectorComponent? sectorComponent)
                && sectorComponent is not null
                && sectorComponent.Id != runtime.Id)
            {
                throw new InvalidDataException(
                    $"Entity {entity.Id} помечена сектором {sectorComponent.Id}, но находится в runtime {runtime.Id}.");
            }

            ShipControlSnapshot? control = null;
            if (entity.TryGetComponent(out ShipControlComponent? controlComponent) && controlComponent is not null)
            {
                ShipControlState input = controlComponent.Input;
                control = new ShipControlSnapshot(input.Throttle, input.Pitch, input.Yaw, input.Roll);
            }

            entities.Add(new SectorEntitySnapshot(
                entity.Id,
                entity.PrototypeId,
                entity.Name,
                transform,
                physics,
                control));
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

    public static void Restore(SectorSnapshot snapshot, SectorRuntime runtime, GameContent content)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(content);
        Validate(snapshot);

        if (snapshot.SectorId != runtime.Id
            || snapshot.Coordinates != runtime.Descriptor.Coordinates
            || snapshot.Type != runtime.Descriptor.Type
            || snapshot.Seed != runtime.Descriptor.Seed
            || !string.Equals(snapshot.ContentHash, content.Hash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Снимок не соответствует описанию целевого сектора.");
        }

        if (runtime.Entities.Count != 0)
            throw new InvalidOperationException("Восстановление разрешено только в пустой SectorRuntime.");

        // Проверяем все прототипы до изменения runtime, чтобы ошибка не оставила частично загруженный сектор.
        foreach (SectorEntitySnapshot entitySnapshot in snapshot.Entities)
        {
            PrototypeDefinition prototype = content.Prototypes.Get(entitySnapshot.PrototypeId);
            if (prototype.IsAbstract)
                throw new InvalidDataException($"Нельзя восстановить абстрактный прототип «{prototype.Id}».");
        }

        foreach (SectorEntitySnapshot entitySnapshot in snapshot.Entities)
        {
            Entity entity = runtime.Entities.Restore(
                entitySnapshot.PrototypeId,
                entitySnapshot.Id,
                entitySnapshot.Name);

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
                component.SetInput(new ShipControlState(control.Throttle, control.Pitch, control.Yaw, control.Roll));
                entity.SetComponent(component);
            }

            entity.SetComponent(new SectorComponent(runtime.Id));
            runtime.Sectors.Register(entity, runtime.Id);
        }
    }

    public static void Validate(SectorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version != CurrentVersion)
            throw new InvalidDataException(
                $"Неподдерживаемая версия снимка сектора {snapshot.Version}; текущая версия {CurrentVersion}.");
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
        foreach (SectorEntitySnapshot entity in snapshot.Entities)
        {
            if (entity is null || entity.Id <= 0 || !ids.Add(entity.Id))
                throw new InvalidDataException("Снимок содержит пустой или повторяющийся EntityId.");
            if (string.IsNullOrWhiteSpace(entity.PrototypeId) || string.IsNullOrWhiteSpace(entity.Name))
                throw new InvalidDataException($"Сущность {entity.Id} содержит пустой прототип или имя.");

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
                    || !IsAxisValid(control.Yaw) || !IsAxisValid(control.Roll)))
            {
                throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный ShipControl.");
            }
        }
    }

    private static bool IsAxisValid(float value) => float.IsFinite(value) && value is >= -1f and <= 1f;

    private static bool IsFinite(Vector3Snapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(QuaternionSnapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}

/// <summary>Хранилище файловых снимков. Запись выполняется через временный файл и атомарное переименование.</summary>
public sealed class FileSectorSnapshotStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        IncludeFields = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _rootDirectory;

    public FileSectorSnapshotStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
    }

    public async Task SaveAsync(SectorSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        SectorSnapshotService.Validate(snapshot);
        Directory.CreateDirectory(_rootDirectory);

        string destination = GetPath(snapshot.SectorId);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16_384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public async Task<SectorSnapshot?> LoadAsync(
        SectorId sectorId, CancellationToken cancellationToken = default)
    {
        if (!sectorId.IsValid)
            throw new ArgumentException("Требуется действительный SectorId.", nameof(sectorId));

        string path = GetPath(sectorId);
        if (!File.Exists(path))
            return null;

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16_384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        SectorSnapshot? snapshot = await JsonSerializer.DeserializeAsync<SectorSnapshot>(
            stream, JsonOptions, cancellationToken);
        if (snapshot is null)
            throw new InvalidDataException($"Файл снимка сектора {sectorId} пуст.");
        SectorSnapshotService.Validate(snapshot);
        if (snapshot.SectorId != sectorId)
            throw new InvalidDataException("SectorId внутри файла не совпадает с запрошенным сектором.");
        return snapshot;
    }

    public Task<bool> DeleteAsync(SectorId sectorId)
    {
        if (!sectorId.IsValid)
            throw new ArgumentException("Требуется действительный SectorId.", nameof(sectorId));

        string path = GetPath(sectorId);
        bool existed = File.Exists(path);
        if (existed)
            File.Delete(path);
        return Task.FromResult(existed);
    }

    private string GetPath(SectorId sectorId) =>
        Path.Combine(_rootDirectory, $"sector-{sectorId.Value:N}.json");
}
