using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.World;

namespace Engine.Structures;

/// <summary>
/// Один блок переносимого чертежа. Используется стабильный PrototypeId, а не runtime ushort BlockId.
/// Координаты центра заданы относительно центра исходной сетки; здоровье и runtime-параметры не сохраняются.
/// </summary>
public readonly record struct ShipBlueprintBlock(
    string PrototypeId,
    float CenterX,
    float CenterY,
    float CenterZ,
    float SizeX,
    float SizeY,
    float SizeZ,
    float RotationX,
    float RotationY,
    float RotationZ,
    float RotationW)
{
    public Vector3 Center => new(CenterX, CenterY, CenterZ);
    public Vector3 Size => new(SizeX, SizeY, SizeZ);
    public Quaternion Orientation => new(RotationX, RotationY, RotationZ, RotationW);
}

/// <summary>
/// Версионируемый portable blueprint конструкции. Файл не привязан к ContentHash или числовым ID:
/// при импорте PrototypeId сопоставляются с текущим BlockRegistry.
/// </summary>
public sealed record ShipBlueprintDocument(
    int FormatVersion,
    string Name,
    DateTimeOffset CreatedAtUtc,
    int GridSizeX,
    int GridSizeY,
    int GridSizeZ,
    string CorePrototypeId,
    ShipBlueprintBlock[] Blocks);

/// <summary>
/// Захват, проверка, JSON-кодирование и восстановление переносимых чертежей кораблей.
/// Blueprints являются шаблонами конструкции: все восстановленные блоки получают полное здоровье.
/// Adaptive damage trees и произвольные runtime ParameterSet намеренно не входят в формат.
/// </summary>
public static class ShipBlueprintService
{
    public const int CurrentFormatVersion = 1;
    public const int MaximumBlockCount = BlockStructure.MaximumSpatialBlockCount - 1;
    public const int MaximumDocumentBytes = 4 * 1024 * 1024;
    public const int MaximumGridDimension = 256;
    private const float MinimumQuaternionLengthSquared = 1e-12f;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static ShipBlueprintDocument Capture(BlockStructure structure, string name)
    {
        ArgumentNullException.ThrowIfNull(structure);
        ValidateName(name);

        if (structure.IsDestroyed || structure.Stats.DisconnectedCount != 0)
            throw new InvalidDataException("Нельзя создать чертёж разрушенной или несвязанной конструкции.");

        Block core = structure.Grid.GetBlock(
            structure.Core.X, structure.Core.Y, structure.Core.Z);
        BlockDefinition? coreDefinition = structure.Registry.Find(core.Id);
        if (core.IsAir || coreDefinition?.IsCore != true)
            throw new InvalidDataException("Исходная конструкция не содержит корректное ядро.");

        var blocks = new List<ShipBlueprintBlock>(Math.Max(0, structure.SpatialBlockCount - 1));
        foreach (SpatialBlock block in structure.EnumerateSpatialBlocks())
        {
            if (block.InstanceId == structure.CoreSpatialInstanceId)
                continue;

            BlockDefinition? definition = structure.Registry.Find(block.Block.Id);
            if (definition is null || !definition.Buildable)
                throw new InvalidDataException(
                    $"Нельзя экспортировать блок с неизвестным или недоступным PrototypeId: {block.Block.Id}.");

            BlockInstanceGeometry geometry = block.Geometry;
            blocks.Add(new ShipBlueprintBlock(
                definition.PrototypeId,
                geometry.Center.X,
                geometry.Center.Y,
                geometry.Center.Z,
                geometry.Dimensions.X,
                geometry.Dimensions.Y,
                geometry.Dimensions.Z,
                geometry.Orientation.X,
                geometry.Orientation.Y,
                geometry.Orientation.Z,
                geometry.Orientation.W));
        }

        blocks.Sort(static (left, right) =>
        {
            int prototype = StringComparer.Ordinal.Compare(left.PrototypeId, right.PrototypeId);
            if (prototype != 0) return prototype;
            int x = left.CenterX.CompareTo(right.CenterX);
            if (x != 0) return x;
            int y = left.CenterY.CompareTo(right.CenterY);
            if (y != 0) return y;
            int z = left.CenterZ.CompareTo(right.CenterZ);
            if (z != 0) return z;
            int sizeX = left.SizeX.CompareTo(right.SizeX);
            if (sizeX != 0) return sizeX;
            int sizeY = left.SizeY.CompareTo(right.SizeY);
            if (sizeY != 0) return sizeY;
            return left.SizeZ.CompareTo(right.SizeZ);
        });

        var document = new ShipBlueprintDocument(
            CurrentFormatVersion,
            name.Trim(),
            DateTimeOffset.UtcNow,
            structure.Grid.SizeX,
            structure.Grid.SizeY,
            structure.Grid.SizeZ,
            coreDefinition.PrototypeId,
            blocks.ToArray());
        Validate(document, structure.Registry);
        return document;
    }

