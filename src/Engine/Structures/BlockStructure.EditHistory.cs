using Engine.Parameters;
using Engine.World;

namespace Engine.Structures;

/// <summary>
/// История успешных строительных транзакций. Снимки описывают структуру, а не симуляцию:
/// боевой урон и другие runtime-изменения не записываются как действия редактора.
/// </summary>
public partial class BlockStructure
{
    private const int MaximumBuilderHistoryDepth = 100;
    private readonly object _builderHistoryLock = new();
    private readonly Stack<BuilderEditSnapshot> _builderUndo = new();
    private readonly Stack<BuilderEditSnapshot> _builderRedo = new();

    public bool CanUndoBuilderEdit
    {
        get { lock (_builderHistoryLock) return _builderUndo.Count > 0; }
    }

    public bool CanRedoBuilderEdit
    {
        get { lock (_builderHistoryLock) return _builderRedo.Count > 0; }
    }

    /// <summary>
    /// Выполняет одну строительную операцию и записывает предыдущее состояние только при успехе.
    /// Операция должна быть атомарной и выполняться в потоке симуляции либо под серверной блокировкой.
    /// </summary>
    public bool TryExecuteBuilderEdit(Func<bool> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_builderHistoryLock)
        {
            BuilderEditSnapshot before = CaptureBuilderEditSnapshot();
            long revisionBefore = _geometryRevision;
            if (!operation())
            {
                if (_geometryRevision != revisionBefore
                    && !TryApplyBuilderEditSnapshot(before))
                    throw new InvalidOperationException("Не удалось откатить неуспешную строительную транзакцию.");
                return false;
            }

            if (Stats.DisconnectedCount != 0 || IsDestroyed)
            {
                if (!TryApplyBuilderEditSnapshot(before))
                    throw new InvalidOperationException("Не удалось откатить строительную транзакцию с нарушенной связностью.");
                return false;
            }

            _builderUndo.Push(before);
            TrimHistory(_builderUndo);
            _builderRedo.Clear();
            return true;
        }
    }

    public bool UndoBuilderEdit()
    {
        lock (_builderHistoryLock)
        {
            if (_builderUndo.Count == 0)
                return false;
            BuilderEditSnapshot previous = _builderUndo.Pop();

            BuilderEditSnapshot current = CaptureBuilderEditSnapshot();
            if (!TryApplyBuilderEditSnapshot(previous))
            {
                _builderUndo.Push(previous);
                return false;
            }

            _builderRedo.Push(current);
            TrimHistory(_builderRedo);
            return true;
        }
    }

    public bool RedoBuilderEdit()
    {
        lock (_builderHistoryLock)
        {
            if (_builderRedo.Count == 0)
                return false;
            BuilderEditSnapshot next = _builderRedo.Pop();

            BuilderEditSnapshot current = CaptureBuilderEditSnapshot();
            if (!TryApplyBuilderEditSnapshot(next))
            {
                _builderRedo.Push(next);
                return false;
            }

            _builderUndo.Push(current);
            TrimHistory(_builderUndo);
            return true;
        }
    }

    /// <summary>Очищает историю при удалении или замене строительной сессии.</summary>
    public void ClearBuilderEditHistory()
    {
        lock (_builderHistoryLock)
        {
            _builderUndo.Clear();
            _builderRedo.Clear();
        }
    }

    private BuilderEditSnapshot CaptureBuilderEditSnapshot()
    {
        SynchronizeLegacyGrid();

        var gridBlocks = new List<BuilderGridBlock>();
        var parameters = new List<BuilderParameterState>();
        var spatialParameters = new List<BuilderSpatialParameterState>();
        var adaptive = new List<BuilderAdaptiveState>();

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
        {
            Block block = Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            int index = Index(x, y, z);
            gridBlocks.Add(new BuilderGridBlock(x, y, z, block, _legacySpatialIdsByCell[index]));

            if (_blockParameters.TryGetValue(index, out ParameterSet? set))
                parameters.Add(new BuilderParameterState(
                    x, y, z, set.Entries.ToArray()));

            if (_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock? voxelBlock))
                adaptive.Add(new BuilderAdaptiveState(x, y, z, voxelBlock.CaptureSnapshot()));
        }

        SpatialBlock[] spatialBlocks = _spatialWorld.GetAll()
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId))
            .ToArray();
        foreach (SpatialBlock block in spatialBlocks)
        {
            if (_spatialBlockParameters.TryGetValue(block.InstanceId, out ParameterSet? set))
                spatialParameters.Add(new BuilderSpatialParameterState(
                    block.InstanceId, set.Entries.ToArray()));
        }

        return new BuilderEditSnapshot(
            Grid.SizeX, Grid.SizeY, Grid.SizeZ,
            gridBlocks.ToArray(), spatialBlocks, parameters.ToArray(),
            spatialParameters.ToArray(), adaptive.ToArray(),
            _subdivisionBudget.Capacity,
            _subdivisionBudget.Consumed);
    }

    private bool TryApplyBuilderEditSnapshot(BuilderEditSnapshot snapshot)
    {
        if (snapshot.SizeX != Grid.SizeX || snapshot.SizeY != Grid.SizeY || snapshot.SizeZ != Grid.SizeZ)
            return false;

        BuilderEditSnapshot rollback = CaptureBuilderEditSnapshot();
        if (ApplyBuilderEditSnapshot(snapshot))
            return true;

        // Восстановление тоже транзакционно: повреждённая запись истории не должна оставить частично изменённый корабль.
        _ = ApplyBuilderEditSnapshot(rollback);
        return false;
    }

    private bool ApplyBuilderEditSnapshot(BuilderEditSnapshot snapshot)
    {
        foreach (BuilderGridBlock block in snapshot.GridBlocks)
        {
            if (!Grid.IsInside(block.X, block.Y, block.Z)
                || block.Block.IsAir
                || Registry.Find(block.Block.Id) is null)
                return false;
        }

        foreach (BuilderParameterState state in snapshot.Parameters)
            if (!Grid.IsInside(state.X, state.Y, state.Z))
                return false;

        foreach (BuilderAdaptiveState state in snapshot.AdaptiveBlocks)
            if (!Grid.IsInside(state.X, state.Y, state.Z))
                return false;

        var targetSpatialIds = snapshot.SpatialBlocks
            .Select(block => block.InstanceId)
            .ToHashSet();
        foreach (BuilderSpatialParameterState state in snapshot.SpatialParameters)
            if (!targetSpatialIds.Contains(state.InstanceId))
                return false;

        BuilderGridBlock? coreBlock = snapshot.GridBlocks
            .Where(block => (block.X, block.Y, block.Z) == Core)
            .Select(block => (BuilderGridBlock?)block)
            .FirstOrDefault();
        if (coreBlock is not BuilderGridBlock savedCore
            || Registry.Find(savedCore.Block.Id)?.IsCore != true)
            return false;

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
            Grid.SetBlock(x, y, z, Block.Air);

        _blockParameters.Clear();
        _spatialBlockParameters.Clear();
        _adaptiveBlocks.Clear();

        // Оставляем только ядро, чтобы безопасно удалить прежние spatial instances.
        // Иначе восстановление legacy-ячейки могло бы столкнуться с ещё не удалённым promoted OBB.
        Grid.SetBlock(savedCore.X, savedCore.Y, savedCore.Z, savedCore.Block);
        Recalculate();
        if (!TryReplaceSpatialBlocks([]))
            return false;

        foreach (BuilderGridBlock block in snapshot.GridBlocks)
        {
            if ((block.X, block.Y, block.Z) == Core)
                continue;

            Grid.SetBlock(block.X, block.Y, block.Z, block.Block);
            if (block.SpatialInstanceId > 0)
                _legacySpatialIdsByCell[Index(block.X, block.Y, block.Z)] = block.SpatialInstanceId;
        }

        foreach (BuilderParameterState state in snapshot.Parameters)
        {
            var set = new ParameterSet();
            foreach ((string name, ParameterValue value) in state.Values)
                set.Set(name, value);
            _blockParameters[Index(state.X, state.Y, state.Z)] = set;
        }

        // Сначала строим legacy-проекцию целевого снимка, затем атомарно добавляем его spatial instances.
        Recalculate();
        if (!TryReplaceSpatialBlocks(snapshot.SpatialBlocks))
            return false;

        foreach (BuilderSpatialParameterState state in snapshot.SpatialParameters)
        {
            foreach ((string name, ParameterValue value) in state.Values)
                if (!SetSpatialBlockParameter(state.InstanceId, name, value))
                    return false;
        }

        var restoredBudget = new SubdivisionBudgetPool(snapshot.SubdivisionBudgetCapacity);
        _subdivisionBudget = restoredBudget;
        int activeSplitNodes = snapshot.AdaptiveBlocks.Sum(state => CountSplitNodes(state.Snapshot.Root));
        int detachedSplitNodes = snapshot.SubdivisionBudgetConsumed - activeSplitNodes;
        if (detachedSplitNodes < 0
            || (detachedSplitNodes > 0 && !restoredBudget.TryConsume(detachedSplitNodes)))
            return false;

        foreach (BuilderAdaptiveState state in snapshot.AdaptiveBlocks)
        {
            if (!TryRestoreAdaptiveBlock(state.X, state.Y, state.Z, state.Snapshot))
                return false;
        }

        Recalculate();
        return Stats.DisconnectedCount == 0 && !IsDestroyed;
    }

    private static void TrimHistory(Stack<BuilderEditSnapshot> history)
    {
        if (history.Count <= MaximumBuilderHistoryDepth)
            return;

        BuilderEditSnapshot[] newestFirst = history.Take(MaximumBuilderHistoryDepth).ToArray();
        history.Clear();
        for (int i = newestFirst.Length - 1; i >= 0; i--)
            history.Push(newestFirst[i]);
    }

    private readonly record struct BuilderGridBlock(
        int X, int Y, int Z, Block Block, long SpatialInstanceId);
    private sealed record BuilderParameterState(
        int X, int Y, int Z, KeyValuePair<string, ParameterValue>[] Values);
    private sealed record BuilderSpatialParameterState(
        long InstanceId, KeyValuePair<string, ParameterValue>[] Values);
    private sealed record BuilderAdaptiveState(int X, int Y, int Z, AdaptiveVoxelBlockSnapshot Snapshot);
    private sealed record BuilderEditSnapshot(
        int SizeX, int SizeY, int SizeZ,
        BuilderGridBlock[] GridBlocks,
        SpatialBlock[] SpatialBlocks,
        BuilderParameterState[] Parameters,
        BuilderSpatialParameterState[] SpatialParameters,
        BuilderAdaptiveState[] AdaptiveBlocks,
        int SubdivisionBudgetCapacity,
        int SubdivisionBudgetConsumed);
}
