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
            int sizeZ = left.SizeZ.CompareTo(right.SizeZ);
            if (sizeZ != 0) return sizeZ;
            int rotationX = left.RotationX.CompareTo(right.RotationX);
            if (rotationX != 0) return rotationX;
            int rotationY = left.RotationY.CompareTo(right.RotationY);
            if (rotationY != 0) return rotationY;
            int rotationZ = left.RotationZ.CompareTo(right.RotationZ);
            if (rotationZ != 0) return rotationZ;
            return left.RotationW.CompareTo(right.RotationW);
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

        // Сначала проверяем всю геометрию в отдельном broadphase world. Это позволяет
        // отклонить overlap до изменения результата и построить contact-граф один раз,
        // вместо полной CanPlaceSpatialBlocks-пересборки для каждого импортируемого блока.
        var staging = new SpatialBlockWorld(shapeResolver: blockId =>
            registry.Find(blockId)?.ShapeGeometry
            ?? throw new InvalidDataException($"В чертеже найден неизвестный BlockId {blockId}."));
        foreach (SpatialBlock existing in structure.EnumerateSpatialBlocks())
        {
            if (!staging.TryAdd(existing, rejectOverlaps: false))
                throw new InvalidDataException("Не удалось скопировать ядро во временный мир чертежа.");
        }

        var placementsByInstanceId = new Dictionary<long, SpatialBlockPlacement>(document.Blocks.Length);
        long firstTemporaryId = long.MaxValue - document.Blocks.Length;
        for (int index = 0; index < document.Blocks.Length; index++)
        {
            ShipBlueprintBlock block = document.Blocks[index];
            BlockDefinition definition = registry.Get(block.PrototypeId);
            var geometry = new BlockInstanceGeometry(
                block.Center,
                new BlockDimensions(block.Size),
                Quaternion.Normalize(block.Orientation));
            var placement = new SpatialBlockPlacement(definition.Id, geometry);
            long temporaryId = firstTemporaryId + index + 1;
            var spatialBlock = new SpatialBlock(
                temporaryId,
                new Block(definition.Id, definition.GetMaximumHealth(new BlockDimensions(block.Size))),
                geometry);

            if (!staging.TryAdd(spatialBlock))
                throw new InvalidDataException(
                    $"Чертёж содержит пересекающиеся или недопустимые блоки; прототип «{block.PrototypeId}» " +
                    $"в ({block.CenterX}, {block.CenterY}, {block.CenterZ}).");

            placementsByInstanceId.Add(temporaryId, placement);
        }

        // BFS от ядра даёт порядок, в котором каждый следующий блок касается уже
        // достижимой части конструкции. Он не зависит от порядка записей в JSON.
        long coreInstanceId = structure.CoreSpatialInstanceId;
        if (coreInstanceId == 0 || !staging.TryGet(coreInstanceId, out SpatialBlock core))
            throw new InvalidDataException("Восстановление чертежа не нашло корректное ядро.");

        var visited = new HashSet<long> { coreInstanceId };
        var queue = new Queue<SpatialBlock>();
        var restoreOrder = new List<SpatialBlockPlacement>(document.Blocks.Length);
        queue.Enqueue(core);

        while (queue.TryDequeue(out SpatialBlock current))
        {
            foreach (SpatialBlock neighbor in staging.QueryNearby(current.Geometry))
            {
                if (visited.Contains(neighbor.InstanceId)
                    || !staging.TouchesFace(current, neighbor))
                    continue;

                visited.Add(neighbor.InstanceId);
                queue.Enqueue(neighbor);
                if (placementsByInstanceId.TryGetValue(neighbor.InstanceId, out SpatialBlockPlacement placement))
                    restoreOrder.Add(placement);
            }
        }

        if (visited.Count != staging.Count || restoreOrder.Count != document.Blocks.Length)
        {
            long disconnectedId = placementsByInstanceId.Keys.FirstOrDefault(id => !visited.Contains(id));
            ShipBlueprintBlock? disconnected = disconnectedId != 0
                ? document.Blocks[(int)(disconnectedId - firstTemporaryId - 1)]
                : null;
            throw new InvalidDataException(disconnected is ShipBlueprintBlock block
                ? $"Чертёж содержит блок без пути контакта к ядру: «{block.PrototypeId}» в " +
                  $"({block.CenterX}, {block.CenterY}, {block.CenterZ})."
                : "Чертёж содержит блоки без пути контакта к ядру.");
        }

        // BFS-порядок гарантирует, что каждая следующая группа до 256 блоков
        // подключается к ядру через уже восстановленные или текущие блоки пакета.
        for (int offset = 0; offset < restoreOrder.Count; offset += BlockStructure.MaximumBatchPlacementCount)
        {
            int count = Math.Min(BlockStructure.MaximumBatchPlacementCount, restoreOrder.Count - offset);
            SpatialBlockPlacement[] batch = restoreOrder.GetRange(offset, count).ToArray();
            if (!structure.TryPlaceSpatialBlocks(batch, out _))
                throw new InvalidDataException(
                    $"Чертёж нельзя восстановить: движок отклонил связанный пакет из {batch.Length} блоков; " +
                    $"до отказа размещено {offset}.");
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
