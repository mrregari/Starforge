using System.Security.Cryptography;
using System.Text;
using System.Numerics;
using GameShared.World;
using Engine.Parameters;
using Engine.Structures;
using GameShared.Components;

namespace Starforge.Server.World;

/// <summary>
/// Компактный бинарный формат снимка сектора. Формат не зависит от JSON и не использует
/// автоматически создаваемую сериализатором схему.
/// </summary>
public static class SectorSnapshotBinaryCodec
{
    public const int MaximumPayloadBytes = 256 * 1024 * 1024;
    private const int MaximumEntityCount = 1_000_000;
    private const int MaximumStringBytes = 16_384;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Serialize(SectorSnapshot snapshot)
    {
        SectorSnapshotService.Validate(snapshot);
        if (snapshot.Entities.Length > MaximumEntityCount)
            throw new InvalidDataException($"Сектор содержит больше {MaximumEntityCount} сущностей.");

        using var buffer = new MemoryStream();
        try
        {
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(snapshot.Version);
                writer.Write(snapshot.SectorId.Value.ToByteArray());
                writer.Write(snapshot.Coordinates.X);
                writer.Write(snapshot.Coordinates.Y);
                writer.Write(snapshot.Coordinates.Z);
                writer.Write((int)snapshot.Type);
                writer.Write(snapshot.Seed);
                WriteString(writer, snapshot.Name);
                WriteString(writer, snapshot.ContentHash);
                writer.Write(snapshot.SavedAtUtc.ToUnixTimeMilliseconds());
                writer.Write(snapshot.Entities.Length);

                foreach (SectorEntitySnapshot entity in snapshot.Entities)
                {
                    writer.Write(entity.Id);
                    WriteString(writer, entity.PrototypeId);
                    WriteString(writer, entity.Name);

                    writer.Write(entity.Transform is not null);
                    if (entity.Transform is { } transform)
                    {
                        WriteVector3(writer, transform.Position);
                        WriteQuaternion(writer, transform.Rotation);
                        WriteVector3(writer, transform.Scale);
                    }

                    writer.Write(entity.Physics is not null);
                    if (entity.Physics is { } physics)
                    {
                        writer.Write(physics.Mass);
                        WriteVector3(writer, physics.LinearVelocity);
                        WriteVector3(writer, physics.AngularVelocity);
                    }

                    writer.Write(entity.Control is not null);
                    if (entity.Control is { } control)
                    {
                        writer.Write(control.Throttle);
                        writer.Write(control.Pitch);
                        writer.Write(control.Yaw);
                        writer.Write(control.Roll);
                        if (snapshot.Version >= SectorSnapshotService.PreviousVersion)
                            writer.Write(control.Strafe);
                    }

                    if (snapshot.Version >= SectorSnapshotService.ThirdVersion)
                    {
                        writer.Write(entity.Structure is not null);
                        if (entity.Structure is { } structure)
                        {
                            writer.Write(structure.SizeX);
                            writer.Write(structure.SizeY);
                            writer.Write(structure.SizeZ);
                            writer.Write(structure.SubdivisionBudgetCapacity);
                            writer.Write(structure.Blocks.Length);
                            foreach (BlockCellSnapshot block in structure.Blocks)
                            {
                                writer.Write(block.X);
                                writer.Write(block.Y);
                                writer.Write(block.Z);
                                if (snapshot.Version >= SectorSnapshotService.FourthVersion)
                                    WriteString(writer, block.PrototypeId ?? throw new InvalidDataException("Отсутствует стабильный ID прототипа блока."));
                                else
                                    writer.Write(block.BlockId);
                                writer.Write(block.Health);
                                if (snapshot.Version >= SectorSnapshotService.FourthVersion)
                                {
                                    writer.Write(block.Adaptive is not null);
                                    if (block.Adaptive is { } adaptive)
                                        WriteAdaptive(writer, adaptive);
                                    int parameterCount = block.Parameters?.Length ?? 0;
                                    writer.Write(parameterCount);
                                    if (block.Parameters is { } parameters)
                                    foreach (BlockParameterSnapshot parameter in parameters)
                                    {
                                        WriteString(writer, parameter.Name);
                                        writer.Write((byte)parameter.Type);
                                        switch (parameter.Type)
                                        {
                                            case ParameterType.Number: writer.Write(parameter.Number); break;
                                            case ParameterType.Text: WriteString(writer, parameter.Text!); break;
                                            case ParameterType.Vector3: WriteVector3(writer, parameter.Vector!.Value); break;
                                            case ParameterType.Boolean: writer.Write(parameter.Boolean); break;
                                            default: throw new InvalidDataException("Неизвестный тип параметра блока.");
                                        }
                                    }
                                }
                            }

                            if (snapshot.Version >= SectorSnapshotService.FifthVersion)
                            {
                                SpatialBlockSnapshot[] spatialBlocks = structure.SpatialBlocks ?? [];
                                writer.Write(spatialBlocks.Length);
                                foreach (SpatialBlockSnapshot spatial in spatialBlocks)
                                {
                                    writer.Write(spatial.InstanceId);
                                    WriteString(writer, spatial.PrototypeId);
                                    writer.Write(spatial.Health);
                                    WriteVector3(writer, spatial.Center);
                                    WriteVector3(writer, spatial.Size);
                                    WriteQuaternion(writer, spatial.Orientation);
                                    if (snapshot.Version >= SectorSnapshotService.NinthVersion)
                                    {
                                        writer.Write(spatial.ShapeOverride.HasValue);
                                        if (spatial.ShapeOverride is { } shape)
                                            writer.Write((int)shape);
                                    }

                                    if (snapshot.Version >= SectorSnapshotService.ThirteenthVersion)
                                        WriteBlockParameters(writer, spatial.Parameters);
                                }
                            }
                        }
                    }

                    if (snapshot.Version >= SectorSnapshotService.SixthVersion)
                    {
                        bool hasOwnership = entity.ShipId.HasValue;
                        writer.Write(hasOwnership);
                        if (hasOwnership)
                        {
                            writer.Write(entity.ShipId!.Value.ToByteArray());
                            writer.Write(entity.OwnerPlayerId!.Value.ToByteArray());
                        }
                    }

                    if (snapshot.Version >= SectorSnapshotService.EighthVersion)
                    {
                        writer.Write(entity.Asteroid is not null);
                        if (entity.Asteroid is { } asteroid)
                        {
                            WriteString(writer, asteroid.ResourceId);
                            writer.Write(asteroid.MaximumReserve);
                            writer.Write(asteroid.RemainingReserve);
                            if (snapshot.Version >= SectorSnapshotService.FourteenthVersion)
                            {
                                writer.Write(asteroid.MaximumIntegrity);
                                writer.Write(asteroid.RemainingIntegrity);
                            }
                        }

                        writer.Write(entity.Cargo is not null);
                        if (entity.Cargo is { } cargo)
                        {
                            writer.Write(cargo.Capacity);
                            writer.Write(cargo.Resources.Length);
                            foreach (CargoResourceSnapshot resource in cargo.Resources)
                            {
                                WriteString(writer, resource.ResourceId);
                                writer.Write(resource.Amount);
                            }
                        }
                    }

                    if (snapshot.Version >= SectorSnapshotService.EleventhVersion)
                    {
                        writer.Write(entity.StationStorage is not null);
                        if (entity.StationStorage is { } stationStorage)
                        {
                            writer.Write(stationStorage.Capacity);
                            writer.Write(stationStorage.Resources.Length);
                            foreach (CargoResourceSnapshot resource in stationStorage.Resources)
                            {
                                WriteString(writer, resource.ResourceId);
                                writer.Write(resource.Amount);
                            }
                        }
                    }

                    if (snapshot.Version >= SectorSnapshotService.TwelfthVersion)
                    {
                        Guid persistentEntityId = entity.PersistentEntityId
                            ?? throw new InvalidDataException("Сущность не содержит PersistentEntityId.");
                        writer.Write(persistentEntityId.ToByteArray());
                    }
                }
            }

            if (buffer.Length > MaximumPayloadBytes)
                throw new InvalidDataException($"Бинарный снимок превышает лимит {MaximumPayloadBytes} байт.");

            return buffer.ToArray();
        }
        finally
        {
            if (buffer.TryGetBuffer(out ArraySegment<byte> backing) && backing.Array is not null)
                CryptographicOperations.ZeroMemory(backing.Array.AsSpan(backing.Offset, checked((int)buffer.Length)));
        }
    }

    public static SectorSnapshot Deserialize(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0 || payload.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Размер бинарного снимка недопустим.");

        byte[] payloadCopy = payload.ToArray();
        try
        {
            using var buffer = new MemoryStream(payloadCopy, writable: false);
            using var reader = new BinaryReader(buffer, Encoding.UTF8, leaveOpen: true);

            try
            {
                int version = reader.ReadInt32();
                if (version != SectorSnapshotService.LegacyVersion
                    && version != SectorSnapshotService.PreviousVersion
                    && version != SectorSnapshotService.ThirdVersion
                    && version != SectorSnapshotService.FourthVersion
                    && version != SectorSnapshotService.FifthVersion
                    && version != SectorSnapshotService.SixthVersion
                    && version != SectorSnapshotService.SeventhVersion
                    && version != SectorSnapshotService.EighthVersion
                    && version != SectorSnapshotService.NinthVersion
                    && version != SectorSnapshotService.TenthVersion
                    && version != SectorSnapshotService.EleventhVersion
                    && version != SectorSnapshotService.TwelfthVersion
                    && version != SectorSnapshotService.ThirteenthVersion
                    && version != SectorSnapshotService.FourteenthVersion)
                {
                    throw new InvalidDataException($"Неподдерживаемая версия бинарного снимка: {version}.");
                }

                var sectorId = new SectorId(new Guid(ReadExact(reader, 16)));
                var coordinates = new SectorCoordinates(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                var type = (SectorType)reader.ReadInt32();
                long seed = reader.ReadInt64();
                string name = ReadString(reader);
                string contentHash = ReadString(reader);
                DateTimeOffset savedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());

                int entityCount = reader.ReadInt32();
                if (entityCount < 0 || entityCount > MaximumEntityCount)
                    throw new InvalidDataException($"Количество сущностей в снимке недопустимо: {entityCount}.");

                var entities = new SectorEntitySnapshot[entityCount];
                for (int i = 0; i < entityCount; i++)
                {
                    long id = reader.ReadInt64();
                    string prototypeId = ReadString(reader);
                    string entityName = ReadString(reader);

                    TransformSnapshot? transform = null;
                    if (ReadBoolean(reader))
                    {
                        transform = new TransformSnapshot(
                            ReadVector3(reader),
                            ReadQuaternion(reader),
                            ReadVector3(reader));
                    }

                    PhysicsSnapshot? physics = null;
                    if (ReadBoolean(reader))
                    {
                        physics = new PhysicsSnapshot(
                            reader.ReadSingle(),
                            ReadVector3(reader),
                            ReadVector3(reader));
                    }

                    ShipControlSnapshot? control = null;
                    if (ReadBoolean(reader))
                    {
                        float throttle = reader.ReadSingle();
                        float pitch = reader.ReadSingle();
                        float yaw = reader.ReadSingle();
                        float roll = reader.ReadSingle();
                        float strafe = version >= SectorSnapshotService.PreviousVersion
                            ? reader.ReadSingle()
                            : 0f;
                        control = new ShipControlSnapshot(throttle, pitch, yaw, roll, strafe);
                    }

                    ShipStructureSnapshot? structure = null;
                    if (version >= SectorSnapshotService.ThirdVersion && ReadBoolean(reader))
                    {
                        int sizeX = reader.ReadInt32();
                        int sizeY = reader.ReadInt32();
                        int sizeZ = reader.ReadInt32();
                        int subdivisionBudgetCapacity = reader.ReadInt32();
                        int blockCount = reader.ReadInt32();
                        if (blockCount < 0 || blockCount > 4096)
                            throw new InvalidDataException($"Количество блоков в снимке недопустимо: {blockCount}.");

                        var blocks = new BlockCellSnapshot[blockCount];
                        for (int blockIndex = 0; blockIndex < blockCount; blockIndex++)
                        {
                            int x = reader.ReadInt32();
                            int y = reader.ReadInt32();
                            int z = reader.ReadInt32();
                            string? blockPrototypeId = version >= SectorSnapshotService.FourthVersion ? ReadString(reader) : null;
                            ushort blockId = version >= SectorSnapshotService.FourthVersion ? (ushort)0 : reader.ReadUInt16();
                            ushort health = reader.ReadUInt16();
                            AdaptiveVoxelBlockSnapshot? adaptive = null;
                            BlockParameterSnapshot[]? parameters = null;
                            if (version >= SectorSnapshotService.FourthVersion)
                            {
                                if (ReadBoolean(reader))
                                    adaptive = ReadAdaptive(reader);
                                int parameterCount = reader.ReadInt32();
                                if (parameterCount < 0 || parameterCount > 128)
                                    throw new InvalidDataException("Количество параметров блока недопустимо.");
                                if (parameterCount > 0)
                                {
                                    parameters = new BlockParameterSnapshot[parameterCount];
                                    for (int parameterIndex = 0; parameterIndex < parameterCount; parameterIndex++)
                                    {
                                        string parameterName = ReadString(reader);
                                        var parameterType = (ParameterType)reader.ReadByte();
                                        parameters[parameterIndex] = parameterType switch
                                        {
                                            ParameterType.Number => new(parameterName, parameterType, Number: reader.ReadDouble()),
                                            ParameterType.Text => new(parameterName, parameterType, Text: ReadString(reader)),
                                            ParameterType.Vector3 => new(parameterName, parameterType, Vector: ReadVector3(reader)),
                                            ParameterType.Boolean => new(parameterName, parameterType, Boolean: ReadBoolean(reader)),
                                            _ => throw new InvalidDataException("Неизвестный тип параметра блока.")
                                        };
                                    }
                                }
                            }
                            blocks[blockIndex] = new BlockCellSnapshot(x, y, z, blockId, health, blockPrototypeId, adaptive, parameters);
                        }

                        SpatialBlockSnapshot[]? spatialBlocks = null;
                        if (version >= SectorSnapshotService.FifthVersion)
                        {
                            int spatialCount = reader.ReadInt32();
                            if (spatialCount < 0 || spatialCount > BlockStructure.MaximumSpatialBlockCount
                                || spatialCount + blockCount > BlockStructure.MaximumSpatialBlockCount)
                                throw new InvalidDataException($"Количество freeform-блоков в снимке недопустимо: {spatialCount}.");

                            spatialBlocks = new SpatialBlockSnapshot[spatialCount];
                            for (int spatialIndex = 0; spatialIndex < spatialCount; spatialIndex++)
                            {
                                long instanceId = reader.ReadInt64();
                                string spatialPrototypeId = ReadString(reader);
                                ushort health = reader.ReadUInt16();
                                Vector3Snapshot center = ReadVector3(reader);
                                Vector3Snapshot size = ReadVector3(reader);
                                QuaternionSnapshot orientation = ReadQuaternion(reader);
                                Engine.World.BlockShapeKind? shapeOverride = null;
                                if (version >= SectorSnapshotService.NinthVersion && reader.ReadBoolean())
                                    shapeOverride = (Engine.World.BlockShapeKind)reader.ReadInt32();

                                BlockParameterSnapshot[]? spatialParameters =
                                    version >= SectorSnapshotService.ThirteenthVersion
                                        ? ReadBlockParameters(reader)
                                        : null;

                                spatialBlocks[spatialIndex] = new SpatialBlockSnapshot(
                                    instanceId, spatialPrototypeId, health, center, size, orientation,
                                    shapeOverride, spatialParameters);
                            }
                        }

                        structure = new ShipStructureSnapshot(
                            sizeX, sizeY, sizeZ, subdivisionBudgetCapacity, blocks, spatialBlocks);
                    }

                    Guid? shipId = null;
                    Guid? ownerPlayerId = null;
                    if (version >= SectorSnapshotService.SixthVersion && ReadBoolean(reader))
                    {
                        shipId = new Guid(ReadExact(reader, 16));
                        ownerPlayerId = new Guid(ReadExact(reader, 16));
                    }

                    AsteroidSnapshot? asteroid = null;
                    CargoSnapshot? cargo = null;
                    StationStorageSnapshot? stationStorage = null;
                    Guid? persistentEntityId = null;
                    if (version >= SectorSnapshotService.EighthVersion)
                    {
                        if (ReadBoolean(reader))
                        {
                            string resourceId = ReadString(reader);
                            int maximumReserve = reader.ReadInt32();
                            int remainingReserve = reader.ReadInt32();
                            int maximumIntegrity = version >= SectorSnapshotService.FourteenthVersion
                                ? reader.ReadInt32()
                                : AsteroidComponent.DefaultMaximumIntegrity;
                            int remainingIntegrity = version >= SectorSnapshotService.FourteenthVersion
                                ? reader.ReadInt32()
                                : AsteroidComponent.DefaultMaximumIntegrity;
                            asteroid = new AsteroidSnapshot(
                                resourceId,
                                maximumReserve,
                                remainingReserve,
                                maximumIntegrity,
                                remainingIntegrity);
                        }

                        if (ReadBoolean(reader))
                        {
                            int capacity = reader.ReadInt32();
                            int resourceCount = reader.ReadInt32();
                            if (resourceCount < 0 || resourceCount > ShipCargoComponent.MaximumResourceKinds)
                                throw new InvalidDataException("Количество типов ресурсов в трюме недопустимо.");

                            var resources = new CargoResourceSnapshot[resourceCount];
                            for (int resourceIndex = 0; resourceIndex < resourceCount; resourceIndex++)
                            {
                                resources[resourceIndex] = new CargoResourceSnapshot(
                                    ReadString(reader),
                                    reader.ReadInt32());
                            }
                            cargo = new CargoSnapshot(capacity, resources);
                        }
                    }

                    if (version >= SectorSnapshotService.EleventhVersion && ReadBoolean(reader))
                    {
                        int capacity = reader.ReadInt32();
                        int resourceCount = reader.ReadInt32();
                        if (resourceCount < 0 || resourceCount > StationStorageComponent.MaximumResourceKinds)
                            throw new InvalidDataException("Количество типов ресурсов в станционном хранилище недопустимо.");

                        var resources = new CargoResourceSnapshot[resourceCount];
                        for (int resourceIndex = 0; resourceIndex < resourceCount; resourceIndex++)
                        {
                            resources[resourceIndex] = new CargoResourceSnapshot(
                                ReadString(reader),
                                reader.ReadInt32());
                        }

                        stationStorage = new StationStorageSnapshot(capacity, resources);
                    }

                    if (version >= SectorSnapshotService.TwelfthVersion)
                        persistentEntityId = new Guid(ReadExact(reader, 16));

                    entities[i] = new SectorEntitySnapshot(
                        id, prototypeId, entityName, transform, physics, control, structure,
                        shipId, ownerPlayerId, asteroid, cargo, stationStorage, persistentEntityId);
                }

                if (buffer.Position != buffer.Length)
                    throw new InvalidDataException("Бинарный снимок содержит лишние данные в конце.");

                var snapshot = new SectorSnapshot(
                    version, sectorId, coordinates, type, seed, name, contentHash, savedAtUtc, entities);
                SectorSnapshotService.Validate(snapshot);
                return snapshot;
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("Бинарный снимок оборван или повреждён.", exception);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("Бинарный снимок содержит некорректный UTF-8 текст.", exception);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new InvalidDataException("Бинарный снимок содержит недопустимое значение даты или времени.", exception);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payloadCopy);
        }
    }


    private static void WriteBlockParameters(BinaryWriter writer, BlockParameterSnapshot[]? parameters)
    {
        int count = parameters?.Length ?? 0;
        if (count > 128)
            throw new InvalidDataException("Количество параметров блока недопустимо.");

        writer.Write(count);
        if (parameters is null)
            return;

        foreach (BlockParameterSnapshot parameter in parameters)
        {
            WriteString(writer, parameter.Name);
            writer.Write((byte)parameter.Type);
            switch (parameter.Type)
            {
                case ParameterType.Number:
                    writer.Write(parameter.Number);
                    break;
                case ParameterType.Text:
                    WriteString(writer, parameter.Text!);
                    break;
                case ParameterType.Vector3:
                    WriteVector3(writer, parameter.Vector!.Value);
                    break;
                case ParameterType.Boolean:
                    writer.Write(parameter.Boolean);
                    break;
                default:
                    throw new InvalidDataException("Неизвестный тип параметра блока.");
            }
        }
    }

    private static BlockParameterSnapshot[]? ReadBlockParameters(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > 128)
            throw new InvalidDataException("Количество параметров блока недопустимо.");
        if (count == 0)
            return null;

        var parameters = new BlockParameterSnapshot[count];
        for (int i = 0; i < count; i++)
        {
            string name = ReadString(reader);
            var type = (ParameterType)reader.ReadByte();
            parameters[i] = type switch
            {
                ParameterType.Number => new(name, type, Number: reader.ReadDouble()),
                ParameterType.Text => new(name, type, Text: ReadString(reader)),
                ParameterType.Vector3 => new(name, type, Vector: ReadVector3(reader)),
                ParameterType.Boolean => new(name, type, Boolean: ReadBoolean(reader)),
                _ => throw new InvalidDataException("Неизвестный тип параметра блока.")
            };
        }

        return parameters;
    }

    private static void WriteAdaptive(BinaryWriter writer, AdaptiveVoxelBlockSnapshot snapshot)
    {
        WriteVector3(writer, Vector3Snapshot.From(snapshot.Size));
        writer.Write(snapshot.Material.Density);
        writer.Write(snapshot.Material.Hardness);
        writer.Write(snapshot.Material.IntegrityPerUnitVolume);
        writer.Write(snapshot.Material.FractureThreshold);
        writer.Write(snapshot.MinimumFragmentSize);
        writer.Write(snapshot.MaximumDepth);
        writer.Write(snapshot.MaximumNodeCount);
        writer.Write(snapshot.SubdivisionBudget);
        WriteAdaptiveNode(writer, snapshot.Root);
    }

    private static void WriteAdaptiveNode(BinaryWriter writer, AdaptiveVoxelNodeSnapshot node)
    {
        WriteVector3(writer, Vector3Snapshot.From(node.Min));
        WriteVector3(writer, Vector3Snapshot.From(node.Size));
        writer.Write(node.Depth);
        writer.Write(node.MaxIntegrity);
        writer.Write(node.Integrity);
        writer.Write(node.Removed);
        writer.Write(node.SplitMask);
        writer.Write(node.Children?.Length ?? -1);
        if (node.Children is { } children)
            foreach (AdaptiveVoxelNodeSnapshot child in children)
                WriteAdaptiveNode(writer, child);
    }

    private static AdaptiveVoxelBlockSnapshot ReadAdaptive(BinaryReader reader)
    {
        Vector3 size = ReadVector3(reader).ToVector3();
        var material = new VoxelMaterial(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        float minimumFragmentSize = reader.ReadSingle();
        int maximumDepth = reader.ReadInt32();
        int maximumNodeCount = reader.ReadInt32();
        int subdivisionBudget = reader.ReadInt32();
        int nodeCount = 0;
        AdaptiveVoxelNodeSnapshot root = ReadAdaptiveNode(reader, 0, ref nodeCount);
        return new AdaptiveVoxelBlockSnapshot(size, material, minimumFragmentSize, maximumDepth,
            maximumNodeCount, subdivisionBudget, root);
    }

    private static AdaptiveVoxelNodeSnapshot ReadAdaptiveNode(BinaryReader reader, int depth, ref int nodeCount)
    {
        if (depth > AdaptiveVoxelBlock.MaximumSupportedDepth
            || ++nodeCount > AdaptiveVoxelBlock.MaximumSupportedNodeCount)
            throw new InvalidDataException("Adaptive voxel tree превышает лимит глубины или узлов.");
        Vector3 min = ReadVector3(reader).ToVector3();
        Vector3 size = ReadVector3(reader).ToVector3();
        int nodeDepth = reader.ReadInt32();
        float maxIntegrity = reader.ReadSingle();
        float integrity = reader.ReadSingle();
        bool removed = ReadBoolean(reader);
        byte splitMask = reader.ReadByte();
        int childCount = reader.ReadInt32();
        if (childCount < -1 || childCount > 8)
            throw new InvalidDataException("Количество дочерних voxel-узлов недопустимо.");
        AdaptiveVoxelNodeSnapshot[]? children = null;
        if (childCount >= 0)
        {
            children = new AdaptiveVoxelNodeSnapshot[childCount];
            for (int i = 0; i < childCount; i++)
                children[i] = ReadAdaptiveNode(reader, depth + 1, ref nodeCount);
        }
        return new AdaptiveVoxelNodeSnapshot(min, size, nodeDepth, maxIntegrity, integrity, removed, splitMask, children);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = StrictUtf8.GetBytes(value);
        try
        {
            if (bytes.Length > MaximumStringBytes)
                throw new InvalidDataException($"Строковое поле превышает лимит {MaximumStringBytes} байт.");

            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string ReadString(BinaryReader reader)
    {
        int byteLength = reader.ReadInt32();
        if (byteLength < 0 || byteLength > MaximumStringBytes)
            throw new InvalidDataException($"Длина строкового поля недопустима: {byteLength}.");

        byte[] bytes = ReadExact(reader, byteLength);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static bool ReadBoolean(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Бинарный снимок содержит некорректный флаг.")
    };

    private static byte[] ReadExact(BinaryReader reader, int length)
    {
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException();
        return bytes;
    }

    private static void WriteVector3(BinaryWriter writer, Vector3Snapshot value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static Vector3Snapshot ReadVector3(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static void WriteQuaternion(BinaryWriter writer, QuaternionSnapshot value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
        writer.Write(value.W);
    }

    private static QuaternionSnapshot ReadQuaternion(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
}
