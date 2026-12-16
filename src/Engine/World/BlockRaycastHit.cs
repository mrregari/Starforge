using System.Numerics;

namespace Engine.World;

public readonly record struct BlockRaycastHit(
    int X,
    int Y,
    int Z,
    Vector3 Point,
    Vector3 Normal,
    float Distance,
    Block Block);
