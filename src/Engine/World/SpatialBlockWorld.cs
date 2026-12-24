using System.Numerics;

namespace Engine.World;

/// <summary>Один экземпляр блока в пространственном хранилище корабля.</summary>
public readonly record struct SpatialBlock(
    long InstanceId,
    Block Block,
    BlockInstanceGeometry Geometry,
    BlockShapeKind? ShapeOverride = null);

/// <summary>Результат точного пересечения луча с блоком произвольного размера.</summary>
public readonly record struct SpatialBlockRaycastHit(
    SpatialBlock Block,
    float Distance,
    Vector3 Position,
    Vector3 Normal);

/// <summary>
/// Разреженное пространственное хранилище выпуклых блоков с независимыми габаритами и ориентацией.
/// Hash-grid и OBB AABB используются для широкого поиска кандидатов; точные пересечения, raycast
/// и контакт граней проверяются по convex shape, связанному с prototype BlockId.
/// Не создаёт ECS-сущность на каждый блок. Экземпляр принадлежит одной конструкции и должен изменяться
/// с той же стороны, которая владеет авторитетным состоянием (обычно сервером).
/// SpatialBlockWorld является авторитетным хранилищем экземпляров в BlockStructure;
/// legacy BlockWorld пока служит адаптером для старых editor/network consumers.
/// </summary>
public sealed class SpatialBlockWorld
{
    public const float DefaultCellSize = 1f;
    public const int DefaultMaximumCellsPerBlock = 4096;

    private const float DirectionEpsilon = 1e-8f;
    private const double MaximumExactCellCoordinate = 9_000_000_000_000_000d;
    private readonly Dictionary<long, SpatialBlock> _blocks = [];
    private readonly Dictionary<CellKey, HashSet<long>> _cells = [];
    private readonly HashSet<long> _largeBlocks = [];
    private readonly Func<ushort, ConvexBlockShape> _shapeResolver;

    private readonly record struct CellKey(long X, long Y, long Z);

    private readonly record struct CellRange(
        long MinX, long MinY, long MinZ,
        long MaxX, long MaxY, long MaxZ,
        bool UsesOverflowList);

