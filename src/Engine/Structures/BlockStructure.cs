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
    int MaxHealth);

public enum DamageOutcome
{
    None,
    Damaged,
    Destroyed,
}

/// <summary>Информация об уничтоженном блоке для подписчиков события <see cref="BlockStructure.BlockDestroyed"/>.</summary>
public readonly record struct BlockDestroyedInfo(int X, int Y, int Z, Block Block, bool WasCore);

/// <summary>Составной объект из блоков: корабль, станция, дрон, астероид.</summary>
public class BlockStructure : SceneObject
{
    private static readonly (int X, int Y, int Z)[] Neighbors =
        [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    public const int MaximumBatchPlacementCount = 256;

    private readonly bool[] _connected;
    private readonly Dictionary<int, ParameterSet> _blockParameters = [];

    public BlockStructure(string name, int sizeX, int sizeY, int sizeZ, BlockRegistry registry,
        string? coreBlockId = null) : base(name)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Registry = registry;

        var core = coreBlockId is null ? registry.DefaultCore : registry.Get(coreBlockId);
        if (!core.IsCore)
            throw new ArgumentException($"Блок «{core.PrototypeId}» не является ядром (isCore: true).", nameof(coreBlockId));

        Grid = new BlockWorld(sizeX, sizeY, sizeZ);
        Sandbox = new BlockSandbox(Grid);
        Core = (sizeX / 2, sizeY / 2, sizeZ / 2);
        _connected = new bool[Grid.BlockCount];

        PlaceBlockAt(Core.X, Core.Y, Core.Z, core.Id);
    }

    public BlockRegistry Registry { get; }
    public BlockWorld Grid { get; }
    public BlockSandbox Sandbox { get; }
    public (int X, int Y, int Z) Core { get; }
    public StructureStats Stats { get; private set; }
    public bool IsDestroyed { get; private set; }
    public event Action<BlockDestroyedInfo>? BlockDestroyed;

    public Vector3 CellToLocal(int x, int y, int z) =>
        new(x + 0.5f - Grid.SizeX * 0.5f, y + 0.5f - Grid.SizeY * 0.5f, z + 0.5f - Grid.SizeZ * 0.5f);

    public bool IsConnected(int x, int y, int z) =>
        Grid.IsInside(x, y, z) && _connected[Index(x, y, z)];

    public bool PlaceBlockAt(int x, int y, int z, string prototypeId) =>
        PlaceBlockAt(x, y, z, Registry.Get(prototypeId).Id);

    public bool PlaceBlockAt(int x, int y, int z, ushort blockId)
    {
        var definition = Registry.Find(blockId);
        if (definition is null)
            return false;

        if (!Grid.SetBlock(x, y, z, new Block(blockId, definition.MaxHealth)))
            return false;

        _blockParameters.Remove(Index(x, y, z));
        Recalculate();
        return true;
    }

