using System.Numerics;
using Engine.Parameters;
using Engine.Scene;
using Engine.World;

namespace Engine.Structures;

/// <summary>Сводка по структуре. Центр масс задан в локальных координатах (начало в центре сетки).</summary>
public readonly record struct StructureStats(
    int BlockCount,
    int DisconnectedCount,
    float TotalMass,
    Vector3 CenterOfMass,
    int TotalHealth,
    int MaxHealth,
    float TotalVolume,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    StructureInertiaTensor InertiaTensor)
{
    public Vector3 BoundsSize => BoundsMax - BoundsMin;
    public float HullIntegrityRatio => MaxHealth > 0 ? (float)TotalHealth / MaxHealth : 0f;
}

public enum DamageOutcome
{
    /// <summary>Урон никуда не попал (нет блока или нулевой урон).</summary>
    None,

    /// <summary>Блок получил урон и остался на месте.</summary>
    Damaged,

    /// <summary>Здоровье блока закончилось, блок уничтожен.</summary>
    Destroyed,
}

/// <summary>Информация об уничтоженном блоке для подписчиков события <see cref="BlockStructure.BlockDestroyed"/>.</summary>
public readonly record struct BlockDestroyedInfo(int X, int Y, int Z, Block Block, bool WasCore);

/// <summary>Запрос на размещение блока произвольного физического размера.</summary>
public readonly record struct SpatialBlockPlacement(
    ushort BlockId,
    BlockInstanceGeometry Geometry,
    BlockShapeKind? ShapeOverride = null);

/// <summary>Информация об удалённом spatial-экземпляре блока.</summary>
public readonly record struct SpatialBlockDestroyedInfo(
    long InstanceId, Block Block, BlockInstanceGeometry Geometry, bool WasCore);

/// <summary>
/// Составной объект из блоков: корабль, станция, дрон, астероид. Это один объект сцены (положение, поворот,
/// родитель, дети, параметры), внутри которого трёхмерная сетка блоков. У каждого блока есть тип и здоровье,
/// а при необходимости и свои именованные параметры, которые можно добавить позже.
/// Блоки лежат в системе координат сетки, лучи из мира переводятся в неё обратной мировой матрицей,
/// поэтому структуру можно двигать и поворачивать. Предполагается масштаб 1.
/// </summary>
public partial class BlockStructure : SceneObject
{
    public const int MaximumBatchPlacementCount = 256;
    public const int MaximumSpatialBlockCount = 4096;

    // Float transforms and DDA boundary intersections can drift by a few ULPs.
    // Larger deviations are rejected instead of being silently converted into a hit.
    private const float RayHitPointTolerance = 1e-3f;
    private long _geometryRevision;

    private static readonly (int X, int Y, int Z)[] Neighbors =
        [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    private readonly bool[] _connected;
    private readonly SpatialBlockWorld _spatialWorld;
    private readonly long[] _legacySpatialIdsByCell;
    private readonly Dictionary<long, int> _legacyCellBySpatialId = [];
    private readonly HashSet<long> _legacySpatialIds = [];
    private readonly HashSet<long> _connectedSpatialIds = [];
    private long _nextSpatialInstanceId;
    private long _coreSpatialInstanceId;
    private const float SpatialContactTolerance = 1e-4f;
    private readonly Dictionary<int, ParameterSet> _blockParameters = [];
    private readonly Dictionary<long, ParameterSet> _spatialBlockParameters = [];
    private readonly Dictionary<int, AdaptiveVoxelBlock> _adaptiveBlocks = [];
    private readonly float _minimumFragmentSize;
    private SubdivisionBudgetPool _subdivisionBudget;

    /// <param name="registry">Справочник типов блоков (из прототипов).</param>
    /// <param name="coreBlockId">Прототип ядра; по умолчанию берётся блок-ядро реестра.</param>
    public BlockStructure(string name, int sizeX, int sizeY, int sizeZ, BlockRegistry registry,
        string? coreBlockId = null, int subdivisionBudgetCapacity = 32_768,
        float minimumFragmentSize = 0.125f) : base(name)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Registry = registry;
        _spatialWorld = new SpatialBlockWorld(shapeResolver: blockId =>
            Registry.Find(blockId)?.ShapeGeometry
            ?? throw new InvalidOperationException($"Неизвестный prototype BlockId {blockId} в spatial world."));
        if (!float.IsFinite(minimumFragmentSize) || minimumFragmentSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(minimumFragmentSize));
        _minimumFragmentSize = minimumFragmentSize;
        _subdivisionBudget = new SubdivisionBudgetPool(subdivisionBudgetCapacity);

        var core = coreBlockId is null ? registry.DefaultCore : registry.Get(coreBlockId);
        if (!core.IsCore)
            throw new ArgumentException($"Блок «{core.PrototypeId}» не является ядром (isCore: true).", nameof(coreBlockId));

        Grid = new BlockWorld(sizeX, sizeY, sizeZ);
        Sandbox = new BlockSandbox(Grid);
        Core = (sizeX / 2, sizeY / 2, sizeZ / 2);
        _connected = new bool[Grid.BlockCount];
        _legacySpatialIdsByCell = new long[Grid.BlockCount];

        PlaceBlockAt(Core.X, Core.Y, Core.Z, core.Id);
    }

    public BlockRegistry Registry { get; }

    /// <summary>Общий резерв подразделения всех блоков этой структуры.</summary>
    public SubdivisionBudgetPool SubdivisionBudget => _subdivisionBudget;

    /// <summary>Legacy-проекция 1×1×1 для существующего UI и сетевого кода.</summary>
    public BlockWorld Grid { get; }
    public BlockSandbox Sandbox { get; }

    /// <summary>Количество экземпляров в пространственной модели.</summary>
    public int SpatialBlockCount => _spatialWorld.Count;

    /// <summary>Неизменяемый снимок всех пространственных блоков в порядке InstanceId.</summary>
    public IReadOnlyList<SpatialBlock> SpatialBlocks => _spatialWorld.GetAll();

    /// <summary>Перебор без выделения массива; предназначен для клиентского рендера.</summary>
    public IEnumerable<SpatialBlock> EnumerateSpatialBlocks() => _spatialWorld.Enumerate();

    /// <summary>Возвращает convex-форму конкретного экземпляра с учётом его Match Shape override.</summary>
    public ConvexBlockShape GetSpatialBlockShape(SpatialBlock block) => _spatialWorld.ResolveShape(block);

    /// <summary>Идентификатор пространственного экземпляра ядра, если ядро существует.</summary>
    public long CoreSpatialInstanceId => _coreSpatialInstanceId;

    /// <summary>Проверяет связь spatial-экземпляра с ядром.</summary>
    public bool IsSpatialBlockConnected(long instanceId) => _connectedSpatialIds.Contains(instanceId);

    /// <summary>Получает spatial-экземпляр блока по стабильному для конструкции ID.</summary>
    public bool TryGetSpatialBlock(long instanceId, out SpatialBlock block) =>
        _spatialWorld.TryGet(instanceId, out block);

    /// <summary>Проверяет, представлен ли экземпляр старой ячейкой сетки.</summary>
    public bool IsLegacySpatialBlock(long instanceId) => _legacySpatialIds.Contains(instanceId);

    /// <summary>Получает координаты сеточной ячейки по локальному legacy InstanceId.</summary>
    public bool TryGetLegacyCell(long instanceId, out (int X, int Y, int Z) cell)
    {
        cell = default;
        if (!_legacyCellBySpatialId.TryGetValue(instanceId, out int index)
            || !_spatialWorld.TryGet(instanceId, out _))
            return false;

        int x = index % Grid.SizeX;
        int y = index / Grid.SizeX % Grid.SizeY;
        int z = index / (Grid.SizeX * Grid.SizeY);
        if (_legacySpatialIdsByCell[index] != instanceId || Grid.GetBlock(x, y, z).IsAir)
            return false;

        cell = (x, y, z);
        return true;
    }

    /// <summary>Получает пространственную геометрию legacy-блока по координатам его ячейки.</summary>
    public bool TryGetLegacySpatialBlock(int x, int y, int z, out SpatialBlock block)
    {
        block = default;
        if (!Grid.IsInside(x, y, z))
            return false;

        long instanceId = _legacySpatialIdsByCell[Index(x, y, z)];
        return instanceId != 0 && _spatialWorld.TryGet(instanceId, out block);
    }

    /// <summary>
    /// Находит ближайший spatial-блок. Игровые/legacy-потребители по умолчанию исключают grid projection,
    /// а gridless Builder может включить их, чтобы старые блоки выбирались тем же лучом, что и OBB.
    /// </summary>
    public bool RaycastSpatial(
        Vector3 worldOrigin,
        Vector3 worldDirection,
        float reach,
        out SpatialBlockRaycastHit hit,
        bool includeLegacy = false)
    {
        hit = default;
        if (!float.IsFinite(reach) || reach < 0f
            || !TryToStructureRay(worldOrigin, worldDirection, out Vector3 origin, out Vector3 direction)
            || !_spatialWorld.TryRaycast(
                origin, direction, reach, out hit,
                includeLegacy ? null : _legacySpatialIds))
            return false;

        Vector3 worldPoint = Vector3.Transform(hit.Position, WorldMatrix);
        Vector3 worldNormal = Vector3.TransformNormal(hit.Normal, WorldMatrix);
        if (!float.IsFinite(worldNormal.LengthSquared()) || worldNormal.LengthSquared() < 1e-12f)
            return false;

        hit = hit with
        {
            Position = worldPoint,
            Normal = Vector3.Normalize(worldNormal)
        };
        return true;
    }

    /// <summary>Возвращает связанную по физическим контактам граней группу того же типа блока.</summary>
    public IReadOnlyList<long> GetSpatialConnectedGroup(long rootInstanceId, int maximumCount = MaximumBatchPlacementCount)
    {
        if (maximumCount < 1 || maximumCount > MaximumBatchPlacementCount
            || !_spatialWorld.TryGet(rootInstanceId, out SpatialBlock root)
            || IsAdaptiveLegacySpatialBlock(rootInstanceId))
            return [];

        var visited = new HashSet<long> { rootInstanceId };
        var pending = new Queue<SpatialBlock>();
        pending.Enqueue(root);
        while (pending.Count > 0 && visited.Count <= maximumCount)
        {
            SpatialBlock current = pending.Dequeue();
            foreach (SpatialBlock candidate in _spatialWorld.QueryNearby(current.Geometry, SpatialContactTolerance))
            {
                if (candidate.Block.Id != root.Block.Id
                    || IsAdaptiveLegacySpatialBlock(candidate.InstanceId)
                    || visited.Contains(candidate.InstanceId)
                    || !_spatialWorld.TouchesFace(current, candidate, SpatialContactTolerance))
                    continue;

                visited.Add(candidate.InstanceId);
                pending.Enqueue(candidate);
            }
        }

        return visited.Count > maximumCount
            ? []
            : visited.Order().ToArray();
    }

    /// <summary>Изменяет габариты/ориентацию свободного spatial-блока, только если он остаётся непересекающимся и связанным.</summary>
    public bool TrySetSpatialGeometry(long instanceId, BlockInstanceGeometry geometry)
    {
        if (!geometry.IsValid || instanceId == _coreSpatialInstanceId
            || !_spatialWorld.TryGet(instanceId, out SpatialBlock original))
            return false;

        BlockDefinition? definition = Registry.Find(original.Block.Id);
        if (definition is null || definition.IsCore || !definition.CanResize
            || !definition.AllowsSize(geometry.Dimensions.Value))
            return false;

        ushort resizedHealth = Math.Min(
            original.Block.Health,
            ScaleMaximumHealth(definition, geometry, original.ShapeOverride));
        Block resizedBlock = original.Block.WithHealth(resizedHealth);

        if (_legacySpatialIds.Contains(instanceId))
        {
            SpatialBlock[] replacements = _spatialWorld.GetAll()
                .Where(block => !_legacySpatialIds.Contains(block.InstanceId) || block.InstanceId == instanceId)
                .Select(block => block.InstanceId == instanceId
                    ? block with { Geometry = geometry, Block = resizedBlock }
                    : block)
                .ToArray();
            return TryReplaceSpatialBlocks(replacements, promoteMatchingLegacy: true);
        }
        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock block in _spatialWorld.GetAll())
        {
            SpatialBlock candidate = block.InstanceId == instanceId
                ? block with { Geometry = geometry, Block = resizedBlock }
                : block;
            if (!staging.TryAdd(candidate))
                return false;
        }

        if (FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count != staging.Count
            || !_spatialWorld.TryUpdateGeometry(instanceId, geometry)
            || !_spatialWorld.TrySetBlock(instanceId, resizedBlock))
            return false;

        Recalculate();
        if (_connectedSpatialIds.Count == _spatialWorld.Count)
            return true;

