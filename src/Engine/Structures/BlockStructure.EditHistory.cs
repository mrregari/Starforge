using Engine.Parameters;
using Engine.World;

namespace Engine.Structures;

/// <summary>
/// Undo/Redo for accepted builder transactions. Snapshots are structural, not simulation snapshots:
/// combat damage and other runtime changes are never recorded as editor actions.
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
    /// Executes one already-validated builder operation and records its previous state only when
    /// the operation succeeds. Callers must keep the operation atomic and execute it on the
    /// simulation thread (or under the server simulation lock).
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

    /// <summary>Clears editor history when a builder session is discarded or replaced.</summary>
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
        var adaptive = new List<BuilderAdaptiveState>();

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
        {
            Block block = Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            int index = Index(x, y, z);
            gridBlocks.Add(new BuilderGridBlock(x, y, z, block));

            if (_blockParameters.TryGetValue(index, out ParameterSet? set))
                parameters.Add(new BuilderParameterState(
                    x, y, z, set.Entries.ToArray()));

            if (_adaptiveBlocks.TryGetValue(index, out AdaptiveVoxelBlock? voxelBlock))
                adaptive.Add(new BuilderAdaptiveState(x, y, z, voxelBlock.CaptureSnapshot()));
        }

        SpatialBlock[] spatialBlocks = _spatialWorld.GetAll()
            .Where(block => !_legacySpatialIds.Contains(block.InstanceId))
            .ToArray();

        return new BuilderEditSnapshot(
            Grid.SizeX, Grid.SizeY, Grid.SizeZ,
            gridBlocks.ToArray(), spatialBlocks, parameters.ToArray(), adaptive.ToArray(),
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

        // Restore is transactional too: a stale/corrupt history entry must not leave a half-edited ship.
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

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
            Grid.SetBlock(x, y, z, Block.Air);

        _blockParameters.Clear();
        _adaptiveBlocks.Clear();

        foreach (BuilderGridBlock block in snapshot.GridBlocks)
            Grid.SetBlock(block.X, block.Y, block.Z, block.Block);

        foreach (BuilderParameterState state in snapshot.Parameters)
        {
            var set = new ParameterSet();
            foreach ((string name, ParameterValue value) in state.Values)
                set.Set(name, value);
            _blockParameters[Index(state.X, state.Y, state.Z)] = set;
        }

        // Rebuild legacy spatial projections before replacing the freeform set.
        Recalculate();
        if (!TryReplaceSpatialBlocks(snapshot.SpatialBlocks))
            return false;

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

    private readonly record struct BuilderGridBlock(int X, int Y, int Z, Block Block);
    private sealed record BuilderParameterState(
        int X, int Y, int Z, KeyValuePair<string, ParameterValue>[] Values);
    private sealed record BuilderAdaptiveState(int X, int Y, int Z, AdaptiveVoxelBlockSnapshot Snapshot);
    private sealed record BuilderEditSnapshot(
        int SizeX, int SizeY, int SizeZ,
        BuilderGridBlock[] GridBlocks,
        SpatialBlock[] SpatialBlocks,
        BuilderParameterState[] Parameters,
        BuilderAdaptiveState[] AdaptiveBlocks,
        int SubdivisionBudgetCapacity,
        int SubdivisionBudgetConsumed);
}