    /// <summary>
    /// Атомарно добавляет небольшую группу блоков. Все ячейки должны быть пустыми и находиться
    /// в пределах сетки, все типы должны быть доступны для стройки, а каждый новый блок —
    /// соединяться с ядром после применения всей группы.
    /// </summary>
    public bool TryPlaceBlocks(IReadOnlyList<(int X, int Y, int Z, ushort BlockId)> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        if (IsDestroyed || placements.Count == 0 || placements.Count > MaximumBatchPlacementCount)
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

    public bool TryGetBlockParameters(int x, int y, int z, out ParameterSet parameters)
    {
        parameters = null!;
        return Grid.IsInside(x, y, z) && _blockParameters.TryGetValue(Index(x, y, z), out parameters!);
    }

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

    public bool Raycast(Vector3 worldOrigin, Vector3 worldDirection, float reach, out BlockRaycastHit hit)
    {
        hit = default;
        return ToGridRay(worldOrigin, worldDirection, out var origin, out var direction)
            && Grid.Raycast(origin, direction, reach, out hit);
    }

    public bool TryPlace(Vector3 worldOrigin, Vector3 worldDirection, float reach, ushort blockId,
        out (int X, int Y, int Z) placed)
    {
        placed = default;
        var definition = Registry.Find(blockId);
        if (IsDestroyed
            || definition is null
            || !definition.Buildable
            || !ToGridRay(worldOrigin, worldDirection, out var origin, out var direction)
            || !Sandbox.TryPlace(origin, direction, reach, new Block(blockId, definition.MaxHealth), out placed))
            return false;

        Recalculate();
        return true;
    }

    public bool TryRemove(Vector3 worldOrigin, Vector3 worldDirection, float reach, out BlockRaycastHit removed)
    {
        if (!Raycast(worldOrigin, worldDirection, reach, out removed))
            return false;

        if (Registry.Find(removed.Block.Id)?.IsCore == true)
            return false;

        return RemoveBlocks([(removed.X, removed.Y, removed.Z)], notifyDestroyed: false) > 0;
    }

    public DamageOutcome DamageBlock(int x, int y, int z, int amount)
    {
        if (amount <= 0 || !Grid.IsInside(x, y, z))
            return DamageOutcome.None;

        var block = Grid.GetBlock(x, y, z);
        if (block.IsAir)
            return DamageOutcome.None;

        int health = block.Health - amount;
        if (health > 0)
        {
            Grid.SetBlock(x, y, z, block.WithHealth((ushort)health));
            Recalculate();
            return DamageOutcome.Damaged;
        }

        Grid.RemoveBlock(x, y, z);
        _blockParameters.Remove(Index(x, y, z));

        bool wasCore = (x, y, z) == Core;
        if (wasCore)
            IsDestroyed = true;

        Recalculate();
        BlockDestroyed?.Invoke(new BlockDestroyedInfo(x, y, z, block, wasCore));
        return DamageOutcome.Destroyed;
    }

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

            _blockParameters.Remove(Index(x, y, z));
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

    public void Refresh() => Recalculate();

    private int Index(int x, int y, int z) => x + Grid.SizeX * (y + Grid.SizeY * z);

    private bool ToGridRay(Vector3 worldOrigin, Vector3 worldDirection, out Vector3 origin, out Vector3 direction)
    {
        origin = default;
        direction = default;

        if (!Matrix4x4.Invert(WorldMatrix, out var inverse))
            return false;

        var gridCenter = new Vector3(Grid.SizeX * 0.5f, Grid.SizeY * 0.5f, Grid.SizeZ * 0.5f);
        origin = Vector3.Transform(worldOrigin, inverse) + gridCenter;
        direction = Vector3.TransformNormal(worldDirection, inverse);

        if (direction.LengthSquared() < 1e-12f)
            return false;

        direction = Vector3.Normalize(direction);
        return true;
    }

    private void Recalculate()
    {
        Array.Clear(_connected);
        if (!Grid.GetBlock(Core.X, Core.Y, Core.Z).IsAir)
        {
            var queue = new Queue<(int X, int Y, int Z)>();
            queue.Enqueue(Core);
            _connected[Index(Core.X, Core.Y, Core.Z)] = true;

            while (queue.Count > 0)
            {
                var (x, y, z) = queue.Dequeue();
                foreach (var (dx, dy, dz) in Neighbors)
                {
                    int nx = x + dx, ny = y + dy, nz = z + dz;
                    if (!Grid.IsInside(nx, ny, nz) || Grid.GetBlock(nx, ny, nz).IsAir)
                        continue;

                    int index = Index(nx, ny, nz);
                    if (_connected[index])
                        continue;

                    _connected[index] = true;
                    queue.Enqueue((nx, ny, nz));
                }
            }
        }

        int count = 0, disconnected = 0, health = 0, maxHealth = 0;
        float totalMass = 0f;
        var weighted = Vector3.Zero;

        for (int z = 0; z < Grid.SizeZ; z++)
        for (int y = 0; y < Grid.SizeY; y++)
        for (int x = 0; x < Grid.SizeX; x++)
        {
            var block = Grid.GetBlock(x, y, z);
            if (block.IsAir)
                continue;

            count++;
            if (!_connected[Index(x, y, z)])
                disconnected++;

            var definition = Registry.Find(block.Id);
            float mass = definition?.Mass ?? 0f;
            totalMass += mass;
            weighted += CellToLocal(x, y, z) * mass;
            health += block.Health;
            maxHealth += definition?.MaxHealth ?? 0;
        }

        Stats = new StructureStats(
            count,
            disconnected,
            totalMass,
            totalMass > 0f ? weighted / totalMass : Vector3.Zero,
            health,
            maxHealth);
    }
}