        _spatialWorld.TryUpdateGeometry(instanceId, original.Geometry);
        _spatialWorld.TrySetBlock(instanceId, original.Block);
        Recalculate();
        return false;
    }

    /// <summary>Проверяет изменение геометрии выбранного экземпляра без изменения структуры.</summary>
    public bool CanSetSpatialGeometry(long instanceId, BlockInstanceGeometry geometry)
    {
        if (!geometry.IsValid || instanceId == _coreSpatialInstanceId
            || !_spatialWorld.TryGet(instanceId, out SpatialBlock original))
            return false;

        BlockDefinition? definition = Registry.Find(original.Block.Id);
        if (definition is null || definition.IsCore || !definition.CanResize
            || !definition.AllowsSize(geometry.Dimensions.Value))
            return false;

        ushort resizedHealth = Math.Min(
            original.Block.Health,
            ScaleMaximumHealth(definition, geometry, original.ShapeOverride));
        SpatialBlock[] replacements = _spatialWorld.GetAll()
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId) || block.InstanceId == instanceId)
            .Select(block => block.InstanceId == instanceId
                ? block with
                {
                    Geometry = geometry,
                    Block = block.Block.WithHealth(resizedHealth)
                }
                : block)
            .ToArray();

        return CanReplaceSpatialGeometry(replacements);
    }

    /// <summary>
    /// Рассчитывает изменение размера относительно явно выбранной грани.
    /// Противоположная грань остаётся неподвижной; серверу не требуется угадывать опорный блок.
    /// </summary>
    public bool TryCreateSpatialResizeGeometry(
        long instanceId,
        BlockDimensions dimensions,
        SpatialBlockFace face,
        out BlockInstanceGeometry geometry)
    {
        geometry = default;
        if (!dimensions.IsValid || !Enum.IsDefined(face)
            || instanceId == _coreSpatialInstanceId
            || !_spatialWorld.TryGet(instanceId, out SpatialBlock current))
            return false;

        BlockDefinition? definition = Registry.Find(current.Block.Id);
        if (definition is null || definition.IsCore || !definition.CanResize
            || !definition.AllowsSize(dimensions.Value))
            return false;

        Vector3 localNormal = face switch
        {
            SpatialBlockFace.NegativeX => -Vector3.UnitX,
            SpatialBlockFace.PositiveX => Vector3.UnitX,
            SpatialBlockFace.NegativeY => -Vector3.UnitY,
            SpatialBlockFace.PositiveY => Vector3.UnitY,
            SpatialBlockFace.NegativeZ => -Vector3.UnitZ,
            SpatialBlockFace.PositiveZ => Vector3.UnitZ,
            _ => Vector3.Zero
        };
        if (localNormal == Vector3.Zero)
            return false;

        Vector3 oldSize = current.Geometry.Dimensions.Value;
        Vector3 newSize = dimensions.Value;
        int axis = MathF.Abs(localNormal.X) > 0.5f ? 0
            : MathF.Abs(localNormal.Y) > 0.5f ? 1 : 2;
        float oldExtent = axis == 0 ? oldSize.X : axis == 1 ? oldSize.Y : oldSize.Z;
        float newExtent = axis == 0 ? newSize.X : axis == 1 ? newSize.Y : newSize.Z;
        float halfExtentDelta = (newExtent - oldExtent) * 0.5f;

        Vector3 localCenterOffset = localNormal * halfExtentDelta;
        Vector3 center = current.Geometry.Center
            + Vector3.Transform(localCenterOffset, current.Geometry.Orientation);
        geometry = new BlockInstanceGeometry(center, dimensions, current.Geometry.Orientation);
        return geometry.IsValid;
    }

    /// <summary>Изменяет габариты одного freeform-блока, закрепляя грань, противоположную выбранной.</summary>
    public bool TryResizeSpatialBlock(
        long instanceId,
        BlockDimensions dimensions,
        SpatialBlockFace face) =>
        TryCreateSpatialResizeGeometry(instanceId, dimensions, face, out BlockInstanceGeometry geometry)
        && TrySetSpatialGeometry(instanceId, geometry);

    /// <summary>Проверяет перенос выбранной группы свободных OBB-блоков без изменения структуры.</summary>
    public bool CanMoveSpatialBlocks(IReadOnlyList<long> instanceIds, Vector3 offset) =>
        IsFiniteVector(offset) && offset.LengthSquared() >= 1e-12f
        && TryBuildSpatialTransform(instanceIds,
            block => new BlockInstanceGeometry(
                block.Geometry.Center + offset, block.Geometry.Dimensions, block.Geometry.Orientation),
            offset,
            out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements);

    /// <summary>Атомарно переносит группу свободных OBB-блоков, сохраняя их размеры и ориентации.</summary>
    public bool TryMoveSpatialBlocks(IReadOnlyList<long> instanceIds, Vector3 offset) =>
        IsFiniteVector(offset) && offset.LengthSquared() >= 1e-12f
        && TryBuildSpatialTransform(instanceIds,
            block => new BlockInstanceGeometry(
                block.Geometry.Center + offset, block.Geometry.Dimensions, block.Geometry.Orientation),
            offset,
            out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements)
        && TryReplaceSpatialBlocks(replacements, promoteMatchingLegacy: true);

    /// <summary>Проверяет атомарную вставку legacy-ячеек и свободных OBB-блоков одной группой.</summary>
    public bool CanPlaceMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z, ushort BlockId)> legacyPlacements,
        IReadOnlyList<SpatialBlockPlacement> spatialPlacements)
    {
        ArgumentNullException.ThrowIfNull(legacyPlacements);
        ArgumentNullException.ThrowIfNull(spatialPlacements);
        int totalCount = legacyPlacements.Count + spatialPlacements.Count;
        if (IsDestroyed || legacyPlacements.Count == 0 || spatialPlacements.Count == 0
            || totalCount > MaximumBatchPlacementCount
            || _spatialWorld.Count > MaximumSpatialBlockCount - totalCount
            || _coreSpatialInstanceId == 0
            || _nextSpatialInstanceId >= long.MaxValue - totalCount)
            return false;

        SynchronizeLegacyGrid();
        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock existing in _spatialWorld.GetAll())
            if (!staging.TryAdd(existing, rejectOverlaps: false))
                return false;

        var uniqueCells = new HashSet<(int X, int Y, int Z)>();
        for (int i = 0; i < legacyPlacements.Count; i++)
        {
            var placement = legacyPlacements[i];
            BlockDefinition? definition = Registry.Find(placement.BlockId);
            if (placement.BlockId == 0
                || !Grid.IsInside(placement.X, placement.Y, placement.Z)
                || !uniqueCells.Add((placement.X, placement.Y, placement.Z))
                || !Grid.GetBlock(placement.X, placement.Y, placement.Z).IsAir
                || definition is null || !definition.Buildable
                || !definition.AllowsSize(Vector3.One))
                return false;

            long id = _nextSpatialInstanceId + i + 1;
            var geometry = new BlockInstanceGeometry(
                CellToLocal(placement.X, placement.Y, placement.Z),
                BlockDimensions.Unit,
                Quaternion.Identity);
            if (!staging.TryAdd(new SpatialBlock(
                id,
                new Block(placement.BlockId, ScaleMaximumHealth(definition, geometry)),
                geometry)))
                return false;
        }

        for (int i = 0; i < spatialPlacements.Count; i++)
        {
            SpatialBlockPlacement placement = spatialPlacements[i];
            BlockDefinition? definition = Registry.Find(placement.BlockId);
            if (definition is null || !definition.Buildable
                || !definition.AllowsSize(placement.Geometry.Dimensions.Value)
                || !placement.Geometry.IsValid)
                return false;

            double mass = ConvexBlockShapeLibrary.Get(placement.ShapeOverride ?? definition.Shape)
                .CalculateMassProperties(placement.Geometry.Dimensions, definition.Mass).Mass;
            if (!double.IsFinite(mass) || mass <= 0d || mass > float.MaxValue)
                return false;

            long id = _nextSpatialInstanceId + legacyPlacements.Count + i + 1;
            var block = new Block(
                placement.BlockId,
                ScaleMaximumHealth(definition, placement.Geometry, placement.ShapeOverride));
            if (!staging.TryAdd(new SpatialBlock(id, block, placement.Geometry, placement.ShapeOverride)))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    /// <summary>Атомарно вставляет смешанную группу legacy и OBB одной Builder history транзакцией.</summary>
    public bool TryPlaceMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z, ushort BlockId)> legacyPlacements,
        IReadOnlyList<SpatialBlockPlacement> spatialPlacements)
    {
        ArgumentNullException.ThrowIfNull(legacyPlacements);
        ArgumentNullException.ThrowIfNull(spatialPlacements);
        return TryExecuteBuilderEdit(() =>
        {
            if (!CanPlaceMixedBlocks(legacyPlacements, spatialPlacements))
                return false;

            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            bool Rollback()
            {
                if (!TryApplyBuilderEditSnapshot(before))
                    throw new InvalidOperationException("Не удалось откатить смешанную вставку legacy/OBB.");
                return false;
            }

            foreach (var placement in legacyPlacements)
            {
                Grid.SetBlock(
                    placement.X, placement.Y, placement.Z,
                    new Block(placement.BlockId, Registry.Find(placement.BlockId)!.MaxHealth));
                int index = Index(placement.X, placement.Y, placement.Z);
                _blockParameters.Remove(index);
                _adaptiveBlocks.Remove(index);
            }

            // Сначала синхронизируем новые legacy-ячеки, затем добавляем OBB.
            // Проверка связности увидит только итоговую смешанную конструкцию.
            SynchronizeLegacyGrid();
            if (!TryPlaceSpatialBlocks(spatialPlacements, out _))
                return Rollback();

            Recalculate();
            if (IsDestroyed || Stats.DisconnectedCount != 0)
                return Rollback();

            return true;
        });
    }

    /// <summary>Проверяет смешанное перемещение legacy/OBB без изменения геометрии.</summary>
    public bool CanMoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        Vector3 offset)
    {
        ArgumentNullException.ThrowIfNull(legacySources);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);
        if (IsDestroyed || legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > MaximumBatchPlacementCount
            || !IsFiniteVector(offset))
            return false;

        int deltaX = (int)MathF.Round(offset.X);
        int deltaY = (int)MathF.Round(offset.Y);
        int deltaZ = (int)MathF.Round(offset.Z);
        if ((deltaX == 0 && deltaY == 0 && deltaZ == 0)
            || Vector3.DistanceSquared(offset, new Vector3(deltaX, deltaY, deltaZ)) > 1e-8f)
            return false;

        SynchronizeLegacyGrid();
        var legacyDestinations = new Dictionary<long, (int X, int Y, int Z)>();
        var sourceCells = new HashSet<(int X, int Y, int Z)>();
        var destinationCells = new HashSet<(int X, int Y, int Z)>();
        foreach (var source in legacySources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z)
                || source == Core
                || !sourceCells.Add(source)
                || Grid.GetBlock(source.X, source.Y, source.Z).IsAir)
                return false;

            int targetX = source.X + deltaX;
            int targetY = source.Y + deltaY;
            int targetZ = source.Z + deltaZ;
            if (!Grid.IsInside(targetX, targetY, targetZ)
                || !destinationCells.Add((targetX, targetY, targetZ)))
                return false;

            long legacyId = _legacySpatialIdsByCell[Index(source.X, source.Y, source.Z)];
            if (legacyId == 0 || !legacyDestinations.TryAdd(
                legacyId, (targetX, targetY, targetZ)))
                return false;
        }

        foreach (var destination in destinationCells)
            if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                && !sourceCells.Contains(destination))
                return false;

        var selectedSpatialIds = new HashSet<long>();
        foreach (long instanceId in spatialInstanceIds)
            if (instanceId <= 0 || !selectedSpatialIds.Add(instanceId)
                || _legacySpatialIds.Contains(instanceId)
                || !_spatialWorld.TryGet(instanceId, out _))
                return false;

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock current in _spatialWorld.GetAll())
        {
            SpatialBlock candidate = current;
            if (legacyDestinations.TryGetValue(current.InstanceId, out var destination))
            {
                candidate = current with
                {
                    Geometry = new BlockInstanceGeometry(
                        CellToLocal(destination.X, destination.Y, destination.Z),
                        current.Geometry.Dimensions,
                        current.Geometry.Orientation)
                };
            }
            else if (selectedSpatialIds.Contains(current.InstanceId))
            {
                candidate = current with
                {
                    Geometry = new BlockInstanceGeometry(
                        current.Geometry.Center + offset,
                        current.Geometry.Dimensions,
                        current.Geometry.Orientation)
                };
            }

            if (!staging.TryAdd(candidate))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    /// <summary>Проверяет смешанный quarter-turn поворот legacy/OBB без изменения геометрии.</summary>
    public bool CanRotateMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        ArgumentNullException.ThrowIfNull(legacySources);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);
        if (IsDestroyed || legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > MaximumBatchPlacementCount
            || !Enum.IsDefined(axis) || quarterTurns is 0 or < -3 or > 3
            || !legacySources.Contains(pivot))
            return false;

        SynchronizeLegacyGrid();
        var legacyDestinations = new Dictionary<long, (int X, int Y, int Z)>();
        var sourceCells = new HashSet<(int X, int Y, int Z)>();
        var destinationCells = new HashSet<(int X, int Y, int Z)>();
        foreach (var source in legacySources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z)
                || source == Core
                || !sourceCells.Add(source)
                || Grid.GetBlock(source.X, source.Y, source.Z).IsAir
                || !TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination)
                || !Grid.IsInside(destination.X, destination.Y, destination.Z)
                || !destinationCells.Add(destination))
                return false;

            long legacyId = _legacySpatialIdsByCell[Index(source.X, source.Y, source.Z)];
            if (legacyId == 0 || !legacyDestinations.TryAdd(legacyId, destination))
                return false;
        }

        foreach (var destination in destinationCells)
            if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                && !sourceCells.Contains(destination))
                return false;

        var selectedSpatialIds = new HashSet<long>();
        foreach (long instanceId in spatialInstanceIds)
            if (instanceId <= 0 || !selectedSpatialIds.Add(instanceId)
                || _legacySpatialIds.Contains(instanceId)
                || !_spatialWorld.TryGet(instanceId, out _))
                return false;

        Vector3 pivotPosition = CellToLocal(pivot.X, pivot.Y, pivot.Z);
        Vector3 axisVector = axis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
        Quaternion rotation = Quaternion.CreateFromAxisAngle(axisVector, quarterTurns * (MathF.PI / 2f));
        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock current in _spatialWorld.GetAll())
        {
            SpatialBlock candidate = current;
            if (legacyDestinations.TryGetValue(current.InstanceId, out var destination))
            {
                candidate = current with
                {
                    Geometry = new BlockInstanceGeometry(
                        CellToLocal(destination.X, destination.Y, destination.Z),
                        current.Geometry.Dimensions,
                        Quaternion.Normalize(rotation * current.Geometry.Orientation))
                };
            }
            else if (selectedSpatialIds.Contains(current.InstanceId))
            {
                candidate = current with
                {
                    Geometry = new BlockInstanceGeometry(
                        pivotPosition + Vector3.Transform(current.Geometry.Center - pivotPosition, rotation),
                        current.Geometry.Dimensions,
                        Quaternion.Normalize(rotation * current.Geometry.Orientation))
                };
            }

            if (!staging.TryAdd(candidate))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    /// <summary>
    /// Атомарно перемещает смешанную группу legacy-ячеек и свободных OBB-блоков.
    /// Legacy-сетка принимает только целочисленное смещение; OBB получает тот же вектор в метрах.
    /// Геометрия и связность проверяются после преобразования обеих частей, а не между ними.
    /// </summary>
    public bool TryMoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        Vector3 offset)
    {
        ArgumentNullException.ThrowIfNull(legacySources);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);
        if (legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > MaximumBatchPlacementCount
            || !IsFiniteVector(offset))
            return false;

        int deltaX = (int)MathF.Round(offset.X);
        int deltaY = (int)MathF.Round(offset.Y);
        int deltaZ = (int)MathF.Round(offset.Z);
        if ((deltaX == 0 && deltaY == 0 && deltaZ == 0)
            || Vector3.DistanceSquared(offset, new Vector3(deltaX, deltaY, deltaZ)) > 1e-8f)
            return false;

        return TryExecuteBuilderEdit(() =>
        {
            if (IsDestroyed)
                return false;

            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            bool Rollback()
            {
                if (!TryApplyBuilderEditSnapshot(before))
                    throw new InvalidOperationException("Не удалось откатить смешанное перемещение legacy/OBB.");
                return false;
            }

            var sourceSet = new HashSet<(int X, int Y, int Z)>();
            var destinationSet = new HashSet<(int X, int Y, int Z)>();
            var moves = new List<(
                int SourceX, int SourceY, int SourceZ,
                int DestinationX, int DestinationY, int DestinationZ,
                int SourceIndex, int DestinationIndex,
                Block Block, ParameterSet? Parameters, AdaptiveVoxelBlock? Adaptive)>(legacySources.Count);

            foreach (var source in legacySources)
            {
                if (!Grid.IsInside(source.X, source.Y, source.Z)
                    || source == Core
                    || !sourceSet.Add(source))
                    return false;

                Block block = Grid.GetBlock(source.X, source.Y, source.Z);
                int targetX = source.X + deltaX;
                int targetY = source.Y + deltaY;
                int targetZ = source.Z + deltaZ;
                if (block.IsAir || !Grid.IsInside(targetX, targetY, targetZ)
                    || !destinationSet.Add((targetX, targetY, targetZ)))
                    return false;

                int sourceIndex = Index(source.X, source.Y, source.Z);
                int destinationIndex = Index(targetX, targetY, targetZ);
                _blockParameters.TryGetValue(sourceIndex, out ParameterSet? parameters);
                _adaptiveBlocks.TryGetValue(sourceIndex, out AdaptiveVoxelBlock? adaptive);
                moves.Add((
                    source.X, source.Y, source.Z,
                    targetX, targetY, targetZ,
                    sourceIndex, destinationIndex,
                    block, parameters, adaptive));
            }

            foreach (var destination in destinationSet)
            {
                if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                    && !sourceSet.Contains(destination))
                    return false;
            }

            var uniqueSpatialIds = new HashSet<long>();
            foreach (long instanceId in spatialInstanceIds)
            {
                if (instanceId <= 0 || !uniqueSpatialIds.Add(instanceId)
                    || _legacySpatialIds.Contains(instanceId)
                    || !_spatialWorld.TryGet(instanceId, out _))
                    return false;
            }

            if (!TryBuildSpatialTransform(
                spatialInstanceIds,
                block => new BlockInstanceGeometry(
                    block.Geometry.Center + offset,
                    block.Geometry.Dimensions,
                    block.Geometry.Orientation),
                offset,
                out SpatialBlock[] spatialReplacements))
                return false;

            // Сначала меняем grid без промежуточной проверки связности: OBB-часть
            // ещё находится на старом месте. Полная проверка будет выполнена ниже
            // после обновления обеих частей одной транзакции.
            foreach (var move in moves)
            {
                Grid.RemoveBlock(move.SourceX, move.SourceY, move.SourceZ);
                _blockParameters.Remove(move.SourceIndex);
                _adaptiveBlocks.Remove(move.SourceIndex);
            }

            foreach (var move in moves)
            {
                Grid.SetBlock(move.DestinationX, move.DestinationY, move.DestinationZ, move.Block);
                if (move.Parameters is not null)
                    _blockParameters[move.DestinationIndex] = move.Parameters;
                if (move.Adaptive is not null)
                    _adaptiveBlocks[move.DestinationIndex] = move.Adaptive;
            }

            if (!TryReplaceSpatialBlocks(spatialReplacements))
                return Rollback();

            Recalculate();
            if (IsDestroyed || Stats.DisconnectedCount != 0)
                return Rollback();

            return true;
        });
    }

    /// <summary>
    /// Атомарно поворачивает смешанную группу legacy-ячеек и свободных OBB-блоков
    /// вокруг центра выбранной legacy-ячейки на общий quarter-turn.
    /// </summary>
    public bool TryRotateMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        ArgumentNullException.ThrowIfNull(legacySources);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);
        if (legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > MaximumBatchPlacementCount
            || !Enum.IsDefined(axis) || quarterTurns is 0 or < -3 or > 3
            || !legacySources.Contains(pivot))
            return false;

        return TryExecuteBuilderEdit(() =>
        {
            if (IsDestroyed)
                return false;

            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            bool Rollback()
            {
                if (!TryApplyBuilderEditSnapshot(before))
                    throw new InvalidOperationException("Не удалось откатить смешанный поворот legacy/OBB.");
                return false;
            }

            var sourceSet = new HashSet<(int X, int Y, int Z)>();
            var destinationSet = new HashSet<(int X, int Y, int Z)>();
            var moves = new List<(
                int SourceX, int SourceY, int SourceZ,
                int DestinationX, int DestinationY, int DestinationZ,
                int SourceIndex, int DestinationIndex,
                Block Block, ParameterSet? Parameters, AdaptiveVoxelBlock? Adaptive,
                bool HadOrientation, Quaternion PreviousOrientation,
                BlockRotationAxis LocalAxis, int LocalTurns)>(legacySources.Count);

            foreach (var source in legacySources)
            {
                if (!Grid.IsInside(source.X, source.Y, source.Z)
                    || source == Core
                    || !sourceSet.Add(source)
                    || Grid.GetBlock(source.X, source.Y, source.Z).IsAir
                    || !TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination)
                    || !Grid.IsInside(destination.X, destination.Y, destination.Z)
                    || !destinationSet.Add(destination))
                    return false;

                int sourceIndex = Index(source.X, source.Y, source.Z);
                int destinationIndex = Index(destination.X, destination.Y, destination.Z);
                _blockParameters.TryGetValue(sourceIndex, out ParameterSet? parameters);
                _adaptiveBlocks.TryGetValue(sourceIndex, out AdaptiveVoxelBlock? adaptive);
                Quaternion previousOrientation = ReadBlockOrientation(parameters);
                (BlockRotationAxis localAxis, int localTurns) =
                    GetLocalRotation(previousOrientation, axis, quarterTurns);
                moves.Add((
                    source.X, source.Y, source.Z,
                    destination.X, destination.Y, destination.Z,
                    sourceIndex, destinationIndex,
                    Grid.GetBlock(source.X, source.Y, source.Z),
                    parameters, adaptive, HasBlockOrientation(parameters), previousOrientation,
                    localAxis, localTurns));
            }

            foreach (var destination in destinationSet)
            {
                if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                    && !sourceSet.Contains(destination))
                    return false;
            }

            var uniqueSpatialIds = new HashSet<long>();
            foreach (long instanceId in spatialInstanceIds)
            {
                if (instanceId <= 0 || !uniqueSpatialIds.Add(instanceId)
                    || _legacySpatialIds.Contains(instanceId)
                    || !_spatialWorld.TryGet(instanceId, out _))
                    return false;
            }

            Vector3 pivotPosition = CellToLocal(pivot.X, pivot.Y, pivot.Z);
            if (!TryBuildSpatialRotation(
                spatialInstanceIds, pivotPosition, axis, quarterTurns,
                out SpatialBlock[] spatialReplacements))
                return false;

            Quaternion rotationDelta = Quaternion.CreateFromAxisAngle(
                axis switch
                {
                    BlockRotationAxis.X => Vector3.UnitX,
                    BlockRotationAxis.Y => Vector3.UnitY,
                    BlockRotationAxis.Z => Vector3.UnitZ,
                    _ => throw new ArgumentOutOfRangeException(nameof(axis)),
                },
                quarterTurns * (MathF.PI * 0.5f));

            foreach (var move in moves)
            {
                Grid.RemoveBlock(move.SourceX, move.SourceY, move.SourceZ);
                _blockParameters.Remove(move.SourceIndex);
                _adaptiveBlocks.Remove(move.SourceIndex);
            }

            foreach (var move in moves)
            {
                Grid.SetBlock(move.DestinationX, move.DestinationY, move.DestinationZ, move.Block);
                ParameterSet parameters = move.Parameters ?? new ParameterSet();
                WriteBlockOrientation(parameters, Quaternion.Normalize(rotationDelta * move.PreviousOrientation));
                _blockParameters[move.DestinationIndex] = parameters;

                if (move.Adaptive is not null)
                {
                    move.Adaptive.RotateQuarterTurns(move.LocalAxis, move.LocalTurns);
                    _adaptiveBlocks[move.DestinationIndex] = move.Adaptive;
                }
            }

            if (!TryReplaceSpatialBlocks(spatialReplacements))
                return Rollback();

            Recalculate();
            if (IsDestroyed || Stats.DisconnectedCount != 0)
                return Rollback();

            return true;
        });
    }

    /// <summary>Проверяет поворот выбранной группы вокруг точки в локальных координатах корабля кратно 90°.</summary>
    public bool CanRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, int quarterTurns) =>
        TryBuildSpatialRotation(instanceIds, pivot, axis, quarterTurns, out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements);

    /// <summary>Проверяет произвольный поворот выбранной группы вокруг точки в локальных координатах корабля.</summary>
    public bool CanRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, float angleRadians) =>
        TryBuildSpatialRotation(instanceIds, pivot, axis, angleRadians, out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements);

    /// <summary>Атомарно поворачивает группу вокруг указанной точки на кратный 90° угол.</summary>
    public bool TryRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, int quarterTurns) =>
        TryBuildSpatialRotation(instanceIds, pivot, axis, quarterTurns, out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements)
        && TryReplaceSpatialBlocks(replacements, promoteMatchingLegacy: true);

    /// <summary>Атомарно поворачивает группу вокруг указанной точки на произвольный угол в радианах.</summary>
    public bool TryRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, float angleRadians) =>
        TryBuildSpatialRotation(instanceIds, pivot, axis, angleRadians, out SpatialBlock[] replacements)
        && CanReplaceSpatialGeometry(replacements)
        && TryReplaceSpatialBlocks(replacements, promoteMatchingLegacy: true);

    /// <summary>
    /// Заменяет полный набор freeform-блоков авторитетным снимком. Legacy-ячейки сохраняются;
    /// их локальные ID переназначаются только при коллизии с серверными InstanceId.
    /// новый набор сначала проверяется во временном spatial-индексе, затем применяется целиком.
    /// </summary>
    public bool TryReplaceSpatialBlocks(
        IReadOnlyList<SpatialBlock> replacements,
        bool promoteMatchingLegacy = false)
    {
        ArgumentNullException.ThrowIfNull(replacements);
        if (replacements.Count > MaximumSpatialBlockCount)
            return false;

        var incomingIds = new HashSet<long>();
        foreach (SpatialBlock replacement in replacements)
            if (replacement.InstanceId <= 0
                || replacement.InstanceId == long.MaxValue
                || !incomingIds.Add(replacement.InstanceId))
                return false;

        SynchronizeLegacyGrid();
        if (_coreSpatialInstanceId == 0
            || replacements.Count > MaximumSpatialBlockCount)
            return false;

        // Grid legacy IDs are local implementation details and may differ between client and server.
        // Move any colliding legacy IDs out of the incoming server-owned ID set before replacing
        // freeform state, otherwise a perfectly valid server snapshot could be rejected on a client.
        HashSet<long> promotedLegacyIds = promoteMatchingLegacy
            ? _legacySpatialIds.Where(incomingIds.Contains).ToHashSet()
            : [];

        if (promotedLegacyIds.Count > 0)
        {
            foreach (long id in promotedLegacyIds)
            {
                if (!_legacyCellBySpatialId.TryGetValue(id, out int legacyIndex)
                    || _adaptiveBlocks.ContainsKey(legacyIndex))
                    return false;
            }
        }

        int untouchedLegacyCount = _legacySpatialIds.Count - promotedLegacyIds.Count;
        if (replacements.Count > MaximumSpatialBlockCount - untouchedLegacyCount)
            return false;

        int legacyIdCollisions = _legacySpatialIds.Count(id =>
            incomingIds.Contains(id) && !promotedLegacyIds.Contains(id));
        long nextLegacyId = Math.Max(_nextSpatialInstanceId, incomingIds.Count > 0 ? incomingIds.Max() : 0L);
        if (nextLegacyId > long.MaxValue - 1L - legacyIdCollisions)
            return false;
        _nextSpatialInstanceId = nextLegacyId;

        foreach (SpatialBlock legacy in _spatialWorld.Enumerate().Where(block => _legacySpatialIds.Contains(block.InstanceId)).ToArray())
        {
            if (!incomingIds.Contains(legacy.InstanceId) || promotedLegacyIds.Contains(legacy.InstanceId))
                continue;

            long oldId = legacy.InstanceId;
            if (!_legacyCellBySpatialId.TryGetValue(oldId, out int cellIndex)
                || !_spatialWorld.TryRemove(oldId, out _))
                return false;

            long replacementId = NextSpatialInstanceId();
            if (!_spatialWorld.TryAdd(legacy with { InstanceId = replacementId }, rejectOverlaps: false))
                throw new InvalidOperationException("Failed to reassign a legacy spatial ID while applying an authoritative snapshot.");

            _legacyCellBySpatialId.Remove(oldId);
            _legacySpatialIds.Remove(oldId);
            _legacyCellBySpatialId.Add(replacementId, cellIndex);
            _legacySpatialIds.Add(replacementId);
            _legacySpatialIdsByCell[cellIndex] = replacementId;
            if (_coreSpatialInstanceId == oldId)
                _coreSpatialInstanceId = replacementId;
        }

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock legacy in _spatialWorld.Enumerate())
        {
            if (_legacySpatialIds.Contains(legacy.InstanceId)
                && !promotedLegacyIds.Contains(legacy.InstanceId)
                && !staging.TryAdd(legacy, rejectOverlaps: false))
                return false;
        }

        var uniqueIds = new HashSet<long>();
        foreach (SpatialBlock replacement in replacements)
        {
            BlockDefinition? definition = Registry.Find(replacement.Block.Id);
            if (replacement.InstanceId <= 0
                || (_legacySpatialIds.Contains(replacement.InstanceId)
                    && !promotedLegacyIds.Contains(replacement.InstanceId))
                || !uniqueIds.Add(replacement.InstanceId)
                || definition is null || definition.IsCore
                || !replacement.Geometry.IsValid
                || !definition.AllowsSize(replacement.Geometry.Dimensions.Value)
                || replacement.Block.Health == 0
                || replacement.Block.Health > ScaleMaximumHealth(definition, replacement.Geometry, replacement.ShapeOverride)
                || !staging.TryAdd(replacement))
                return false;
        }

        if (FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count != staging.Count)
            return false;

        SpatialBlock[] previous = _spatialWorld.GetAll()
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId)
                || promotedLegacyIds.Contains(block.InstanceId))
            .ToArray();
        foreach (SpatialBlock block in previous)
        {
            _spatialWorld.TryRemove(block.InstanceId, out _);
            if (!incomingIds.Contains(block.InstanceId))
                _spatialBlockParameters.Remove(block.InstanceId);
        }

        var added = new List<long>(replacements.Count);
        foreach (SpatialBlock replacement in replacements)
        {
            if (!_spatialWorld.TryAdd(replacement))
            {
                foreach (long addedId in added)
                    _spatialWorld.TryRemove(addedId, out _);
                foreach (SpatialBlock oldBlock in previous)
                    _spatialWorld.TryAdd(oldBlock, rejectOverlaps: false);
                Recalculate();
                return false;
            }

            added.Add(replacement.InstanceId);
        }

        if (staging.Count > 0)
            _nextSpatialInstanceId = Math.Max(
                _nextSpatialInstanceId,
                staging.Enumerate().Max(block => block.InstanceId));

        var promotedMappings = new List<(long InstanceId, int CellIndex, Block Block)>();
        foreach (long id in promotedLegacyIds)
        {
            if (!_legacyCellBySpatialId.Remove(id, out int cellIndex)
                || !_spatialWorld.TryGet(id, out SpatialBlock promoted))
                throw new InvalidOperationException("Не удалось преобразовать legacy-блок в пространственный экземпляр.");

            _legacySpatialIds.Remove(id);
            _legacySpatialIdsByCell[cellIndex] = 0;
            int x = cellIndex % Grid.SizeX;
            int y = cellIndex / Grid.SizeX % Grid.SizeY;
            int z = cellIndex / (Grid.SizeX * Grid.SizeY);
            if (_blockParameters.TryGetValue(cellIndex, out ParameterSet? legacyParameters)
                && !_spatialBlockParameters.ContainsKey(id))
            {
                _spatialBlockParameters[id] = legacyParameters;
            }

            Grid.RemoveBlock(x, y, z);
            promotedMappings.Add((id, cellIndex, promoted.Block));
        }

        Recalculate();
        if (_connectedSpatialIds.Count == _spatialWorld.Count)
        {
            // Параметры прежней ячейки оставляем в истории/снимке; при повторном
            // размещении в освободившейся ячейке PlaceBlockAt сбросит их как устаревшие.
            return true;
        }

        foreach (long addedId in added)
            _spatialWorld.TryRemove(addedId, out _);
        foreach (SpatialBlock oldBlock in previous)
            _spatialWorld.TryAdd(oldBlock, rejectOverlaps: false);
        foreach ((long instanceId, int cellIndex, Block block) in promotedMappings)
        {
            int x = cellIndex % Grid.SizeX;
            int y = cellIndex / Grid.SizeX % Grid.SizeY;
            int z = cellIndex / (Grid.SizeX * Grid.SizeY);
            Grid.SetBlock(x, y, z, block);
            _legacyCellBySpatialId[instanceId] = cellIndex;
            _legacySpatialIds.Add(instanceId);
            _legacySpatialIdsByCell[cellIndex] = instanceId;
        }
        Recalculate();
        return false;
    }

    /// <summary>Атомарно удаляет группу freeform-блоков и дочищает все части, потерявшие контакт с ядром.</summary>
    public int RemoveSpatialBlocks(IReadOnlyList<long> instanceIds)
    {
        ArgumentNullException.ThrowIfNull(instanceIds);
        if (instanceIds.Count == 0 || instanceIds.Count > MaximumBatchPlacementCount)
            return 0;

        var unique = new HashSet<long>();
        foreach (long id in instanceIds)
        {
            if (id == _coreSpatialInstanceId || !unique.Add(id)
                || !_spatialWorld.TryGet(id, out _))
                return 0;

            if (_legacyCellBySpatialId.TryGetValue(id, out int cellIndex)
                && _adaptiveBlocks.ContainsKey(cellIndex))
                return 0; // Повреждённые adaptive fragments пока остаются в прежнем представлении.
        }

        int removed = 0;
        foreach (long id in unique)
        {
            if (!_spatialWorld.TryRemove(id, out SpatialBlock block))
                continue;

            if (_legacyCellBySpatialId.Remove(id, out int legacyIndex))
            {
                _legacySpatialIdsByCell[legacyIndex] = 0;
                _legacySpatialIds.Remove(id);
                int x = legacyIndex % Grid.SizeX;
                int y = legacyIndex / Grid.SizeX % Grid.SizeY;
                int z = legacyIndex / (Grid.SizeX * Grid.SizeY);
                Grid.RemoveBlock(x, y, z);
                _blockParameters.Remove(legacyIndex);
                _adaptiveBlocks.Remove(legacyIndex);
            }

            removed++;
            SpatialBlockDestroyed?.Invoke(new SpatialBlockDestroyedInfo(
                block.InstanceId, block.Block, block.Geometry, WasCore: false));
        }

        if (removed > 0)
        {
            // Сначала удаляем всю выбранную группу, затем один раз пересчитываем связность.
            // Иначе одиночное удаление каждого элемента уничтожает соседей как "отсоединившиеся".
            Recalculate();
            removed += RemoveDisconnectedSpatialBlocks();
        }

        return removed;
    }

    /// <summary>
    /// Атомарно удаляет смешанную группу legacy-ячеек и свободных OBB-блоков.
    /// Ячейки передаются координатами, а freeform-экземпляры — стабильными InstanceId.
    /// После удаления очищаются все части, потерявшие контакт с ядром.
    /// </summary>
    public int RemoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds)
    {
        ArgumentNullException.ThrowIfNull(legacyCells);
        ArgumentNullException.ThrowIfNull(spatialInstanceIds);

        int requestedCount = legacyCells.Count + spatialInstanceIds.Count;
        if (requestedCount is <= 0 or > MaximumBatchPlacementCount)
            return 0;

        var uniqueCells = new HashSet<(int X, int Y, int Z)>();
        foreach ((int x, int y, int z) in legacyCells)
        {
            if (!Grid.IsInside(x, y, z)
                || (x, y, z) == Core
                || !uniqueCells.Add((x, y, z)))
                return 0;

            Block block = Grid.GetBlock(x, y, z);
            if (block.IsAir || Registry.Find(block.Id)?.IsCore == true)
                return 0;
        }

        var uniqueSpatialIds = new HashSet<long>();
        foreach (long id in spatialInstanceIds)
        {
            if (id <= 0 || id == _coreSpatialInstanceId
                || !uniqueSpatialIds.Add(id)
                || _legacyCellBySpatialId.ContainsKey(id)
                || !_spatialWorld.TryGet(id, out SpatialBlock block))
                return 0;

            if (Registry.Find(block.Block.Id) is not { IsCore: false })
                return 0;
        }

        int removed = 0;
        foreach ((int x, int y, int z) in uniqueCells)
        {
            if (!Grid.RemoveBlock(x, y, z))
                continue;

            int index = Index(x, y, z);
            _blockParameters.Remove(index);
            _adaptiveBlocks.Remove(index);
            removed++;
        }

        foreach (long id in uniqueSpatialIds)
        {
            if (!_spatialWorld.TryRemove(id, out SpatialBlock block))
                continue;

            removed++;
            SpatialBlockDestroyed?.Invoke(new SpatialBlockDestroyedInfo(
                block.InstanceId, block.Block, block.Geometry, WasCore: false));
        }

        if (removed == 0)
            return 0;

        Recalculate();
        removed += RemoveDisconnectedSpatialBlocks();
        return removed;
    }

    /// <summary>Ячейка мостика. Legacy-совместимость.</summary>
    public (int X, int Y, int Z) Core { get; }

    public StructureStats Stats { get; private set; }
    public long GeometryRevision => _geometryRevision;

    /// <summary>true, если мостик разрушен. Такая структура больше не принимает новые блоки.</summary>
    public bool IsDestroyed { get; private set; }

    /// <summary>Вызывается при уничтожении блока (здоровье закончилось).</summary>
    public event Action<BlockDestroyedInfo>? BlockDestroyed;

    /// <summary>Вызывается при удалении экземпляра произвольного размера.</summary>
    public event Action<SpatialBlockDestroyedInfo>? SpatialBlockDestroyed;

    /// <summary>Центр ячейки в локальных координатах структуры (начало координат в центре сетки).</summary>
    public Vector3 CellToLocal(int x, int y, int z) =>
        new(x + 0.5f - Grid.SizeX * 0.5f, y + 0.5f - Grid.SizeY * 0.5f, z + 0.5f - Grid.SizeZ * 0.5f);

    /// <summary>Связан ли legacy-блок цепочкой физических контактов граней с ядром.</summary>
    public bool IsConnected(int x, int y, int z) =>
        Grid.IsInside(x, y, z) && _connected[Index(x, y, z)];

    /// <summary>Проверяет одиночное legacy-размещение без изменения структуры.</summary>
    public bool CanPlaceBlockAt(int x, int y, int z, ushort blockId)
    {
        if (IsDestroyed || !Grid.IsInside(x, y, z) || !Grid.GetBlock(x, y, z).IsAir)
            return false;

        var definition = Registry.Find(blockId);
        if (definition is null || !definition.Buildable || !definition.AllowsSize(Vector3.One))
            return false;

        var geometry = new BlockInstanceGeometry(CellToLocal(x, y, z), BlockDimensions.Unit, Quaternion.Identity);
        if (!IsGeometryFree(blockId, geometry))
            return false;

        foreach (SpatialBlock candidate in _spatialWorld.QueryNearby(geometry, SpatialContactTolerance))
            if (_connectedSpatialIds.Contains(candidate.InstanceId)
                && _spatialWorld.TouchesFace(blockId, geometry, candidate, SpatialContactTolerance))
                return true;

        return false;
    }

    /// <summary>
    /// Ставит блок заданного типа в ячейку (заменяя то, что там было) с полным здоровьем этого типа.
    /// Используется для начальной компоновки. Сводка пересчитывается сразу.
    /// </summary>
    public bool PlaceBlockAt(int x, int y, int z, string prototypeId) =>
        PlaceBlockAt(x, y, z, Registry.Get(prototypeId).Id);

    /// <summary>То же, но по числовому Id блока.</summary>
    public bool PlaceBlockAt(int x, int y, int z, ushort blockId)
    {
        var definition = Registry.Find(blockId);
        if (definition is null || !definition.AllowsSize(Vector3.One) || !Grid.IsInside(x, y, z))
            return false;

        int targetIndex = Index(x, y, z);
        long ignoredSpatialId = _legacySpatialIdsByCell[targetIndex];
        var targetGeometry = new BlockInstanceGeometry(
            CellToLocal(x, y, z), BlockDimensions.Unit, Quaternion.Identity);
        if (!IsGeometryFree(blockId, targetGeometry, ignoredSpatialId))
            return false;

        if (!Grid.SetBlock(x, y, z, new Block(blockId, ScaleMaximumHealth(definition, targetGeometry))))
            return false;

        int index = Index(x, y, z);
        _blockParameters.Remove(index); // старые параметры относились к прежнему блоку
        _adaptiveBlocks.Remove(index); // untouched blocks stay in the compact grid representation
        Recalculate();
        return true;
    }

    /// <summary>
    /// Проверяет пакет размещения без изменения сетки. Учитывает цепочку новых блоков:
    /// вся группа должна иметь путь по новым ячейкам до уже связанной части корабля.
    /// </summary>
    public bool CanPlaceBlocks(IReadOnlyList<(int X, int Y, int Z, ushort BlockId)> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        if (IsDestroyed || placements.Count == 0 || placements.Count > MaximumBatchPlacementCount)
            return false;

        var spatialPlacements = new SpatialBlockPlacement[placements.Count];
        var uniqueCells = new HashSet<(int X, int Y, int Z)>();
        for (int i = 0; i < placements.Count; i++)
        {
            var placement = placements[i];
            if (!Grid.IsInside(placement.X, placement.Y, placement.Z)
                || !uniqueCells.Add((placement.X, placement.Y, placement.Z))
                || !Grid.GetBlock(placement.X, placement.Y, placement.Z).IsAir)
                return false;

            spatialPlacements[i] = new SpatialBlockPlacement(
                placement.BlockId,
                new BlockInstanceGeometry(
                    CellToLocal(placement.X, placement.Y, placement.Z),
                    BlockDimensions.Unit,
                    Quaternion.Identity));
        }

        return CanPlaceSpatialBlocks(spatialPlacements);
    }

    /// <summary>
    /// Атомарно добавляет небольшую группу блоков. Все ячейки должны быть пустыми и находиться
    /// в пределах сетки, все типы должны быть доступны для стройки, а каждый новый блок —
    /// соединяться с ядром после применения всей группы.
    /// </summary>
    public bool TryPlaceBlocks(IReadOnlyList<(int X, int Y, int Z, ushort BlockId)> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        if (!CanPlaceBlocks(placements))
            return false;

        var indexes = new HashSet<int>(placements.Count);
        var definitions = new BlockDefinition[placements.Count];

        for (int i = 0; i < placements.Count; i++)
        {
            var placement = placements[i];
            if (!Grid.IsInside(placement.X, placement.Y, placement.Z))
                return false;

            int index = Index(placement.X, placement.Y, placement.Z);
            var definition = Registry.Find(placement.BlockId);
            if (!indexes.Add(index)
                || !Grid.GetBlock(placement.X, placement.Y, placement.Z).IsAir
                || definition is null
                || !definition.Buildable)
                return false;

            definitions[i] = definition;
        }

        for (int i = 0; i < placements.Count; i++)
        {
            var placement = placements[i];
            Grid.SetBlock(placement.X, placement.Y, placement.Z,
                new Block(placement.BlockId, definitions[i].MaxHealth));
            _blockParameters.Remove(Index(placement.X, placement.Y, placement.Z));
            _adaptiveBlocks.Remove(Index(placement.X, placement.Y, placement.Z));
        }

        Recalculate();

        for (int i = 0; i < placements.Count; i++)
        {
            var placement = placements[i];
            if (IsConnected(placement.X, placement.Y, placement.Z))
                continue;

            foreach (var rollback in placements)
                Grid.RemoveBlock(rollback.X, rollback.Y, rollback.Z);

            Recalculate();
            return false;
        }

        return true;
    }

    /// <summary>Проверяет размещение произвольных блоков и связность всей итоговой конструкции по площади контакта граней.</summary>
    public bool CanPlaceSpatialBlocks(IReadOnlyList<SpatialBlockPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        if (IsDestroyed || placements.Count == 0 || placements.Count > MaximumBatchPlacementCount
            || _spatialWorld.Count > MaximumSpatialBlockCount - placements.Count
            || _coreSpatialInstanceId == 0
            || _nextSpatialInstanceId >= long.MaxValue - placements.Count)
            return false;

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock existing in _spatialWorld.GetAll())
            if (!staging.TryAdd(existing, rejectOverlaps: false))
                return false;

        for (int i = 0; i < placements.Count; i++)
        {
            SpatialBlockPlacement placement = placements[i];
            BlockDefinition? definition = Registry.Find(placement.BlockId);
            if (definition is null || !definition.Buildable
                || !definition.AllowsSize(placement.Geometry.Dimensions.Value)
                || !placement.Geometry.IsValid
                || (placement.ShapeOverride is { } shape && !Enum.IsDefined(shape)))
                return false;

            double mass = ConvexBlockShapeLibrary.Get(placement.ShapeOverride ?? definition.Shape)
                .CalculateMassProperties(placement.Geometry.Dimensions, definition.Mass).Mass;
            if (!double.IsFinite(mass) || mass <= 0d || mass > float.MaxValue)
                return false;

            long id = _nextSpatialInstanceId + i + 1;
            var block = new Block(placement.BlockId, ScaleMaximumHealth(definition, placement.Geometry, placement.ShapeOverride));
            if (!staging.TryAdd(new SpatialBlock(id, block, placement.Geometry, placement.ShapeOverride)))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    private bool IsAdaptiveLegacySpatialBlock(long instanceId) =>
        _legacyCellBySpatialId.TryGetValue(instanceId, out int cellIndex)
        && _adaptiveBlocks.ContainsKey(cellIndex);

    /// <summary>Атомарно добавляет connected-набор spatial-блоков и возвращает присвоенные стабильные ID.</summary>
    public bool TryPlaceSpatialBlocks(IReadOnlyList<SpatialBlockPlacement> placements, out long[] instanceIds)
    {
        instanceIds = [];
        if (placements is null
            || placements.Any(placement => Registry.Find(placement.BlockId)?.Buildable != true)
            || !CanPlaceSpatialBlocks(placements))
            return false;

        var added = new List<long>(placements.Count);
        for (int i = 0; i < placements.Count; i++)
        {
            SpatialBlockPlacement placement = placements[i];
            BlockDefinition definition = Registry.Find(placement.BlockId)!;
            long id = _nextSpatialInstanceId + i + 1;
            var block = new Block(placement.BlockId, ScaleMaximumHealth(definition, placement.Geometry, placement.ShapeOverride));
            if (!_spatialWorld.TryAdd(new SpatialBlock(id, block, placement.Geometry, placement.ShapeOverride)))
            {
                foreach (long rollbackId in added)
                    _spatialWorld.TryRemove(rollbackId, out _);
                Recalculate();
                return false;
            }

            added.Add(id);
        }

        _nextSpatialInstanceId += placements.Count;
        Recalculate();
        if (added.Any(id => !_connectedSpatialIds.Contains(id)))
        {
            foreach (long rollbackId in added)
                _spatialWorld.TryRemove(rollbackId, out _);
            _nextSpatialInstanceId -= placements.Count;
            Recalculate();
            return false;
        }

        instanceIds = added.ToArray();
        return true;
    }

    /// <summary>Удаляет spatial-блок и автоматически уничтожает все части, потерявшие связь с ядром.</summary>
    public bool TryRemoveSpatialBlock(long instanceId)
    {
        if (instanceId == _coreSpatialInstanceId
            || !_spatialWorld.TryGet(instanceId, out SpatialBlock removed)
            || !_spatialWorld.TryRemove(instanceId, out _))
            return false;

        if (_legacyCellBySpatialId.Remove(instanceId, out int legacyIndex))
        {
            _legacySpatialIdsByCell[legacyIndex] = 0;
            _legacySpatialIds.Remove(instanceId);
            int x = legacyIndex % Grid.SizeX;
            int y = legacyIndex / Grid.SizeX % Grid.SizeY;
            int z = legacyIndex / (Grid.SizeX * Grid.SizeY);
            Grid.RemoveBlock(x, y, z);
            _blockParameters.Remove(legacyIndex);
            _adaptiveBlocks.Remove(legacyIndex);
        }

        Recalculate();
        SpatialBlockDestroyed?.Invoke(new SpatialBlockDestroyedInfo(
            removed.InstanceId, removed.Block, removed.Geometry, WasCore: false));
        RemoveDisconnectedSpatialBlocks();
        return true;
    }

    /// <summary>Удаляет все пространственные блоки без непрерывного пути по контактам граней к ядру.</summary>
    public int RemoveDisconnectedSpatialBlocks()
    {
        Recalculate();
        SpatialBlock[] disconnected = _spatialWorld.GetAll()
            .Where(block => !_connectedSpatialIds.Contains(block.InstanceId))
            .ToArray();
        if (disconnected.Length == 0)
            return 0;

        foreach (SpatialBlock block in disconnected)
        {
            bool wasCore = block.InstanceId == _coreSpatialInstanceId;
            if (_legacyCellBySpatialId.Remove(block.InstanceId, out int legacyIndex))
            {
                _legacySpatialIdsByCell[legacyIndex] = 0;
                _legacySpatialIds.Remove(block.InstanceId);
                int x = legacyIndex % Grid.SizeX;
                int y = legacyIndex / Grid.SizeX % Grid.SizeY;
                int z = legacyIndex / (Grid.SizeX * Grid.SizeY);
                Grid.RemoveBlock(x, y, z);
                _blockParameters.Remove(legacyIndex);
                _adaptiveBlocks.Remove(legacyIndex);
                BlockDestroyed?.Invoke(new BlockDestroyedInfo(x, y, z, block.Block, wasCore));
            }

            _spatialWorld.TryRemove(block.InstanceId, out _);
            SpatialBlockDestroyed?.Invoke(new SpatialBlockDestroyedInfo(
                block.InstanceId, block.Block, block.Geometry, wasCore));
            if (wasCore)
            {
                _coreSpatialInstanceId = 0;
                IsDestroyed = true;
            }
        }

        Recalculate();
        return disconnected.Length;
    }

    /// <summary>
    /// Проверяет перенос группы без мутации сетки: учитывает исходные/целевые ячейки
    /// и проверяет связность всей конструкции от ядра.
    /// </summary>
    public bool CanMoveBlocks(IReadOnlyList<(int X, int Y, int Z)> sources, int deltaX, int deltaY, int deltaZ)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (IsDestroyed || Stats.DisconnectedCount != 0 || sources.Count == 0
            || sources.Count > MaximumBatchPlacementCount
            || (deltaX == 0 && deltaY == 0 && deltaZ == 0))
            return false;

        var sourceSet = new HashSet<(int X, int Y, int Z)>();
        var destinationSet = new HashSet<(int X, int Y, int Z)>();
        foreach (var source in sources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z) || source == Core
                || !sourceSet.Add(source) || Grid.GetBlock(source.X, source.Y, source.Z).IsAir)
                return false;

            long x = (long)source.X + deltaX;
            long y = (long)source.Y + deltaY;
            long z = (long)source.Z + deltaZ;
            if (x < 0 || x >= Grid.SizeX || y < 0 || y >= Grid.SizeY || z < 0 || z >= Grid.SizeZ)
                return false;
            destinationSet.Add(((int)x, (int)y, (int)z));
        }

        if (destinationSet.Count != sources.Count)
            return false;

        var ignoredSpatialIds = sourceSet
            .Select(source => _legacySpatialIdsByCell[Index(source.X, source.Y, source.Z)])
            .Where(id => id != 0)
            .ToHashSet();
        foreach (var destination in destinationSet)
        {
            if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                && !sourceSet.Contains(destination))
                return false;

            var source = (X: destination.X - deltaX, Y: destination.Y - deltaY, Z: destination.Z - deltaZ);
            int sourceIndex = Index(source.X, source.Y, source.Z);
            Quaternion orientation = _blockParameters.TryGetValue(sourceIndex, out ParameterSet? parameters)
                ? ReadBlockOrientation(parameters)
                : Quaternion.Identity;
            var geometry = new BlockInstanceGeometry(
                CellToLocal(destination.X, destination.Y, destination.Z),
                BlockDimensions.Unit,
                orientation);
            Block sourceBlock = Grid.GetBlock(source.X, source.Y, source.Z);
            if (sourceBlock.IsAir || !IsGeometryFree(sourceBlock.Id, geometry, ignoredSpatialIds))
                return false;
        }

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock current in _spatialWorld.GetAll())
            if (!ignoredSpatialIds.Contains(current.InstanceId)
                && !staging.TryAdd(current, rejectOverlaps: false))
                return false;

        foreach (var source in sourceSet)
        {
            int sourceIndex = Index(source.X, source.Y, source.Z);
            long instanceId = _legacySpatialIdsByCell[sourceIndex];
            if (!_spatialWorld.TryGet(instanceId, out SpatialBlock current))
                return false;

            var destination = (X: source.X + deltaX, Y: source.Y + deltaY, Z: source.Z + deltaZ);
            var geometry = new BlockInstanceGeometry(
                CellToLocal(destination.X, destination.Y, destination.Z),
                current.Geometry.Dimensions,
                current.Geometry.Orientation);
            if (!staging.TryAdd(current with { Geometry = geometry }))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    /// <summary>
    /// Перемещает группу блоков как одну транзакцию. Сохраняет здоровье, параметры и деревья урона.
    /// Если после переноса хотя бы один блок отсоединяется от ядра, исходная структура восстанавливается.
    /// </summary>
    public bool TryMoveBlocks(IReadOnlyList<(int X, int Y, int Z)> sources, int deltaX, int deltaY, int deltaZ)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (!CanMoveBlocks(sources, deltaX, deltaY, deltaZ))
            return false;

        var sourceSet = new HashSet<(int X, int Y, int Z)>();
        var destinationSet = new HashSet<(int X, int Y, int Z)>();
        var moves = new List<(
            int SourceX, int SourceY, int SourceZ,
            int DestinationX, int DestinationY, int DestinationZ,
            int SourceIndex, int DestinationIndex,
            Block Block, ParameterSet? Parameters, AdaptiveVoxelBlock? Adaptive)>(sources.Count);

        foreach (var source in sources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z)
                || !sourceSet.Add(source)
                || source == Core)
                return false;

            Block block = Grid.GetBlock(source.X, source.Y, source.Z);
            if (block.IsAir)
                return false;

            int targetX = source.X + deltaX;
            int targetY = source.Y + deltaY;
            int targetZ = source.Z + deltaZ;
            if (!Grid.IsInside(targetX, targetY, targetZ)
                || !destinationSet.Add((targetX, targetY, targetZ)))
                return false;

            int sourceIndex = Index(source.X, source.Y, source.Z);
            int destinationIndex = Index(targetX, targetY, targetZ);
            _blockParameters.TryGetValue(sourceIndex, out ParameterSet? parameters);
            _adaptiveBlocks.TryGetValue(sourceIndex, out AdaptiveVoxelBlock? adaptive);
            moves.Add((
                source.X, source.Y, source.Z,
                targetX, targetY, targetZ,
                sourceIndex, destinationIndex,
                block, parameters, adaptive));
        }

        // Целевые ячейки могут пересекаться с исходной группой, но не с посторонними блоками.
        foreach (var move in moves)
        {
            Block target = Grid.GetBlock(move.DestinationX, move.DestinationY, move.DestinationZ);
            if (!target.IsAir && !sourceSet.Contains((move.DestinationX, move.DestinationY, move.DestinationZ)))
                return false;
        }

        foreach (var move in moves)
        {
            Grid.RemoveBlock(move.SourceX, move.SourceY, move.SourceZ);
            _blockParameters.Remove(move.SourceIndex);
            _adaptiveBlocks.Remove(move.SourceIndex);
        }

        foreach (var move in moves)
        {
            Grid.SetBlock(move.DestinationX, move.DestinationY, move.DestinationZ, move.Block);
            if (move.Parameters is not null)
                _blockParameters[move.DestinationIndex] = move.Parameters;
            if (move.Adaptive is not null)
                _adaptiveBlocks[move.DestinationIndex] = move.Adaptive;
        }

        Recalculate();
        if (Stats.DisconnectedCount == 0)
            return true;

        // Откат выполняется целиком: сначала очищаем назначения, затем восстанавливаем источники.
        foreach (var move in moves)
        {
            Grid.RemoveBlock(move.DestinationX, move.DestinationY, move.DestinationZ);
            _blockParameters.Remove(move.DestinationIndex);
            _adaptiveBlocks.Remove(move.DestinationIndex);
        }

        foreach (var move in moves)
        {
            Grid.SetBlock(move.SourceX, move.SourceY, move.SourceZ, move.Block);
            if (move.Parameters is not null)
                _blockParameters[move.SourceIndex] = move.Parameters;
            if (move.Adaptive is not null)
                _adaptiveBlocks[move.SourceIndex] = move.Adaptive;
        }

        Recalculate();
        return false;
    }

    /// <summary>Проверяет поворот выбранной группы на 90-градусные шаги без изменения сетки.</summary>
    public bool CanRotateBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (IsDestroyed || Stats.DisconnectedCount != 0 || sources.Count == 0
            || sources.Count > MaximumBatchPlacementCount
            || !Enum.IsDefined(axis) || quarterTurns is 0 or < -3 or > 3
            || !sources.Contains(pivot))
            return false;

        var sourceSet = new HashSet<(int X, int Y, int Z)>();
        var destinationSet = new HashSet<(int X, int Y, int Z)>();
        foreach (var source in sources)
        {
            if (!Grid.IsInside(source.X, source.Y, source.Z) || source == Core
                || !sourceSet.Add(source) || Grid.GetBlock(source.X, source.Y, source.Z).IsAir
                || !TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination)
                || !Grid.IsInside(destination.X, destination.Y, destination.Z)
                || !destinationSet.Add(destination))
                return false;
        }

        var ignoredSpatialIds = sourceSet
            .Select(source => _legacySpatialIdsByCell[Index(source.X, source.Y, source.Z)])
            .Where(id => id != 0)
            .ToHashSet();
        foreach (var destination in destinationSet)
            if (!Grid.GetBlock(destination.X, destination.Y, destination.Z).IsAir
                && !sourceSet.Contains(destination))
                return false;

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock current in _spatialWorld.GetAll())
            if (!ignoredSpatialIds.Contains(current.InstanceId)
                && !staging.TryAdd(current, rejectOverlaps: false))
                return false;

        Quaternion rotationDelta = Quaternion.CreateFromAxisAngle(
            axis switch
            {
                BlockRotationAxis.X => Vector3.UnitX,
                BlockRotationAxis.Y => Vector3.UnitY,
                BlockRotationAxis.Z => Vector3.UnitZ,
                _ => throw new ArgumentOutOfRangeException(nameof(axis))
            },
            quarterTurns * (MathF.PI * 0.5f));
        foreach (var source in sourceSet)
        {
            int sourceIndex = Index(source.X, source.Y, source.Z);
            long instanceId = _legacySpatialIdsByCell[sourceIndex];
            if (!_spatialWorld.TryGet(instanceId, out SpatialBlock current)
                || !TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination))
                return false;

            Quaternion orientation = Quaternion.Normalize(rotationDelta * current.Geometry.Orientation);
            var geometry = new BlockInstanceGeometry(
                CellToLocal(destination.X, destination.Y, destination.Z),
                current.Geometry.Dimensions,
                orientation);
            if (!staging.TryAdd(current with { Geometry = geometry }))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    /// <summary>Преобразует координату ячейки поворотом вокруг целочисленного pivot.</summary>
    public static bool TryGetRotatedCell(
        (int X, int Y, int Z) source,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns,
        out (int X, int Y, int Z) destination)
    {
        destination = default;
        if (!Enum.IsDefined(axis) || quarterTurns is 0 or < -3 or > 3)
            return false;

        int x = source.X - pivot.X;
        int y = source.Y - pivot.Y;
        int z = source.Z - pivot.Z;
        int turns = (quarterTurns % 4 + 4) % 4;
        for (int i = 0; i < turns; i++)
        {
            (x, y, z) = axis switch
            {
                BlockRotationAxis.X => (x, -z, y),
                BlockRotationAxis.Y => (z, y, -x),
                BlockRotationAxis.Z => (-y, x, z),
                _ => throw new ArgumentOutOfRangeException(nameof(axis)),
            };
        }

        destination = (pivot.X + x, pivot.Y + y, pivot.Z + z);
        return true;
    }

    /// <summary>
    /// Поворачивает группу атомарно. Сохраняет здоровье, пользовательские параметры,
    /// quaternion-ориентацию и локальную геометрию adaptive voxel trees.
    /// </summary>
    public bool TryRotateBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (!CanRotateBlocks(sources, pivot, axis, quarterTurns))
            return false;

        var moves = new List<(
            int SourceX, int SourceY, int SourceZ,
            int DestinationX, int DestinationY, int DestinationZ,
            int SourceIndex, int DestinationIndex,
            Block Block, ParameterSet? Parameters, AdaptiveVoxelBlock? Adaptive,
            bool HadOrientation, Quaternion PreviousOrientation,
            BlockRotationAxis LocalAxis, int LocalTurns)>(sources.Count);

        foreach (var source in sources)
        {
            if (!TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination))
                return false;

            int sourceIndex = Index(source.X, source.Y, source.Z);
            int destinationIndex = Index(destination.X, destination.Y, destination.Z);
            _blockParameters.TryGetValue(sourceIndex, out ParameterSet? parameters);
            _adaptiveBlocks.TryGetValue(sourceIndex, out AdaptiveVoxelBlock? adaptive);
            bool hadOrientation = HasBlockOrientation(parameters);
            Quaternion previousOrientation = ReadBlockOrientation(parameters);
            (BlockRotationAxis localAxis, int localTurns) =
                GetLocalRotation(previousOrientation, axis, quarterTurns);
            moves.Add((
                source.X, source.Y, source.Z,
                destination.X, destination.Y, destination.Z,
                sourceIndex, destinationIndex,
                Grid.GetBlock(source.X, source.Y, source.Z),
                parameters, adaptive, hadOrientation, previousOrientation,
                localAxis, localTurns));
        }

        foreach (var move in moves)
        {
            Grid.RemoveBlock(move.SourceX, move.SourceY, move.SourceZ);
            _blockParameters.Remove(move.SourceIndex);
            _adaptiveBlocks.Remove(move.SourceIndex);
        }

        foreach (var move in moves)
        {
            Grid.SetBlock(move.DestinationX, move.DestinationY, move.DestinationZ, move.Block);
            ParameterSet parameters = move.Parameters ?? new ParameterSet();
            Quaternion delta = Quaternion.CreateFromAxisAngle(
                axis switch
                {
                    BlockRotationAxis.X => Vector3.UnitX,
                    BlockRotationAxis.Y => Vector3.UnitY,
                    BlockRotationAxis.Z => Vector3.UnitZ,
                    _ => throw new ArgumentOutOfRangeException(nameof(axis)),
                },
                quarterTurns * (MathF.PI * 0.5f));
            WriteBlockOrientation(parameters, Quaternion.Normalize(delta * move.PreviousOrientation));
            _blockParameters[move.DestinationIndex] = parameters;

            if (move.Adaptive is not null)
            {
                move.Adaptive.RotateQuarterTurns(move.LocalAxis, move.LocalTurns);
                _adaptiveBlocks[move.DestinationIndex] = move.Adaptive;
            }
        }

        Recalculate();
        if (Stats.DisconnectedCount == 0)
            return true;

        foreach (var move in moves)
        {
            Grid.RemoveBlock(move.DestinationX, move.DestinationY, move.DestinationZ);
            _blockParameters.Remove(move.DestinationIndex);
            _adaptiveBlocks.Remove(move.DestinationIndex);
        }

        foreach (var move in moves)
        {
            Grid.SetBlock(move.SourceX, move.SourceY, move.SourceZ, move.Block);
            if (move.Parameters is not null)
            {
                if (move.HadOrientation)
                    WriteBlockOrientation(move.Parameters, move.PreviousOrientation);
                else
                    RemoveBlockOrientation(move.Parameters);
                _blockParameters[move.SourceIndex] = move.Parameters;
            }
            if (move.Adaptive is not null)
            {
                move.Adaptive.RotateQuarterTurns(move.LocalAxis, -move.LocalTurns);
                _adaptiveBlocks[move.SourceIndex] = move.Adaptive;
            }
        }

        Recalculate();
        return false;
    }

    private const string RotationXParameter = "builder.rotation.x";
    private const string RotationYParameter = "builder.rotation.y";
    private const string RotationZParameter = "builder.rotation.z";
    private const string RotationWParameter = "builder.rotation.w";

    private static bool HasBlockOrientation(ParameterSet? parameters) =>
        parameters is not null
        && parameters.TryGet(RotationXParameter, out var x) && x.Type == ParameterType.Number
        && parameters.TryGet(RotationYParameter, out var y) && y.Type == ParameterType.Number
        && parameters.TryGet(RotationZParameter, out var z) && z.Type == ParameterType.Number
        && parameters.TryGet(RotationWParameter, out var w) && w.Type == ParameterType.Number;

    private static Quaternion ReadBlockOrientation(ParameterSet? parameters)
    {
        if (!HasBlockOrientation(parameters))
            return Quaternion.Identity;

        var value = new Quaternion(
            (float)parameters!.Get(RotationXParameter).AsNumber(),
            (float)parameters.Get(RotationYParameter).AsNumber(),
            (float)parameters.Get(RotationZParameter).AsNumber(),
            (float)parameters.Get(RotationWParameter).AsNumber());
        return !float.IsFinite(value.LengthSquared()) || value.LengthSquared() < 1e-8f
            ? Quaternion.Identity
            : Quaternion.Normalize(value);
    }

    private static void WriteBlockOrientation(ParameterSet parameters, Quaternion orientation)
    {
        orientation = Quaternion.Normalize(orientation);
        parameters.Set(RotationXParameter, ParameterValue.Number(orientation.X));
        parameters.Set(RotationYParameter, ParameterValue.Number(orientation.Y));
        parameters.Set(RotationZParameter, ParameterValue.Number(orientation.Z));
        parameters.Set(RotationWParameter, ParameterValue.Number(orientation.W));
    }

    private static void RemoveBlockOrientation(ParameterSet parameters)
    {
        parameters.Remove(RotationXParameter);
        parameters.Remove(RotationYParameter);
        parameters.Remove(RotationZParameter);
        parameters.Remove(RotationWParameter);
    }

    private static (BlockRotationAxis Axis, int Turns) GetLocalRotation(
        Quaternion currentOrientation,
        BlockRotationAxis worldAxis,
        int worldTurns)
    {
        Vector3 worldDirection = worldAxis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => throw new ArgumentOutOfRangeException(nameof(worldAxis)),
        };
        Vector3 localDirection = Vector3.Transform(worldDirection, Quaternion.Conjugate(currentOrientation));
        if (MathF.Abs(localDirection.X) > 0.9f)
            return (BlockRotationAxis.X, Math.Sign(localDirection.X) * worldTurns);
        if (MathF.Abs(localDirection.Y) > 0.9f)
            return (BlockRotationAxis.Y, Math.Sign(localDirection.Y) * worldTurns);
        if (MathF.Abs(localDirection.Z) > 0.9f)
            return (BlockRotationAxis.Z, Math.Sign(localDirection.Z) * worldTurns);
        throw new InvalidOperationException("Поворот блока больше не соответствует осям строительной сетки.");
    }

    /// <summary>
    /// Replaces this structure's block layout with a validated copy of another structure.
    /// Used when a player leaves the private builder and deploys their ship into gameplay.
    /// Both legacy grid cells and freeform spatial instances are preserved; adaptive damage
    /// trees and per-block editor parameters are copied through their dedicated snapshot paths.
    /// </summary>
    public bool TryReplaceContentsFrom(BlockStructure source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(this, source)
            || Grid.SizeX != source.Grid.SizeX
            || Grid.SizeY != source.Grid.SizeY
            || Grid.SizeZ != source.Grid.SizeZ
            || !ReferenceEquals(Registry, source.Registry)
            || source.IsDestroyed
            || source.Stats.DisconnectedCount != 0)
            return false;

        Block core = source.Grid.GetBlock(source.Core.X, source.Core.Y, source.Core.Z);
        if (core.IsAir || Registry.Find(core.Id)?.IsCore != true)
            return false;

        // Validate the entire source before mutating the destination.
        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
        {
            Block block = source.Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            BlockDefinition? definition = Registry.Find(block.Id);
            if (definition is null || block.Health == 0
                || block.Health > definition.GetMaximumHealth(BlockDimensions.Unit))
                return false;
        }

        // Copy parameter sets so the private builder and live ship never share mutable state.
        var parameterCopies = new Dictionary<int, ParameterSet>(source._blockParameters.Count);
        foreach (var (index, sourceParameters) in source._blockParameters)
        {
            var copy = new ParameterSet();
            foreach (string name in sourceParameters.Names)
                if (sourceParameters.TryGet(name, out ParameterValue value))
                    copy.Set(name, value);
            parameterCopies.Add(index, copy);
        }

        var spatialParameterCopies = new Dictionary<long, ParameterSet>(source._spatialBlockParameters.Count);
        foreach (var (instanceId, sourceParameters) in source._spatialBlockParameters)
        {
            var copy = new ParameterSet();
            foreach (string name in sourceParameters.Names)
                if (sourceParameters.TryGet(name, out ParameterValue value))
                    copy.Set(name, value);
            spatialParameterCopies.Add(instanceId, copy);
        }

        SpatialBlock[] sourceSpatialBlocks = source._spatialWorld.GetAll().ToArray();
        var spatialValidation = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock spatialBlock in sourceSpatialBlocks)
        {
            BlockDefinition? definition = Registry.Find(spatialBlock.Block.Id);
            if (definition is null || spatialBlock.Block.Health == 0
                || spatialBlock.Block.Health > ScaleMaximumHealth(definition, spatialBlock.Geometry, spatialBlock.ShapeOverride)
                || !definition.AllowsSize(spatialBlock.Geometry.Dimensions.Value)
                || !spatialValidation.TryAdd(spatialBlock))
                return false;
        }

        var adaptiveSnapshots = source._adaptiveBlocks
            .ToDictionary(pair => pair.Key, pair => pair.Value.CaptureSnapshot());
        int requiredSubdivisionBudget = adaptiveSnapshots.Values.Sum(snapshot => CountSplitNodes(snapshot.Root));
        if (requiredSubdivisionBudget > SubdivisionBudget.Capacity)
            return false;

        // Validate snapshots before touching the destination's shared pool.
        foreach (var (index, snapshot) in adaptiveSnapshots)
        {
            int x = index % Grid.SizeX;
            int y = index / Grid.SizeX % Grid.SizeY;
            int z = index / (Grid.SizeX * Grid.SizeY);
            BlockDefinition? definition = Registry.Find(source.Grid.GetBlock(x, y, z).Id);
            if (definition is null || definition.Shape != BlockShapeKind.Box)
                return false;

            try
            {
                _ = AdaptiveVoxelBlock.RestoreSnapshot(
                    snapshot,
                    expectedMaterial: new VoxelMaterial(definition.Mass, 1f, definition.MaxHealth));
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        _blockParameters.Clear();
        _spatialBlockParameters.Clear();
        _adaptiveBlocks.Clear();
        _subdivisionBudget = new SubdivisionBudgetPool(SubdivisionBudget.Capacity);
        IsDestroyed = false;

        _spatialWorld.Clear();
        _legacyCellBySpatialId.Clear();
        _legacySpatialIds.Clear();
        Array.Clear(_legacySpatialIdsByCell);
        _connectedSpatialIds.Clear();
        _coreSpatialInstanceId = 0;
        _nextSpatialInstanceId = source._nextSpatialInstanceId;
        foreach (SpatialBlock spatialBlock in sourceSpatialBlocks)
            if (!_spatialWorld.TryAdd(spatialBlock))
                throw new InvalidOperationException("Validated spatial snapshot could not be copied.");
        foreach (var (instanceId, cellIndex) in source._legacyCellBySpatialId)
        {
            _legacySpatialIdsByCell[cellIndex] = instanceId;
            _legacyCellBySpatialId.Add(instanceId, cellIndex);
            _legacySpatialIds.Add(instanceId);
        }
        _coreSpatialInstanceId = source._coreSpatialInstanceId;

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
            Grid.SetBlock(x, y, z, source.Grid.GetBlock(x, y, z));

        foreach (var (index, parameters) in parameterCopies)
            _blockParameters[index] = parameters;
        foreach (var (instanceId, parameters) in spatialParameterCopies)
            _spatialBlockParameters[instanceId] = parameters;

        foreach (var (index, snapshot) in adaptiveSnapshots)
        {
            int x = index % Grid.SizeX;
            int y = index / Grid.SizeX % Grid.SizeY;
            int z = index / (Grid.SizeX * Grid.SizeY);
            BlockDefinition definition = Registry.Find(Grid.GetBlock(x, y, z).Id)!;
            var material = new VoxelMaterial(definition.Mass, 1f, definition.MaxHealth);
            _adaptiveBlocks[index] = AdaptiveVoxelBlock.RestoreSnapshot(snapshot, SubdivisionBudget, material);
        }

        Recalculate();
        return Stats.DisconnectedCount == 0 && !Grid.GetBlock(Core.X, Core.Y, Core.Z).IsAir;
    }

    private static int CountSplitNodes(AdaptiveVoxelNodeSnapshot node)
    {
        if (node.Children is not { Length: > 0 } children)
            return 0;

        int count = 1;
        foreach (AdaptiveVoxelNodeSnapshot child in children)
            count += CountSplitNodes(child);
        return count;
    }

    /// <summary>
    /// Builder hook: subdivides only the selected surviving fragment inside one grid cell.
    /// The operation consumes the same structure-wide reserve as impact-driven subdivision.
    /// </summary>
    public bool TrySubdivideBlockAt(int x, int y, int z, Vector3 normalizedPoint)
    {
        if (!Grid.IsInside(x, y, z) || Grid.GetBlock(x, y, z).IsAir)
            return false;

        int index = Index(x, y, z);
        if (!_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock? adaptive))
        {
            BlockDefinition? definition = Registry.Find(Grid.GetBlock(x, y, z).Id);
            if (definition is null)
                return false;

            adaptive = CreateAdaptiveBlock(definition);
            _adaptiveBlocks[index] = adaptive;
        }

        bool split = adaptive.TrySplitAt(normalizedPoint);
        if (split) _geometryRevision++;
        return split;
    }

    /// <summary>Получает адаптивную геометрию блока для рендера, коллизий и отладки.</summary>
    public bool TryGetAdaptiveBlock(int x, int y, int z, out AdaptiveVoxelBlock adaptiveBlock)
    {
        adaptiveBlock = null!;
        return Grid.IsInside(x, y, z)
            && !Grid.GetBlock(x, y, z).IsAir
            && _adaptiveBlocks.TryGetValue(Index(x, y, z), out adaptiveBlock!);
    }

    /// <summary>Параметры конкретного блока, если они были заданы.</summary>
    public bool TryGetBlockParameters(int x, int y, int z, out ParameterSet parameters)
    {
        parameters = null!;
        return Grid.IsInside(x, y, z) && _blockParameters.TryGetValue(Index(x, y, z), out parameters!);
    }

    /// <summary>
    /// Параметры конкретного блока; создаются при первом обращении. Так любому блоку можно позже добавить свойства
    /// (температура, владелец, настройки), не меняя структуру блока. Для пустой ячейки возвращает false.
    /// </summary>
    public bool TryGetOrCreateBlockParameters(int x, int y, int z, out ParameterSet parameters)
    {
        parameters = null!;
        if (!Grid.IsInside(x, y, z) || Grid.GetBlock(x, y, z).IsAir)
            return false;

        int index = Index(x, y, z);
        if (!_blockParameters.TryGetValue(index, out parameters!))
        {
            parameters = new ParameterSet();
            _blockParameters[index] = parameters;
        }

        return true;
    }
    
    public bool SetBlockParameter(int x, int y, int z, string name, ParameterValue value)
    {
        if (!TryGetOrCreateBlockParameters(x, y, z, out ParameterSet parameters))
            return false;
        parameters.Set(name, value);
        _geometryRevision++;
        return true;
    }

    /// <summary>Получает параметры установленного экземпляра по стабильному InstanceId.</summary>
    public bool TryGetSpatialBlockParameters(long instanceId, out ParameterSet parameters)
    {
        parameters = null!;
        if (TryGetLegacyCell(instanceId, out var cell))
            return TryGetBlockParameters(cell.X, cell.Y, cell.Z, out parameters);

        return _spatialWorld.TryGet(instanceId, out _)
            && _spatialBlockParameters.TryGetValue(instanceId, out parameters!);
    }

    /// <summary>Читает параметр установленного legacy или свободного OBB-экземпляра.</summary>
    public bool TryGetSpatialBlockParameter(long instanceId, string name, out ParameterValue value)
    {
        value = default;
        return TryGetSpatialBlockParameters(instanceId, out ParameterSet parameters)
            && parameters.TryGet(name, out value);
    }

    /// <summary>
    /// Задаёт параметр конкретного экземпляра. Legacy-блоки используют уже существующее
    /// хранилище по grid cell; свободные OBB-блоки — хранилище по InstanceId.
    /// </summary>
    public bool SetSpatialBlockParameter(long instanceId, string name, ParameterValue value)
    {
        if (TryGetLegacyCell(instanceId, out var cell))
            return SetBlockParameter(cell.X, cell.Y, cell.Z, name, value);

        if (!_spatialWorld.TryGet(instanceId, out _)
            || _legacySpatialIds.Contains(instanceId))
        {
            return false;
        }

        if (!_spatialBlockParameters.TryGetValue(instanceId, out ParameterSet? parameters))
        {
            parameters = new ParameterSet();
            _spatialBlockParameters.Add(instanceId, parameters);
        }

        parameters.Set(name, value);
        _geometryRevision++;
        return true;
    }

    public bool TryRestoreAdaptiveBlock(int x, int y, int z, AdaptiveVoxelBlockSnapshot snapshot)
    {
        if (!Grid.IsInside(x, y, z) || Grid.GetBlock(x, y, z).IsAir || snapshot.Size != Vector3.One)
            return false;
        int index = Index(x, y, z);
        if (_adaptiveBlocks.ContainsKey(index))
            return false;

        BlockDefinition? definition = Registry.Find(Grid.GetBlock(x, y, z).Id);
        if (definition is null || definition.Shape != BlockShapeKind.Box)
            return false;
        var material = new VoxelMaterial(definition.Mass, 1f, definition.MaxHealth);
        AdaptiveVoxelBlock restored = AdaptiveVoxelBlock.RestoreSnapshot(snapshot, SubdivisionBudget, material);
        _adaptiveBlocks[index] = restored;
        _geometryRevision++;
        return true;
    }

    public bool Raycast(Vector3 worldOrigin, Vector3 worldDirection, float reach, out BlockRaycastHit hit)
    {
        hit = default;
        if (!float.IsFinite(reach) || reach < 0f
            || !ToGridRay(worldOrigin, worldDirection, out Vector3 origin, out Vector3 direction))
            return false;

        Vector3 gridCenter = new(Grid.SizeX * 0.5f, Grid.SizeY * 0.5f, Grid.SizeZ * 0.5f);
        Vector3 structureOrigin = origin - gridCenter;
        float travelled = 0f;
        const float advanceEpsilon = 1e-4f;
        while (travelled <= reach)
        {
            Vector3 rayOrigin = origin + direction * travelled;
            float remaining = reach - travelled;
            if (!Grid.Raycast(rayOrigin, direction, remaining, out BlockRaycastHit cellHit))
                return false;

            int index = Index(cellHit.X, cellHit.Y, cellHit.Z);
            if (!_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock? adaptive))
            {
                // Grid.Raycast находит ячейку как полный unit-box. Проверяем точную convex-форму
                // прототипа: луч может пройти через пустую часть bounding cube клина.
                long spatialId = _legacySpatialIdsByCell[index];
                if (spatialId != 0
                    && _spatialWorld.TryGet(spatialId, out SpatialBlock spatial)
                    && _spatialWorld.ResolveShape(spatial).TryRaycast(
                        spatial.Geometry, structureOrigin, direction, reach,
                        out float shapeDistance, out Vector3 shapeNormal)
                    && shapeDistance >= travelled - RayHitPointTolerance
                    && shapeDistance <= reach)
                {
                    hit = new BlockRaycastHit(
                        cellHit.X,
                        cellHit.Y,
                        cellHit.Z,
                        origin + direction * shapeDistance,
                        shapeNormal,
                        shapeDistance,
                        cellHit.Block);
                    return true;
                }

                float shapeCellExit = CellExitDistance(rayOrigin, direction, cellHit.X, cellHit.Y, cellHit.Z);
                if (!float.IsFinite(shapeCellExit) || shapeCellExit < 0f)
                    return false;
                travelled += MathF.Max(cellHit.Distance, shapeCellExit) + advanceEpsilon;
                continue;
            }

            // Adaptive voxel tree пока остаётся собственной точной геометрией для Box-прототипов.
            Vector3 blockOrigin = rayOrigin - new Vector3(cellHit.X, cellHit.Y, cellHit.Z);
            if (AdaptiveVoxelRaycast.TryRaycast(
                adaptive, blockOrigin, direction, remaining,
                out _, out Vector3 localNormal, out float localDistance))
            {
                float totalDistance = travelled + localDistance;
                hit = new BlockRaycastHit(
                    cellHit.X, cellHit.Y, cellHit.Z,
                    origin + direction * totalDistance,
                    localNormal, totalDistance, cellHit.Block);
                return true;
            }

            float exitDistance = CellExitDistance(rayOrigin, direction, cellHit.X, cellHit.Y, cellHit.Z);
            if (!float.IsFinite(exitDistance) || exitDistance < 0f)
                return false;
            travelled += MathF.Max(cellHit.Distance, exitDistance) + advanceEpsilon;
        }

        return false;
    }

    private static float CellExitDistance(Vector3 origin, Vector3 direction, int x, int y, int z)
    {
        float exitX = direction.X > 1e-8f ? (x + 1f - origin.X) / direction.X : direction.X < -1e-8f ? (x - origin.X) / direction.X : float.PositiveInfinity;
        float exitY = direction.Y > 1e-8f ? (y + 1f - origin.Y) / direction.Y : direction.Y < -1e-8f ? (y - origin.Y) / direction.Y : float.PositiveInfinity;
        float exitZ = direction.Z > 1e-8f ? (z + 1f - origin.Z) / direction.Z : direction.Z < -1e-8f ? (z - origin.Z) / direction.Z : float.PositiveInfinity;
        return MathF.Min(exitX, MathF.Min(exitY, exitZ));
    }

    /// <summary>Ставит блок на грань существующего блока, на которую смотрит луч. Блок получает полное здоровье.</summary>
    public bool TryPlace(Vector3 worldOrigin, Vector3 worldDirection, float reach, ushort blockId,
        out (int X, int Y, int Z) placed)
    {
        placed = default;
        var definition = Registry.Find(blockId);
        if (IsDestroyed
            || definition is null
            || !definition.Buildable
            || !ToGridRay(worldOrigin, worldDirection, out var origin, out var direction)
            || !Sandbox.TryPlace(
                origin,
                direction,
                reach,
                new Block(blockId, definition.GetMaximumHealth(BlockDimensions.Unit)),
                out placed))
            return false;

        // Adaptive tree is allocated lazily on the first localized hit or builder subdivision.
        Recalculate();
        return true;
    }

    /// <summary>Снимает блок под лучом (режим стройки). Блок-ядро снять нельзя.</summary>
    public bool TryRemove(Vector3 worldOrigin, Vector3 worldDirection, float reach, out BlockRaycastHit removed)
    {
        if (!Raycast(worldOrigin, worldDirection, reach, out removed))
            return false;

        if (Registry.Find(removed.Block.Id)?.IsCore == true)
            return false;

        return RemoveBlocks([(removed.X, removed.Y, removed.Z)], notifyDestroyed: false) > 0;
    }

    /// <summary>
    /// Наносит блоку урон. Если здоровье заканчивается, блок исчезает. Уничтожение мостика
    /// делает всю структуру разрушенной.
    /// </summary>
    public DamageOutcome DamageBlock(int x, int y, int z, int amount) =>
        DamageBlock(x, y, z, new Vector3(0.5f), amount);

    /// <summary>
    /// Applies damage at a normalized point inside a block. Only the struck adaptive fragment is affected.
    /// The integer health field remains a compact compatibility summary for existing gameplay/UI code.
    /// </summary>
    public DamageOutcome DamageBlock(int x, int y, int z, Vector3 normalizedHitPoint, float amount)
    {
        if (!float.IsFinite(amount) || amount <= 0f || !Grid.IsInside(x, y, z))
            return DamageOutcome.None;

        int index = Index(x, y, z);
        Block block = Grid.GetBlock(x, y, z);
        if (block.IsAir)
            return DamageOutcome.None;

        BlockDefinition? blockDefinition = Registry.Find(block.Id);
        if (blockDefinition is null)
            return DamageOutcome.None;

        // Adaptive subdivision still models an axis-aligned box. Until the voxel tree supports
        // clipping against arbitrary convex shapes, non-box prototypes use scalar integrity damage
        // and never create fragments in the empty part of their OBB envelope.
        if (blockDefinition.Shape != BlockShapeKind.Box)
        {
            if (!blockDefinition.ShapeGeometry.ContainsNormalizedPoint(
                    normalizedHitPoint - new Vector3(0.5f)))
                return DamageOutcome.None;

            if (amount >= block.Health)
            {
                Grid.RemoveBlock(x, y, z);
                _adaptiveBlocks.Remove(index);
                _blockParameters.Remove(index);
                bool wasCore = (x, y, z) == Core;
                if (wasCore)
                    IsDestroyed = true;
                Recalculate();
                BlockDestroyed?.Invoke(new BlockDestroyedInfo(x, y, z, block, wasCore));
                return DamageOutcome.Destroyed;
            }

            ushort remainingHealth = (ushort)Math.Clamp(
                Math.Ceiling(block.Health - amount),
                1d,
                blockDefinition.GetMaximumHealth(BlockDimensions.Unit));
            Grid.SetBlock(x, y, z, block.WithHealth(remainingHealth));
            Recalculate();
            return DamageOutcome.Damaged;
        }

        if (!_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock? adaptive))
        {
            adaptive = CreateAdaptiveBlock(blockDefinition);
            _adaptiveBlocks[index] = adaptive;
        }

        if (!adaptive.ContainsMaterial(normalizedHitPoint))
            return DamageOutcome.None;

        VoxelDamageResult result = adaptive.ApplyDamage(normalizedHitPoint, amount);
        if (result.EffectiveDamage <= 0f)
            return DamageOutcome.None;

        if (result.IsDestroyed)
        {
            Grid.RemoveBlock(x, y, z);
            _adaptiveBlocks.Remove(index);
            _blockParameters.Remove(index);

            bool wasCore = (x, y, z) == Core;
            if (wasCore)
                IsDestroyed = true;

            Recalculate();
            BlockDestroyed?.Invoke(new BlockDestroyedInfo(x, y, z, block, wasCore));
            return DamageOutcome.Destroyed;
        }

        BlockDefinition definitionAfterDamage = Registry.Find(block.Id)!;
        ushort health = (ushort)Math.Clamp(
            Math.Ceiling(result.RemainingIntegrity), 1d, definitionAfterDamage.MaxHealth);
        Grid.SetBlock(x, y, z, block.WithHealth(health));
        Recalculate();
        return DamageOutcome.Damaged;
    }

    /// <summary>Raycast damage entry point. The hit point is converted from grid coordinates to block-local [0,1].</summary>
    public DamageOutcome DamageBlockFromRay(Vector3 worldOrigin, Vector3 worldDirection, float reach, float amount,
        out BlockRaycastHit hit)
    {
        if (!Raycast(worldOrigin, worldDirection, reach, out hit))
            return DamageOutcome.None;

        Vector3 localPoint = hit.Point - new Vector3(hit.X, hit.Y, hit.Z);
        if (!TryClampRayHitPoint(localPoint, out Vector3 normalizedHitPoint))
            return DamageOutcome.None;

        return DamageBlock(hit.X, hit.Y, hit.Z, normalizedHitPoint, amount);
    }

    /// <summary>
    /// Наносит обычный сетевой урон прочности блока без адаптивного voxel-дробления.
    /// Используется для первой multiplayer-альфы: BlockState.Health уже входит в remote snapshots
    /// и deltas. Полное состояние adaptive voxel tree будет добавлено в сетевой протокол отдельно.
    /// </summary>
    public DamageOutcome DamageBlockFromRayScalar(
        Vector3 worldOrigin,
        Vector3 worldDirection,
        float reach,
        float amount,
        out BlockRaycastHit hit)
    {
        hit = default;
        if (!float.IsFinite(amount) || amount <= 0f
            || !Raycast(worldOrigin, worldDirection, reach, out hit))
        {
            return DamageOutcome.None;
        }

        Vector3 localPoint = hit.Point - new Vector3(hit.X, hit.Y, hit.Z);
        if (!TryClampRayHitPoint(localPoint, out Vector3 normalizedHitPoint))
            return DamageOutcome.None;

        Block block = Grid.GetBlock(hit.X, hit.Y, hit.Z);
        if (block.IsAir)
            return DamageOutcome.None;

        BlockDefinition? definition = Registry.Find(block.Id);
        if (definition is null)
            return DamageOutcome.None;

        if (definition.Shape != BlockShapeKind.Box
            && !definition.ShapeGeometry.ContainsNormalizedPoint(normalizedHitPoint - new Vector3(0.5f)))
        {
            return DamageOutcome.None;
        }

        int index = Index(hit.X, hit.Y, hit.Z);
        // Если блок ранее имел локальное adaptive-состояние, сетевой scalar hit не может
        // частично синхронизировать его фрагменты. Для этого alpha-пути источником истины
        // становится компактное целочисленное здоровье блока.
        _adaptiveBlocks.Remove(index);

        if (amount >= block.Health)
        {
            if (!Grid.RemoveBlock(hit.X, hit.Y, hit.Z))
                return DamageOutcome.None;

            _blockParameters.Remove(index);
            bool wasCore = (hit.X, hit.Y, hit.Z) == Core;
            if (wasCore)
                IsDestroyed = true;

            Recalculate();
            BlockDestroyed?.Invoke(new BlockDestroyedInfo(hit.X, hit.Y, hit.Z, block, wasCore));
            return DamageOutcome.Destroyed;
        }

        ushort remainingHealth = (ushort)Math.Clamp(
            Math.Ceiling(block.Health - amount),
            1d,
            definition.GetMaximumHealth(BlockDimensions.Unit));
        if (!Grid.SetBlock(hit.X, hit.Y, hit.Z, block.WithHealth(remainingHealth)))
            return DamageOutcome.None;

        Recalculate();
        return DamageOutcome.Damaged;
    }

    /// <summary>
    /// Converts a DDA hit into block-local coordinates. Only small floating-point boundary drift
    /// is clamped; a point materially outside the hit cell is treated as a miss.
    /// </summary>
    private static bool TryClampRayHitPoint(Vector3 point, out Vector3 normalizedPoint)
    {
        normalizedPoint = default;
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)
            || point.X < -RayHitPointTolerance || point.X > 1f + RayHitPointTolerance
            || point.Y < -RayHitPointTolerance || point.Y > 1f + RayHitPointTolerance
            || point.Z < -RayHitPointTolerance || point.Z > 1f + RayHitPointTolerance)
            return false;

        normalizedPoint = Vector3.Clamp(point, Vector3.Zero, Vector3.One);
        return true;
    }

    /// <summary>Удаляет несколько блоков за один пересчёт связности.</summary>
    public int RemoveBlocks(IReadOnlyList<(int X, int Y, int Z)> positions, bool notifyDestroyed = true)
    {
        ArgumentNullException.ThrowIfNull(positions);

        var removedBlocks = new List<BlockDestroyedInfo>(positions.Count);
        foreach (var (x, y, z) in positions)
        {
            if (!Grid.IsInside(x, y, z))
                continue;

            var block = Grid.GetBlock(x, y, z);
            if (block.IsAir || !Grid.RemoveBlock(x, y, z))
                continue;

            int index = Index(x, y, z);
            _blockParameters.Remove(index);
            _adaptiveBlocks.Remove(index);
            bool wasCore = (x, y, z) == Core;
            if (wasCore)
                IsDestroyed = true;

            removedBlocks.Add(new BlockDestroyedInfo(x, y, z, block, wasCore));
        }

        if (removedBlocks.Count == 0)
            return 0;

        Recalculate();
        if (notifyDestroyed)
        {
            foreach (var info in removedBlocks)
                BlockDestroyed?.Invoke(info);
        }

        return removedBlocks.Count;
    }

    /// <summary>Пересчитывает сводку после прямых изменений сетки.</summary>
    public void Refresh() => Recalculate();

    private AdaptiveVoxelBlock CreateAdaptiveBlock(BlockDefinition definition) =>
        new(
            Vector3.One,
            new VoxelMaterial(
                Density: definition.Mass,
                Hardness: 1f,
                IntegrityPerUnitVolume: definition.MaxHealth),
            minimumFragmentSize: _minimumFragmentSize,
            sharedSubdivisionBudgetPool: SubdivisionBudget);

    private int Index(int x, int y, int z) => x + Grid.SizeX * (y + Grid.SizeY * z);

    private bool TryToStructureRay(Vector3 worldOrigin, Vector3 worldDirection, out Vector3 origin, out Vector3 direction)
    {
        origin = default;
        direction = default;
        if (!Matrix4x4.Invert(WorldMatrix, out Matrix4x4 inverse))
            return false;

        origin = Vector3.Transform(worldOrigin, inverse);
        direction = Vector3.TransformNormal(worldDirection, inverse);
        if (!float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < 1e-12f)
            return false;

        direction = Vector3.Normalize(direction);
        return true;
    }

    private bool ToGridRay(Vector3 worldOrigin, Vector3 worldDirection, out Vector3 origin, out Vector3 direction)
    {
        if (!TryToStructureRay(worldOrigin, worldDirection, out origin, out direction))
            return false;

        var gridCenter = new Vector3(Grid.SizeX * 0.5f, Grid.SizeY * 0.5f, Grid.SizeZ * 0.5f);
        origin += gridCenter;
        return true;
    }

    /// <summary>
    /// Синхронизирует legacy-ячейки с spatial-моделью, затем пересчитывает физическую связность,
    /// массу, центр масс и здоровье всей конструкции.
    /// </summary>
    private void Recalculate()
    {
        _geometryRevision++;
        SynchronizeLegacyGrid();
        Array.Clear(_connected);
        _connectedSpatialIds.Clear();

        if (_coreSpatialInstanceId != 0)
            _connectedSpatialIds.UnionWith(FindConnectedSpatialInstances(_spatialWorld, _coreSpatialInstanceId));

        foreach (var (instanceId, cellIndex) in _legacyCellBySpatialId)
            if (_connectedSpatialIds.Contains(instanceId))
                _connected[cellIndex] = true;

        long health = 0;
        long maxHealth = 0;
        double totalMass = 0d;
        double totalVolume = 0d;
        double weightedX = 0d, weightedY = 0d, weightedZ = 0d;
        var massContributors = new List<(
            double Mass,
            Vector3 Center,
            StructureInertiaTensor Inertia)>(_spatialWorld.Count);

        Vector3 boundsMin = new(float.PositiveInfinity);
        Vector3 boundsMax = new(float.NegativeInfinity);
        bool hasBounds = false;

        void IncludeBounds(Vector3 min, Vector3 max)
        {
            boundsMin = hasBounds ? Vector3.Min(boundsMin, min) : min;
            boundsMax = hasBounds ? Vector3.Max(boundsMax, max) : max;
            hasBounds = true;
        }

        foreach (SpatialBlock spatialBlock in _spatialWorld.GetAll())
        {
            BlockDefinition? definition = Registry.Find(spatialBlock.Block.Id);
            if (definition is null)
                continue;

            BlockInstanceGeometry geometry = spatialBlock.Geometry;
            ConvexShapeMassProperties shapeProperties =
                _spatialWorld.ResolveShape(spatialBlock).CalculateMassProperties(geometry.Dimensions, definition.Mass);
            double volume = shapeProperties.Volume;
            double mass = shapeProperties.Mass;
            Vector3 localCenter = geometry.Center
                + Vector3.Transform(shapeProperties.CenterOffset, geometry.Orientation);
            StructureInertiaTensor localInertia = new StructureInertiaTensor(
                shapeProperties.Ixx,
                shapeProperties.Iyy,
                shapeProperties.Izz,
                shapeProperties.Ixy,
                shapeProperties.Ixz,
                shapeProperties.Iyz).Rotated(geometry.Orientation);

            if (_legacyCellBySpatialId.TryGetValue(spatialBlock.InstanceId, out int cellIndex)
                && _adaptiveBlocks.TryGetValue(cellIndex, out AdaptiveVoxelBlock? adaptive))
            {
                AdaptiveVoxelMassProperties adaptiveProperties = adaptive.CalculateMassProperties();
                mass = adaptiveProperties.Mass;
                volume = adaptive.RemainingVolume;
                localCenter += Vector3.Transform(
                    adaptiveProperties.CenterOfMass - adaptive.Size * 0.5f,
                    geometry.Orientation);
                localInertia = adaptiveProperties.InertiaTensor.Rotated(geometry.Orientation);

                // Ограничивающий AABB строится только по сохранившимся voxel-листьям,
                // а не по исходному целому габариту уже повреждённого блока.
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 localPoint = new(
                        (corner & 1) == 0 ? adaptiveProperties.BoundsMin.X : adaptiveProperties.BoundsMax.X,
                        (corner & 2) == 0 ? adaptiveProperties.BoundsMin.Y : adaptiveProperties.BoundsMax.Y,
                        (corner & 4) == 0 ? adaptiveProperties.BoundsMin.Z : adaptiveProperties.BoundsMax.Z);
                    localPoint -= adaptive.Size * 0.5f;
                    Vector3 worldPoint = geometry.Center
                        + Vector3.Transform(localPoint, geometry.Orientation);
                    IncludeBounds(worldPoint, worldPoint);
                }
            }
            else
            {
                (Vector3 min, Vector3 max) = _spatialWorld.ResolveShape(spatialBlock).GetAxisAlignedBounds(geometry);
                IncludeBounds(min, max);
            }

            totalVolume += volume;
            if (mass > 0d)
            {
                totalMass += mass;
                weightedX += localCenter.X * mass;
                weightedY += localCenter.Y * mass;
                weightedZ += localCenter.Z * mass;
                massContributors.Add((mass, localCenter, localInertia));
            }

            health += spatialBlock.Block.Health;
            maxHealth += ScaleMaximumHealth(definition, geometry, spatialBlock.ShapeOverride);
        }

        int blockCount = _spatialWorld.Count;
        int disconnectedCount = Math.Max(0, blockCount - _connectedSpatialIds.Count);
        Vector3 centerOfMass = totalMass > 0d
            ? new Vector3(
                (float)(weightedX / totalMass),
                (float)(weightedY / totalMass),
                (float)(weightedZ / totalMass))
            : Vector3.Zero;

        StructureInertiaTensor inertiaTensor = StructureInertiaTensor.Zero;
        foreach (var contributor in massContributors)
        {
            inertiaTensor += contributor.Inertia.AddParallelAxis(
                contributor.Mass,
                contributor.Center - centerOfMass);
        }

        if (!hasBounds)
        {
            boundsMin = Vector3.Zero;
            boundsMax = Vector3.Zero;
        }

        Stats = new StructureStats(
            blockCount,
            disconnectedCount,
            (float)totalMass,
            centerOfMass,
            (int)Math.Clamp(health, 0L, int.MaxValue),
            (int)Math.Clamp(maxHealth, 0L, int.MaxValue),
            (float)totalVolume,
            boundsMin,
            boundsMax,
            inertiaTensor);
    }

    private void SynchronizeLegacyGrid()
    {
        // First remove stale mappings. This is deliberately a separate pass so grid moves do not
        // collide with their old spatial entries when a destination index is visited first.
        for (int index = 0; index < _legacySpatialIdsByCell.Length; index++)
        {
            long instanceId = _legacySpatialIdsByCell[index];
            if (instanceId == 0)
                continue;

            int x = index % Grid.SizeX;
            int y = index / Grid.SizeX % Grid.SizeY;
            int z = index / (Grid.SizeX * Grid.SizeY);
            if (!Grid.GetBlock(x, y, z).IsAir)
                continue;

            _spatialWorld.TryRemove(instanceId, out _);
            _legacyCellBySpatialId.Remove(instanceId);
            _legacySpatialIds.Remove(instanceId);
            _legacySpatialIdsByCell[index] = 0;
            if (_coreSpatialInstanceId == instanceId)
                _coreSpatialInstanceId = 0;
        }

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
        {
            Block block = Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            int index = Index(x, y, z);
            Quaternion orientation = _blockParameters.TryGetValue(index, out ParameterSet? parameters)
                ? ReadBlockOrientation(parameters)
                : Quaternion.Identity;
            var geometry = new BlockInstanceGeometry(CellToLocal(x, y, z), BlockDimensions.Unit, orientation);
            long instanceId = _legacySpatialIdsByCell[index];

            if (instanceId == 0)
            {
                instanceId = NextSpatialInstanceId();
                if (!_spatialWorld.TryAdd(new SpatialBlock(instanceId, block, geometry)))
                    throw new InvalidOperationException(
                        $"Legacy block at ({x},{y},{z}) overlaps an existing spatial block.");
                _legacySpatialIdsByCell[index] = instanceId;
                _legacyCellBySpatialId.Add(instanceId, index);
                _legacySpatialIds.Add(instanceId);
            }
            else if (!_spatialWorld.TryGet(instanceId, out _))
            {
                // Undo/Redo can restore the legacy InstanceId after its promoted OBB was
                // removed from spatial storage. Recreate that exact ID rather than allocating
                // a new one, so selection and references remain stable across history.
                if (!_spatialWorld.TryAdd(new SpatialBlock(instanceId, block, geometry)))
                    throw new InvalidOperationException(
                        $"Could not restore legacy block {instanceId} at ({x},{y},{z}) without overlap.");
                _legacyCellBySpatialId[instanceId] = index;
                _legacySpatialIds.Add(instanceId);
                _nextSpatialInstanceId = Math.Max(_nextSpatialInstanceId, instanceId);
            }
            else
            {
                if (!_spatialWorld.TryUpdateGeometry(instanceId, geometry)
                    || !_spatialWorld.TrySetBlock(instanceId, block))
                    throw new InvalidOperationException(
                        $"Could not synchronize legacy block at ({x},{y},{z}) with spatial storage.");
                _legacyCellBySpatialId[instanceId] = index;
                _legacySpatialIds.Add(instanceId);
            }

            if ((x, y, z) == Core && Registry.Find(block.Id)?.IsCore == true)
                _coreSpatialInstanceId = instanceId;
        }
    }

    private long NextSpatialInstanceId()
    {
        if (_nextSpatialInstanceId == long.MaxValue)
            throw new InvalidOperationException("Spatial instance ID space exhausted.");
        return ++_nextSpatialInstanceId;
    }

    private bool IsGeometryFree(
        ushort blockId,
        BlockInstanceGeometry geometry,
        long ignoredSpatialId = 0)
    {
        IReadOnlySet<long>? excluded = ignoredSpatialId > 0
            ? new HashSet<long> { ignoredSpatialId }
            : null;
        return _spatialWorld.QueryIntersecting(blockId, geometry, excluded).Count == 0;
    }

    private bool IsGeometryFree(
        ushort blockId,
        BlockInstanceGeometry geometry,
        IReadOnlySet<long> ignoredSpatialIds) =>
        _spatialWorld.QueryIntersecting(blockId, geometry, ignoredSpatialIds).Count == 0;

    private bool TryBuildSpatialTransform(
        IReadOnlyList<long> instanceIds,
        Func<SpatialBlock, BlockInstanceGeometry> transform,
        Vector3 validationVector,
        out SpatialBlock[] replacements)
    {
        replacements = [];
        if (instanceIds is null || instanceIds.Count == 0
            || instanceIds.Count > MaximumBatchPlacementCount
            || !IsFiniteVector(validationVector))
            return false;

        var selected = new HashSet<long>();
        foreach (long instanceId in instanceIds)
        {
            if (instanceId <= 0 || !selected.Add(instanceId)
                || instanceId == _coreSpatialInstanceId
                || !_spatialWorld.TryGet(instanceId, out _))
                return false;
        }

        try
        {
            replacements = _spatialWorld.GetAll()
                .Where(block => !_legacySpatialIds.Contains(block.InstanceId) || selected.Contains(block.InstanceId))
                .Select(block => selected.Contains(block.InstanceId)
                    ? block with { Geometry = transform(block) }
                    : block)
                .ToArray();
        }
        catch (ArgumentOutOfRangeException)
        {
            replacements = [];
            return false;
        }

        return replacements.Length > 0
            && replacements.All(block => block.Geometry.IsValid);
    }

    private bool TryBuildSpatialRotation(
        IReadOnlyList<long> instanceIds,
        Vector3 pivot,
        BlockRotationAxis axis,
        int quarterTurns,
        out SpatialBlock[] replacements)
    {
        replacements = [];
        if (quarterTurns is < -3 or > 3 or 0)
            return false;

        return TryBuildSpatialRotation(
            instanceIds, pivot, axis, quarterTurns * (MathF.PI / 2f), out replacements);
    }

    private bool TryBuildSpatialRotation(
        IReadOnlyList<long> instanceIds,
        Vector3 pivot,
        BlockRotationAxis axis,
        float angleRadians,
        out SpatialBlock[] replacements)
    {
        replacements = [];
        if (!IsFiniteVector(pivot) || !Enum.IsDefined(axis)
            || !float.IsFinite(angleRadians)
            || MathF.Abs(angleRadians) < 1e-5f
            || MathF.Abs(angleRadians) >= MathF.Tau)
            return false;

        Vector3 axisVector = axis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => Vector3.Zero
        };
        Quaternion rotation = Quaternion.CreateFromAxisAngle(axisVector, angleRadians);
        return TryBuildSpatialTransform(
            instanceIds,
            block => new BlockInstanceGeometry(
                pivot + Vector3.Transform(block.Geometry.Center - pivot, rotation),
                block.Geometry.Dimensions,
                Quaternion.Normalize(rotation * block.Geometry.Orientation)),
            pivot,
            out replacements);
    }

    private bool CanReplaceSpatialGeometry(IReadOnlyList<SpatialBlock> replacements)
    {
        SynchronizeLegacyGrid();
        if (_coreSpatialInstanceId == 0 || replacements.Count > MaximumSpatialBlockCount)
            return false;

        var replacementIds = new HashSet<long>();
        foreach (SpatialBlock replacement in replacements)
            if (!replacementIds.Add(replacement.InstanceId))
                return false;
        int untouchedCount = _spatialWorld.Count - replacementIds.Count;
        if (replacements.Count > MaximumSpatialBlockCount - untouchedCount)
            return false;

        var staging = new SpatialBlockWorld(_spatialWorld.CellSize, _spatialWorld.MaximumCellsPerBlock, _spatialWorld.ShapeResolver);
        foreach (SpatialBlock existing in _spatialWorld.Enumerate())
        {
            if (!replacementIds.Contains(existing.InstanceId)
                && !staging.TryAdd(existing, rejectOverlaps: false))
                return false;
        }

        foreach (SpatialBlock replacement in replacements)
        {
            BlockDefinition? definition = Registry.Find(replacement.Block.Id);
            if (definition is null || definition.IsCore
                || !replacement.Geometry.IsValid
                || !definition.AllowsSize(replacement.Geometry.Dimensions.Value)
                || replacement.Block.Health == 0
                || replacement.Block.Health > ScaleMaximumHealth(definition, replacement.Geometry, replacement.ShapeOverride)
                || !staging.TryAdd(replacement))
                return false;
        }

        return FindConnectedSpatialInstances(staging, _coreSpatialInstanceId).Count == staging.Count;
    }

    private static bool IsFiniteVector(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static HashSet<long> FindConnectedSpatialInstances(SpatialBlockWorld world, long coreInstanceId)
    {
        var connected = new HashSet<long>();
        if (coreInstanceId == 0 || !world.TryGet(coreInstanceId, out SpatialBlock core))
            return connected;

        var pending = new Queue<SpatialBlock>();
        pending.Enqueue(core);
        connected.Add(coreInstanceId);

        while (pending.Count > 0)
        {
            SpatialBlock current = pending.Dequeue();
            foreach (SpatialBlock candidate in world.QueryNearby(current.Geometry, SpatialContactTolerance))
            {
                if (connected.Contains(candidate.InstanceId)
                    || !world.TouchesFace(current, candidate, SpatialContactTolerance))
                    continue;

                connected.Add(candidate.InstanceId);
                pending.Enqueue(candidate);
            }
        }

        return connected;
    }

    private static ushort ScaleMaximumHealth(
        BlockDefinition definition,
        BlockInstanceGeometry geometry,
        BlockShapeKind? shapeOverride = null) =>
        definition.GetMaximumHealth(geometry.Dimensions, shapeOverride);

}
