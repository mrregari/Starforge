using System.Numerics;

namespace Engine.World;

/// <summary>Правила взаимодействия песочницы с блоками; Client передаёт направление действий.</summary>
public sealed class BlockSandbox
{
    public BlockSandbox(BlockWorld world) =>
        World = world ?? throw new ArgumentNullException(nameof(world));

    public BlockWorld World { get; }

    public bool TryRemove(Vector3 origin, Vector3 direction, float reach, out BlockRaycastHit removed)
    {
        if (!World.Raycast(origin, direction, reach, out removed))
            return false;

        return World.RemoveBlock(removed.X, removed.Y, removed.Z);
    }

    public bool TryPlace(Vector3 origin, Vector3 direction, float reach, Block block,
        out (int X, int Y, int Z) placed)
    {
        placed = default;
        if (block.IsAir || !World.Raycast(origin, direction, reach, out var hit))
            return false;

        int x = hit.X + (int)hit.Normal.X;
        int y = hit.Y + (int)hit.Normal.Y;
        int z = hit.Z + (int)hit.Normal.Z;

        if (!World.IsInside(x, y, z) || !World.GetBlock(x, y, z).IsAir)
            return false;

        if (!World.SetBlock(x, y, z, block))
            return false;

        placed = (x, y, z);
        return true;
    }
}