    /// <summary>Проверяет только структуру документа без загрузки модов/прототипов.</summary>
    public static void Validate(ShipBlueprintDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.FormatVersion != CurrentFormatVersion)
            throw new InvalidDataException(
                $"Неподдерживаемая версия чертежа {document.FormatVersion}; поддерживается {CurrentFormatVersion}.");
        ValidateName(document.Name);
        if (document.CreatedAtUtc == default)
            throw new InvalidDataException("Чертёж не содержит времени создания.");
        if (!IsValidGridSize(document.GridSizeX, document.GridSizeY, document.GridSizeZ))
            throw new InvalidDataException("Чертёж содержит недопустимые размеры исходной сетки.");
        if (string.IsNullOrWhiteSpace(document.CorePrototypeId) || document.CorePrototypeId.Length > 256)
            throw new InvalidDataException("Чертёж содержит некорректный CorePrototypeId.");
        if (document.Blocks is null || document.Blocks.Length > MaximumBlockCount)
            throw new InvalidDataException($"Чертёж должен содержать не более {MaximumBlockCount} блоков.");

        foreach (ShipBlueprintBlock block in document.Blocks)
        {
            if (string.IsNullOrWhiteSpace(block.PrototypeId) || block.PrototypeId.Length > 256)
                throw new InvalidDataException("Блок чертежа содержит некорректный PrototypeId.");
            if (!IsFinite(block.Center))
                throw new InvalidDataException($"Блок «{block.PrototypeId}» содержит нечисловой центр.");
            if (!BlockDimensions.IsSupported(block.Size))
                throw new InvalidDataException($"Блок «{block.PrototypeId}» содержит недопустимый размер.");
            if (!IsValidRotation(block.Orientation))
                throw new InvalidDataException($"Блок «{block.PrototypeId}» содержит недопустимую ориентацию.");
        }
    }

    /// <summary>Проверяет совместимость всех стабильных prototype IDs с текущим набором модов.</summary>
    public static void Validate(ShipBlueprintDocument document, BlockRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Validate(document);

        if (!registry.TryGet(document.CorePrototypeId, out BlockDefinition core) || !core.IsCore)
            throw new InvalidDataException(
                $"В текущем контенте отсутствует совместимое ядро «{document.CorePrototypeId}».");

        foreach (ShipBlueprintBlock block in document.Blocks)
        {
            if (!registry.TryGet(block.PrototypeId, out BlockDefinition definition)
                || !definition.Buildable
                || definition.IsCore)
                throw new InvalidDataException(
                    $"Не найден доступный для строительства PrototypeId «{block.PrototypeId}».");

            if (!definition.AllowsSize(block.Size))
                throw new InvalidDataException(
                    $"Прототип «{block.PrototypeId}» не поддерживает размер блока {block.Size}.");

            _ = definition.GetMaximumHealth(new BlockDimensions(block.Size));
        }
    }

    public static byte[] Serialize(ShipBlueprintDocument document)
    {
        Validate(document);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        if (data.Length == 0 || data.Length > MaximumDocumentBytes)
            throw new InvalidDataException(
                $"Размер чертежа превышает лимит {MaximumDocumentBytes} байт.");
        return data;
    }

    public static ShipBlueprintDocument Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data.Length > MaximumDocumentBytes)
            throw new InvalidDataException(
                $"Размер файла чертежа должен быть в диапазоне 1..{MaximumDocumentBytes} байт.");

        ShipBlueprintDocument document;
        try
        {
            document = JsonSerializer.Deserialize<ShipBlueprintDocument>(data, JsonOptions)
                ?? throw new InvalidDataException("Файл чертежа пуст.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Файл чертежа содержит некорректный JSON.", exception);
        }

        Validate(document);
        return document;
    }

    /// <summary>
    /// Создаёт новую конструкцию и заново назначает runtime BlockId/InstanceId.
    /// Все блоки размещаются как spatial, поэтому сохраняются размеры и произвольная ориентация.
    /// </summary>
    public static BlockStructure Restore(
        ShipBlueprintDocument document,
        BlockRegistry registry,
        string? structureName = null)
    {
        Validate(document, registry);
        var structure = new BlockStructure(
            string.IsNullOrWhiteSpace(structureName) ? document.Name : structureName,
            document.GridSizeX,
            document.GridSizeY,
            document.GridSizeZ,
            registry,
            document.CorePrototypeId);

        if (document.Blocks.Length == 0)
            return structure;

        // Builder edits intentionally cap one placement transaction at 256 blocks.
        // Restore larger blueprints in connected batches. A later entry may depend on a
        // bridge that appears later in the file, so skipped entries are retried after each batch.
        var pending = Enumerable.Range(0, document.Blocks.Length).ToList();
        while (pending.Count > 0)
        {
            var batch = new List<SpatialBlockPlacement>(BlockStructure.MaximumBatchPlacementCount);
            var acceptedIndices = new List<int>(BlockStructure.MaximumBatchPlacementCount);

            foreach (int index in pending)
            {
                if (batch.Count >= BlockStructure.MaximumBatchPlacementCount)
                    break;

                ShipBlueprintBlock block = document.Blocks[index];
                BlockDefinition definition = registry.Get(block.PrototypeId);
                var geometry = new BlockInstanceGeometry(
                    block.Center,
                    new BlockDimensions(block.Size),
                    Quaternion.Normalize(block.Orientation));
                var candidate = new SpatialBlockPlacement(definition.Id, geometry);

                var candidateBatch = new SpatialBlockPlacement[batch.Count + 1];
                batch.CopyTo(candidateBatch, 0);
                candidateBatch[^1] = candidate;
                if (!structure.CanPlaceSpatialBlocks(candidateBatch))
                    continue;

                batch.Add(candidate);
                acceptedIndices.Add(index);
            }

            if (batch.Count == 0)
            {
                ShipBlueprintBlock next = document.Blocks[pending[0]];
                throw new InvalidDataException(
                    $"Чертёж нельзя восстановить: нет связанного следующего пакета; уже размещено {document.Blocks.Length - pending.Count}, " +
                    $"осталось {pending.Count}, следующий блок «{next.PrototypeId}» в ({next.CenterX}, {next.CenterY}, {next.CenterZ}).");
            }

            if (!structure.TryPlaceSpatialBlocks(batch, out _))
                throw new InvalidDataException(
                    $"Чертёж нельзя восстановить: движок отклонил пакет из {batch.Count} блоков; " +
                    $"уже размещено {document.Blocks.Length - pending.Count}.");

            var accepted = acceptedIndices.ToHashSet();
            pending.RemoveAll(accepted.Contains);
        }

        return structure;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            MaxDepth = 32,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static void ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            throw new InvalidDataException("Имя чертежа должно содержать от 1 до 128 символов.");
    }

    private static bool IsValidGridSize(int x, int y, int z)
    {
        if (x is < 3 or > MaximumGridDimension
            || y is < 3 or > MaximumGridDimension
            || z is < 3 or > MaximumGridDimension)
            return false;

        long cellCount = (long)x * y * z;
        return cellCount <= 16_777_216;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsValidRotation(Quaternion value)
    {
        float lengthSquared = value.LengthSquared();
        return float.IsFinite(value.X)
            && float.IsFinite(value.Y)
            && float.IsFinite(value.Z)
            && float.IsFinite(value.W)
            && float.IsFinite(lengthSquared)
            && lengthSquared >= MinimumQuaternionLengthSquared;
    }
}
