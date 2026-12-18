using System.Numerics;

namespace Engine.World;

/// <summary>
/// Плотный блочный мир. Индекс массива: x + SizeX * (y + SizeY * z).
/// Id=0 означает пустую ячейку.
/// </summary>
public sealed class BlockWorld
{
    private readonly Block[] _blocks;

    public BlockWorld(int sizeX, int sizeY, int sizeZ)
    {
        if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX), "Размеры мира должны быть положительными.");

        SizeX = sizeX;
        SizeY = sizeY;
        SizeZ = sizeZ;
        _blocks = new Block[checked(sizeX * sizeY * sizeZ)];
    }

    public int SizeX { get; }
    public int SizeY { get; }
    public int SizeZ { get; }
    public int BlockCount => _blocks.Length;

    public bool IsInside(int x, int y, int z) =>
        (uint)x < (uint)SizeX && (uint)y < (uint)SizeY && (uint)z < (uint)SizeZ;

    public Block GetBlock(int x, int y, int z) =>
        IsInside(x, y, z) ? _blocks[ToIndex(x, y, z)] : Block.Air;

    public bool SetBlock(int x, int y, int z, Block block)
    {
        if (!IsInside(x, y, z))
            return false;

        _blocks[ToIndex(x, y, z)] = block;
        return true;
    }

    public bool RemoveBlock(int x, int y, int z)
    {
        if (!IsInside(x, y, z) || _blocks[ToIndex(x, y, z)].IsAir)
            return false;

        _blocks[ToIndex(x, y, z)] = Block.Air;
        return true;
    }

    /// <summary>
    /// Пересекает луч с блоками алгоритмом Amanatides–Woo.
    /// Начало луча и блоки заданы в координатах сетки: ячейка (x,y,z) занимает [x,x+1) и т.д.
    /// </summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out BlockRaycastHit hit)
    {
        hit = default;
        if (!float.IsFinite(maxDistance) || maxDistance < 0 ||
            !IsFinite(origin) || !IsFinite(direction) || direction.LengthSquared() < 1e-12f)
            return false;

        direction = Vector3.Normalize(direction);

        int x = (int)MathF.Floor(origin.X);
        int y = (int)MathF.Floor(origin.Y);
        int z = (int)MathF.Floor(origin.Z);

        int stepX = Math.Sign(direction.X);
        int stepY = Math.Sign(direction.Y);
        int stepZ = Math.Sign(direction.Z);

        float deltaX = stepX == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.X);
        float deltaY = stepY == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.Y);
        float deltaZ = stepZ == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.Z);

        float maxX = InitialBoundaryDistance(origin.X, x, direction.X, stepX);
        float maxY = InitialBoundaryDistance(origin.Y, y, direction.Y, stepY);
        float maxZ = InitialBoundaryDistance(origin.Z, z, direction.Z, stepZ);

        Vector3 normal = Vector3.Zero;
        float distance = 0f;
        bool enteredWorld = false;

        while (distance <= maxDistance)
        {
            if (IsPastWorldInRayDirection(x, y, z, stepX, stepY, stepZ))
                return false;

            if (IsInside(x, y, z))
            {
                enteredWorld = true;
                Block block = _blocks[ToIndex(x, y, z)];
                if (!block.IsAir)
                {
                    // The DDA hit belongs to this cell. Floating-point accumulation can place
                    // a face hit a few ULPs outside its closed bounds (for example 1.0000001).
                    // Clamp only the reported point; cell selection and ray distance stay unchanged.
                    Vector3 hitPoint = origin + direction * distance;
                    hitPoint = Vector3.Clamp(
                        hitPoint,
                        new Vector3(x, y, z),
                        new Vector3(x + 1f, y + 1f, z + 1f));

                    hit = new BlockRaycastHit(
                        x, y, z, hitPoint, normal, distance, block);
                    return true;
                }
            }
            else if (enteredWorld)
            {
                return false;
            }

            if (maxX <= maxY && maxX <= maxZ)
            {
                distance = maxX;
                maxX += deltaX;
                x += stepX;
                normal = new Vector3(-stepX, 0, 0);
            }
            else if (maxY <= maxZ)
            {
                distance = maxY;
                maxY += deltaY;
                y += stepY;
                normal = new Vector3(0, -stepY, 0);
            }
            else
            {
                distance = maxZ;
                maxZ += deltaZ;
                z += stepZ;
                normal = new Vector3(0, 0, -stepZ);
            }
        }

        return false;
    }

    private bool IsPastWorldInRayDirection(int x, int y, int z, int stepX, int stepY, int stepZ) =>
        (x < 0 && stepX <= 0) || (x >= SizeX && stepX >= 0) ||
        (y < 0 && stepY <= 0) || (y >= SizeY && stepY >= 0) ||
        (z < 0 && stepZ <= 0) || (z >= SizeZ && stepZ >= 0);

    private static float InitialBoundaryDistance(float origin, int cell, float direction, int step)
    {
        if (step == 0)
            return float.PositiveInfinity;

        float boundary = step > 0 ? cell + 1f : cell;
        return MathF.Max(0f, (boundary - origin) / direction);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private int ToIndex(int x, int y, int z) => x + SizeX * (y + SizeY * z);
}
