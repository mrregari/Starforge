using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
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
    ShipControlSnapshot? Control,
    ShipStructureSnapshot? Structure = null);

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

public sealed record ShipStructureSnapshot(int SizeX, int SizeY, int SizeZ, int SubdivisionBudgetCapacity, BlockCellSnapshot[] Blocks);

public readonly record struct BlockCellSnapshot(int X, int Y, int Z, ushort BlockId, ushort Health);

/// <summary>Создание и восстановление версионированных ECS-снимков секторов.</summary>
public static class SectorSnapshotService
{
    public const int LegacyVersion = 1;
    public const int PreviousVersion = 2;
    public const int CurrentVersion = 3;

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
                    and not ShipBlockComponent
                    and not ShipStructureComponent)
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
                control = new ShipControlSnapshot(input.Throttle, input.Pitch, input.Yaw, input.Roll, input.Strafe);
            }

            ShipStructureSnapshot? structure = null;
            if (entity.TryGetComponent(out ShipStructureComponent? structureComponent) && structureComponent is not null)
                structure = CaptureStructure(structureComponent.Structure);

            entities.Add(new SectorEntitySnapshot(
                entity.Id,
                entity.PrototypeId,
                entity.Name,
                transform,
                physics,
                control,
                structure));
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
            || !string.Equals(snapshot.Name, runtime.Descriptor.Name, StringComparison.Ordinal)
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
            if (entitySnapshot.Structure is { } shipStructure)
                ValidateStructureAgainstRegistry(shipStructure, content.Blocks);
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
                component.SetInput(new ShipControlState(control.Throttle, control.Pitch, control.Yaw, control.Roll, control.Strafe));
                entity.SetComponent(component);
            }

            if (entitySnapshot.Structure is { } shipStructure)
                entity.SetComponent(new ShipStructureComponent(RestoreStructure(shipStructure, content.Blocks, entitySnapshot.Name)));

            entity.SetComponent(new SectorComponent(runtime.Id));
            runtime.Sectors.Register(entity, runtime.Id);
        }
    }

    public static void Validate(SectorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version != LegacyVersion && snapshot.Version != PreviousVersion && snapshot.Version != CurrentVersion)
            throw new InvalidDataException(
                $"Неподдерживаемая версия снимка сектора {snapshot.Version}; поддерживаются версии {LegacyVersion}, {PreviousVersion} и {CurrentVersion}.");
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
                    || !IsAxisValid(control.Yaw) || !IsAxisValid(control.Roll)
                    || !IsAxisValid(control.Strafe)))
            {
                throw new InvalidDataException($"Сущность {entity.Id} содержит некорректный ShipControl.");
            }

            if (entity.Structure is { } structure)
            {
                if (snapshot.Version < CurrentVersion)
                    throw new InvalidDataException("Старая версия снимка не может содержать блочную сетку.");
                ValidateStructure(structure, entity.Id);
            }
        }
    }

    private static ShipStructureSnapshot CaptureStructure(BlockStructure structure)
    {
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

            if (structure.TryGetAdaptiveBlock(x, y, z, out _)
                || structure.TryGetBlockParameters(x, y, z, out _))
                throw new NotSupportedException(
                    "Сохранение адаптивных voxel-деревьев и индивидуальных параметров блоков ещё не реализовано.");

            blocks.Add(new BlockCellSnapshot(x, y, z, block.Id, block.Health));
        }

        return new ShipStructureSnapshot(
            structure.Grid.SizeX, structure.Grid.SizeY, structure.Grid.SizeZ,
            structure.SubdivisionBudget.Capacity, blocks.ToArray());
    }

    private static BlockStructure RestoreStructure(ShipStructureSnapshot snapshot, BlockRegistry registry, string name)
    {
        var structure = new BlockStructure(name, snapshot.SizeX, snapshot.SizeY, snapshot.SizeZ, registry,
            subdivisionBudgetCapacity: snapshot.SubdivisionBudgetCapacity);
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
            structure.Grid.SetBlock(cell.X, cell.Y, cell.Z, new Block(cell.BlockId, cell.Health));

        structure.Refresh();
        if (structure.IsDestroyed || structure.Stats.DisconnectedCount != 0)
            throw new InvalidDataException("Сохранённая конструкция корабля не связана с ядром.");
        return structure;
    }

    private static void ValidateStructureAgainstRegistry(ShipStructureSnapshot snapshot, BlockRegistry registry)
    {
        ValidateStructure(snapshot, 0);
        int coreCount = 0;
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            BlockDefinition? definition = registry.Find(cell.BlockId);
            if (definition is null || cell.Health == 0 || cell.Health > definition.MaxHealth)
                throw new InvalidDataException($"Снимок корабля содержит неизвестный или повреждённый тип блока {cell.BlockId}.");
            if (definition.IsCore)
            {
                coreCount++;
                if ((cell.X, cell.Y, cell.Z) != (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2))
                    throw new InvalidDataException("Блок-ядро может находиться только в центральной ячейке.");
            }
            if ((cell.X, cell.Y, cell.Z) == (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2)
                && !definition.IsCore)
                throw new InvalidDataException("В центре конструкции должен находиться блок-ядро.");
        }
        if (coreCount != 1)
            throw new InvalidDataException("Конструкция должна содержать ровно одно ядро.");

        // Validate connectivity before creating any ECS entities during Restore.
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

    private static void ValidateStructure(ShipStructureSnapshot snapshot, long entityId)
    {
        if (snapshot.SizeX <= 0 || snapshot.SizeY <= 0 || snapshot.SizeZ <= 0
            || snapshot.SizeX > 256 || snapshot.SizeY > 256 || snapshot.SizeZ > 256
            || (long)snapshot.SizeX * snapshot.SizeY * snapshot.SizeZ > 1_000_000
            || snapshot.SubdivisionBudgetCapacity is < 0 or > 1_000_000
            || snapshot.Blocks is null || snapshot.Blocks.Length is 0 or > 4096)
            throw new InvalidDataException($"Сущность {entityId} содержит недопустимую сетку корабля.");

        var indexes = new HashSet<int>();
        bool hasCore = false;
        foreach (BlockCellSnapshot cell in snapshot.Blocks)
        {
            if ((uint)cell.X >= (uint)snapshot.SizeX || (uint)cell.Y >= (uint)snapshot.SizeY
                || (uint)cell.Z >= (uint)snapshot.SizeZ || cell.BlockId == 0 || cell.Health == 0)
                throw new InvalidDataException($"Сущность {entityId} содержит некорректную ячейку корабля.");

            int index = cell.X + snapshot.SizeX * (cell.Y + snapshot.SizeY * cell.Z);
            if (!indexes.Add(index))
                throw new InvalidDataException($"Сущность {entityId} содержит повторяющуюся ячейку корабля.");

            if ((cell.X, cell.Y, cell.Z) == (snapshot.SizeX / 2, snapshot.SizeY / 2, snapshot.SizeZ / 2))
                hasCore = true;
        }

        if (!hasCore)
            throw new InvalidDataException($"Сущность {entityId} не содержит ядро корабля.");
    }

    private static bool IsAxisValid(float value) => float.IsFinite(value) && value is >= -1f and <= 1f;

    private static bool IsFinite(Vector3Snapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(QuaternionSnapshot value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}