    public SpatialBlockWorld(
        float cellSize = DefaultCellSize,
        int maximumCellsPerBlock = DefaultMaximumCellsPerBlock,
        Func<ushort, ConvexBlockShape>? shapeResolver = null)
    {
        if (!float.IsFinite(cellSize) || cellSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cellSize));
        if (maximumCellsPerBlock < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumCellsPerBlock));

        CellSize = cellSize;
        MaximumCellsPerBlock = maximumCellsPerBlock;
        _shapeResolver = shapeResolver
            ?? (static _ => ConvexBlockShapeLibrary.Get(BlockShapeKind.Box));
    }

    /// <summary>Размер ячейки broadphase-индекса. Он не ограничивает размеры самих блоков.</summary>
    public float CellSize { get; }

    /// <summary>Максимальное число hash-grid ячеек на один экземпляр до помещения в overflow-список.</summary>
    public int MaximumCellsPerBlock { get; }

    /// <summary>Поставщик convex-геометрии по prototype BlockId; staging worlds должны наследовать тот же resolver.</summary>
    public Func<ushort, ConvexBlockShape> ShapeResolver => _shapeResolver;

    /// <summary>Фактическая convex-форма spatial-экземпляра: override либо форма прототипа.</summary>
    public ConvexBlockShape ResolveShape(SpatialBlock block) =>
        block.ShapeOverride is { } shape
            ? ConvexBlockShapeLibrary.Get(shape)
            : _shapeResolver(block.Block.Id);

    public int Count => _blocks.Count;

    /// <summary>Число занятых ячеек разреженного broadphase-индекса, полезно для диагностики.</summary>
    public int IndexedCellCount => _cells.Count;

    /// <summary>Число больших экземпляров, хранящихся вне ячеек, чтобы не раздувать индекс.</summary>
    public int OverflowBlockCount => _largeBlocks.Count;

    /// <summary>
    /// Добавляет блок. По умолчанию блоки не могут пересекаться объёмом, но могут касаться гранями,
    /// рёбрами или вершинами. Проверка выполняется до изменения хранилища.
    /// </summary>
    public bool TryAdd(SpatialBlock block, bool rejectOverlaps = true)
    {
        if (!IsValidBlock(block)
            || _blocks.ContainsKey(block.InstanceId)
            || !TryGetCellRange(block.Geometry, out CellRange range))
            return false;

        if (rejectOverlaps && FindOverlaps(block, range).Count != 0)
            return false;

        _blocks.Add(block.InstanceId, block);
        AddToIndex(block.InstanceId, range);
        return true;
    }

    /// <summary>Меняет геометрию экземпляра атомарно: при коллизии старое положение сохраняется.</summary>
    public bool TryUpdateGeometry(long instanceId, BlockInstanceGeometry geometry, bool rejectOverlaps = true)
    {
        if (!_blocks.TryGetValue(instanceId, out SpatialBlock current)
            || !geometry.IsValid
            || !TryGetCellRange(geometry, out CellRange newRange))
            return false;

        SpatialBlock updated = current with { Geometry = geometry };
        if (rejectOverlaps && FindOverlaps(updated, newRange).Count != 0)
            return false;

        if (!TryGetCellRange(current.Geometry, out CellRange oldRange))
            throw new InvalidOperationException("Существующая геометрия блока перестала соответствовать spatial index.");

        RemoveFromIndex(instanceId, oldRange);
        _blocks[instanceId] = updated;
        AddToIndex(instanceId, newRange);
        return true;
    }

    /// <summary>Обновляет тип/здоровье экземпляра без изменения его геометрии.</summary>
    public bool TrySetBlock(long instanceId, Block block)
    {
        if (block.IsAir || block.Health == 0 || !_blocks.TryGetValue(instanceId, out SpatialBlock current))
            return false;
        if (!TryGetCellRange(current.Geometry, out CellRange range))
            throw new InvalidOperationException("Существующая геометрия блока перестала соответствовать spatial index.");

        SpatialBlock updated = current with { Block = block };
        if (FindOverlaps(updated, range).Count != 0)
            return false;

        _blocks[instanceId] = updated;
        return true;
    }

    public bool TryGet(long instanceId, out SpatialBlock block) =>
        _blocks.TryGetValue(instanceId, out block);

    public bool TryRemove(long instanceId, out SpatialBlock removed)
    {
        if (!_blocks.Remove(instanceId, out removed))
            return false;

        if (!TryGetCellRange(removed.Geometry, out CellRange range))
            throw new InvalidOperationException("Существующая геометрия блока перестала соответствовать spatial index.");

        RemoveFromIndex(instanceId, range);
        return true;
    }

    /// <summary>Получает неизменяемый по отношению к хранилищу отсортированный снимок всех экземпляров.</summary>
    public IReadOnlyList<SpatialBlock> GetAll() =>
        _blocks.Values.OrderBy(block => block.InstanceId).ToArray();

    /// <summary>Перебирает экземпляры без создания отсортированного массива; использовать для чтения в кадре.</summary>
    public IEnumerable<SpatialBlock> Enumerate() => _blocks.Values;

    /// <summary>
    /// Возвращает broadphase-кандидатов, чьи индексные ячейки пересекают AABB геометрии с заданным допуском.
    /// Точная проверка контакта/пересечения остаётся ответственностью вызывающего кода.
    /// </summary>
    public IReadOnlyList<SpatialBlock> QueryNearby(BlockInstanceGeometry geometry, float padding = 1e-4f)
    {
        if (!geometry.IsValid || !float.IsFinite(padding) || padding < 0f)
            return [];

        (Vector3 min, Vector3 max) = geometry.GetAxisAlignedBounds();
        Vector3 margin = new(padding);
        min -= margin;
        max += margin;
        if (!IsFinite(min) || !IsFinite(max))
            return [];

        HashSet<long> candidates = CollectCandidates(min, max);
        return candidates
            .Select(id => _blocks[id])
            .OrderBy(block => block.InstanceId)
            .ToArray();
    }

    /// <summary>Находит блок, содержащий указанную точку в локальных координатах конструкции.</summary>
    public bool TryGetContainingPoint(Vector3 point, out SpatialBlock block)
    {
        block = default;
        if (!IsFinite(point))
            return false;

        HashSet<long> candidates = CollectCandidates(point, point);
        foreach (long id in candidates.Order())
        {
            SpatialBlock candidate = _blocks[id];
            if (!ResolveShape(candidate).ContainsPoint(candidate.Geometry, point))
                continue;

            block = candidate;
            return true;
        }

        return false;
    }

    /// <summary>Возвращает точные объёмные пересечения с заданной геометрией, отсортированные по InstanceId.</summary>
    public IReadOnlyList<SpatialBlock> QueryIntersecting(BlockInstanceGeometry geometry)
    {
        if (!geometry.IsValid)
            return [];

        (Vector3 min, Vector3 max) = geometry.GetAxisAlignedBounds();
        if (!IsFinite(min) || !IsFinite(max))
            return [];

        ConvexBlockShape queryShape = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        HashSet<long> candidates = CollectCandidates(min, max);
        return candidates
            .Select(id => _blocks[id])
            .Where(block => ConvexBlockCollision.Overlaps(
                queryShape, geometry, ResolveShape(block), block.Geometry))
            .OrderBy(block => block.InstanceId)
            .ToArray();
    }

    /// <summary>Проверяет площадь контакта реальных граней двух shape-instance.</summary>
    public bool TouchesFace(SpatialBlock first, SpatialBlock second, float tolerance = 1e-4f) =>
        ConvexBlockCollision.TouchesFace(
            ResolveShape(first), first.Geometry,
            ResolveShape(second), second.Geometry,
            tolerance);

    /// <summary>Проверяет контакт реальной грани нового прототипа с существующим экземпляром.</summary>
    public bool TouchesFace(
        ushort firstBlockId,
        BlockInstanceGeometry firstGeometry,
        SpatialBlock second,
        float tolerance = 1e-4f) =>
        ConvexBlockCollision.TouchesFace(
            _shapeResolver(firstBlockId), firstGeometry,
            ResolveShape(second), second.Geometry,
            tolerance);

    /// <summary>Проверяет и возвращает точные пересечения нового прототипа с существующей геометрией.</summary>
    public IReadOnlyList<SpatialBlock> QueryIntersecting(
        ushort queryBlockId,
        BlockInstanceGeometry geometry,
        IReadOnlySet<long>? excludedInstanceIds = null)
    {
        if (queryBlockId == 0 || !geometry.IsValid)
            return [];

        (Vector3 min, Vector3 max) = geometry.GetAxisAlignedBounds();
        if (!IsFinite(min) || !IsFinite(max))
            return [];

        HashSet<long> candidates = CollectCandidates(min, max);
        ConvexBlockShape queryShape = _shapeResolver(queryBlockId);
        return candidates
            .Where(id => excludedInstanceIds?.Contains(id) != true)
            .Select(id => _blocks[id])
            .Where(block => ConvexBlockCollision.Overlaps(
                queryShape, geometry,
                ResolveShape(block), block.Geometry))
            .OrderBy(block => block.InstanceId)
            .ToArray();
    }

    /// <summary>Ищет пересечения кандидатов с query-block, используя форму самого запроса.</summary>
    public IReadOnlyList<SpatialBlock> QueryIntersecting(SpatialBlock query)
    {
        if (!IsValidBlock(query))
            return [];

        (Vector3 min, Vector3 max) = query.Geometry.GetAxisAlignedBounds();
        if (!IsFinite(min) || !IsFinite(max))
            return [];

        HashSet<long> candidates = CollectCandidates(min, max);
        ConvexBlockShape queryShape = ResolveShape(query);
        return candidates
            .Where(id => id != query.InstanceId)
            .Select(id => _blocks[id])
            .Where(block => ConvexBlockCollision.Overlaps(
                queryShape, query.Geometry,
                ResolveShape(block), block.Geometry))
            .OrderBy(block => block.InstanceId)
            .ToArray();
    }

    /// <summary>
    /// Ищет ближайшее пересечение луча с ориентированными блоками. Origin/direction заданы
    /// в локальных координатах конструкции; distance измеряется в метрах.
    /// </summary>
    public bool TryRaycast(
        Vector3 origin,
        Vector3 direction,
        float maximumDistance,
        out SpatialBlockRaycastHit hit,
        IReadOnlySet<long>? excludedInstanceIds = null)
    {
        hit = default;
        float directionLengthSquared = direction.LengthSquared();
        if (!IsFinite(origin)
            || !IsFinite(direction)
            || !float.IsFinite(directionLengthSquared)
            || directionLengthSquared < DirectionEpsilon
            || !float.IsFinite(maximumDistance)
            || maximumDistance < 0f)
            return false;

        direction = Vector3.Normalize(direction);
        Vector3 end = origin + direction * maximumDistance;
        HashSet<long> candidates = IsFinite(end)
            ? CollectCandidates(Vector3.Min(origin, end), Vector3.Max(origin, end))
            : [.. _blocks.Keys];

        float bestDistance = float.PositiveInfinity;
        long bestId = long.MaxValue;
        SpatialBlockRaycastHit bestHit = default;

        foreach (long id in candidates)
        {
            if (excludedInstanceIds?.Contains(id) == true)
                continue;

            SpatialBlock block = _blocks[id];
            if (!ResolveShape(block).TryRaycast(
                    block.Geometry, origin, direction, maximumDistance,
                    out float distance, out Vector3 normal))
                continue;

            if (distance > bestDistance
                || (MathF.Abs(distance - bestDistance) <= 1e-5f && id >= bestId))
                continue;

            bestDistance = distance;
            bestId = id;
            bestHit = new SpatialBlockRaycastHit(
                block,
                distance,
                origin + direction * distance,
                normal);
        }

        if (bestId == long.MaxValue)
            return false;

        hit = bestHit;
        return true;
    }

    /// <summary>Удаляет все блоки и освобождает индексы.</summary>
    public void Clear()
    {
        _blocks.Clear();
        _cells.Clear();
        _largeBlocks.Clear();
    }

    private List<SpatialBlock> FindOverlaps(SpatialBlock candidate, CellRange range)
    {
        HashSet<long> candidates = CollectCandidates(range);
        var overlaps = new List<SpatialBlock>();
        ConvexBlockShape candidateShape = ResolveShape(candidate);
        foreach (long id in candidates)
        {
            if (id == candidate.InstanceId)
                continue;

            SpatialBlock existing = _blocks[id];
            if (ConvexBlockCollision.Overlaps(
                candidateShape, candidate.Geometry,
                ResolveShape(existing), existing.Geometry))
                overlaps.Add(existing);
        }

        return overlaps;
    }

    private HashSet<long> CollectCandidates(Vector3 min, Vector3 max)
    {
        if (!TryGetCellRange(min, max, out CellRange range))
            return [.. _blocks.Keys];

        return CollectCandidates(range);
    }

    private HashSet<long> CollectCandidates(CellRange range)
    {
        if (range.UsesOverflowList)
            return [.. _blocks.Keys];

        var candidates = new HashSet<long>(_largeBlocks);
        for (long x = range.MinX; x <= range.MaxX; x++)
        for (long y = range.MinY; y <= range.MaxY; y++)
        for (long z = range.MinZ; z <= range.MaxZ; z++)
        {
            if (_cells.TryGetValue(new CellKey(x, y, z), out HashSet<long>? ids))
                candidates.UnionWith(ids);
        }

        return candidates;
    }

    private bool TryGetCellRange(BlockInstanceGeometry geometry, out CellRange range)
    {
        (Vector3 min, Vector3 max) = geometry.GetAxisAlignedBounds();
        return TryGetCellRange(min, max, out range);
    }

    private bool TryGetCellRange(Vector3 min, Vector3 max, out CellRange range)
    {
        range = default;
        if (!IsFinite(min) || !IsFinite(max)
            || !TryCellCoordinate(min.X, out long minX)
            || !TryCellCoordinate(min.Y, out long minY)
            || !TryCellCoordinate(min.Z, out long minZ)
            || !TryCellCoordinate(max.X, out long maxX)
            || !TryCellCoordinate(max.Y, out long maxY)
            || !TryCellCoordinate(max.Z, out long maxZ)
            || maxX < minX || maxY < minY || maxZ < minZ)
            return false;

        bool overflow = ExceedsMaximumCells(minX, minY, minZ, maxX, maxY, maxZ);
        range = new CellRange(minX, minY, minZ, maxX, maxY, maxZ, overflow);
        return true;
    }

    private bool TryCellCoordinate(float coordinate, out long cell)
    {
        double value = Math.Floor((double)coordinate / CellSize);
        if (!double.IsFinite(value)
            || value < -MaximumExactCellCoordinate
            || value > MaximumExactCellCoordinate)
        {
            cell = 0;
            return false;
        }

        cell = (long)value;
        return true;
    }

    private bool ExceedsMaximumCells(
        long minX, long minY, long minZ,
        long maxX, long maxY, long maxZ)
    {
        double sizeX = (double)maxX - minX + 1d;
        double sizeY = (double)maxY - minY + 1d;
        double sizeZ = (double)maxZ - minZ + 1d;
        return sizeX * sizeY * sizeZ > MaximumCellsPerBlock;
    }

    private void AddToIndex(long instanceId, CellRange range)
    {
        if (range.UsesOverflowList)
        {
            _largeBlocks.Add(instanceId);
            return;
        }

        for (long x = range.MinX; x <= range.MaxX; x++)
        for (long y = range.MinY; y <= range.MaxY; y++)
        for (long z = range.MinZ; z <= range.MaxZ; z++)
        {
            var key = new CellKey(x, y, z);
            if (!_cells.TryGetValue(key, out HashSet<long>? ids))
                _cells.Add(key, ids = []);
            ids.Add(instanceId);
        }
    }

    private void RemoveFromIndex(long instanceId, CellRange range)
    {
        if (range.UsesOverflowList)
        {
            _largeBlocks.Remove(instanceId);
            return;
        }

        for (long x = range.MinX; x <= range.MaxX; x++)
        for (long y = range.MinY; y <= range.MaxY; y++)
        for (long z = range.MinZ; z <= range.MaxZ; z++)
        {
            var key = new CellKey(x, y, z);
            if (!_cells.TryGetValue(key, out HashSet<long>? ids))
                continue;

            ids.Remove(instanceId);
            if (ids.Count == 0)
                _cells.Remove(key);
        }
    }

    private bool IsValidBlock(SpatialBlock block) =>
        block.InstanceId > 0
        && !block.Block.IsAir
        && block.Block.Health > 0
        && block.Geometry.IsValid
        && (block.ShapeOverride is null || Enum.IsDefined(block.ShapeOverride.Value));

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
