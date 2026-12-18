using System.Security.Cryptography;
using System.Text;
using GameShared.World;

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

                    if (snapshot.Version >= SectorSnapshotService.CurrentVersion)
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
                                writer.Write(block.BlockId);
                                writer.Write(block.Health);
                            }
                        }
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
                    && version != SectorSnapshotService.CurrentVersion)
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
                    if (version >= SectorSnapshotService.CurrentVersion && ReadBoolean(reader))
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
                            blocks[blockIndex] = new BlockCellSnapshot(
                                reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                                reader.ReadUInt16(), reader.ReadUInt16());

                        structure = new ShipStructureSnapshot(sizeX, sizeY, sizeZ, subdivisionBudgetCapacity, blocks);
                    }

                    entities[i] = new SectorEntitySnapshot(id, prototypeId, entityName, transform, physics, control, structure);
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
