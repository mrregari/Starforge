using System.Numerics;
using Engine.Structures;

namespace Engine.Rendering;

/// <summary>
/// Builds the exposed surface of an adaptive block. Adjacent surviving leaves share no internal faces;
/// missing leaves naturally expose the interior walls of a breach.
/// </summary>
public static class AdaptiveVoxelMeshBuilder
{
    private readonly record struct Rect(float UMin, float VMin, float UMax, float VMax)
    {
        public bool IsValid => UMax - UMin > 1e-6f && VMax - VMin > 1e-6f;
    }

    /// <summary>Returns null when the block has no surviving material.</summary>
    public static Mesh? Build(AdaptiveVoxelBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        IReadOnlyList<VoxelLeaf> leaves = block.GetLeaves();
        if (leaves.Count == 0)
            return null;

        var minX = new Dictionary<float, List<Rect>>();
        var maxX = new Dictionary<float, List<Rect>>();
        var minY = new Dictionary<float, List<Rect>>();
        var maxY = new Dictionary<float, List<Rect>>();
        var minZ = new Dictionary<float, List<Rect>>();
        var maxZ = new Dictionary<float, List<Rect>>();

        foreach (VoxelLeaf leaf in leaves)
        {
            Vector3 min = leaf.NormalizedMin * leaf.BlockSize;
            Vector3 max = min + leaf.WorldSize;
            Add(minX, min.X, new Rect(min.Y, min.Z, max.Y, max.Z));
            Add(maxX, max.X, new Rect(min.Y, min.Z, max.Y, max.Z));
            Add(minY, min.Y, new Rect(min.X, min.Z, max.X, max.Z));
            Add(maxY, max.Y, new Rect(min.X, min.Z, max.X, max.Z));
            Add(minZ, min.Z, new Rect(min.X, min.Y, max.X, max.Y));
            Add(maxZ, max.Z, new Rect(min.X, min.Y, max.X, max.Y));
        }

        var vertices = new List<MeshVertex>(leaves.Count * 24);
        var indices = new List<uint>(leaves.Count * 36);

        foreach (VoxelLeaf leaf in leaves)
        {
            Vector3 min = leaf.NormalizedMin * leaf.BlockSize;
            Vector3 max = min + leaf.WorldSize;

            EmitExposedFaces(min, max, maxX, Face.PositiveX);
            EmitExposedFaces(min, max, minX, Face.NegativeX);
            EmitExposedFaces(min, max, maxY, Face.PositiveY);
            EmitExposedFaces(min, max, minY, Face.NegativeY);
            EmitExposedFaces(min, max, maxZ, Face.PositiveZ);
            EmitExposedFaces(min, max, minZ, Face.NegativeZ);
        }

        return vertices.Count == 0 ? null : new Mesh(vertices, indices);

        void EmitExposedFaces(Vector3 min, Vector3 max, Dictionary<float, List<Rect>> neighbors, Face face)
        {
            float plane;
            Rect faceRect;
            switch (face)
            {
                case Face.PositiveX:
                    plane = max.X;
                    faceRect = new Rect(min.Y, min.Z, max.Y, max.Z);
                    break;
                case Face.NegativeX:
                    plane = min.X;
                    faceRect = new Rect(min.Y, min.Z, max.Y, max.Z);
                    break;
                case Face.PositiveY:
                    plane = max.Y;
                    faceRect = new Rect(min.X, min.Z, max.X, max.Z);
                    break;
                case Face.NegativeY:
                    plane = min.Y;
                    faceRect = new Rect(min.X, min.Z, max.X, max.Z);
                    break;
                case Face.PositiveZ:
                    plane = max.Z;
                    faceRect = new Rect(min.X, min.Y, max.X, max.Y);
                    break;
                default:
                    plane = min.Z;
                    faceRect = new Rect(min.X, min.Y, max.X, max.Y);
                    break;
            }

            var exposed = new List<Rect> { faceRect };
            if (neighbors.TryGetValue(plane, out List<Rect>? adjacent))
            {
                foreach (Rect covered in adjacent)
                {
                    if (exposed.Count == 0)
                        break;

                    var next = new List<Rect>(exposed.Count + 2);
                    foreach (Rect current in exposed)
                        Subtract(current, covered, next);
                    exposed = next;
                }
            }

            foreach (Rect rect in exposed)
                AddQuad(min, max, rect, face);
        }

        void AddQuad(Vector3 min, Vector3 max, Rect rect, Face face)
        {
            Vector3 a, b, c, d, normal;
            switch (face)
            {
                case Face.PositiveX:
                    a = new(max.X, rect.UMin, rect.VMax);
                    b = new(max.X, rect.UMin, rect.VMin);
                    c = new(max.X, rect.UMax, rect.VMin);
                    d = new(max.X, rect.UMax, rect.VMax);
                    normal = Vector3.UnitX;
                    break;
                case Face.NegativeX:
                    a = new(min.X, rect.UMin, rect.VMin);
                    b = new(min.X, rect.UMin, rect.VMax);
                    c = new(min.X, rect.UMax, rect.VMax);
                    d = new(min.X, rect.UMax, rect.VMin);
                    normal = -Vector3.UnitX;
                    break;
                case Face.PositiveY:
                    a = new(rect.UMin, max.Y, rect.VMax);
                    b = new(rect.UMax, max.Y, rect.VMax);
                    c = new(rect.UMax, max.Y, rect.VMin);
                    d = new(rect.UMin, max.Y, rect.VMin);
                    normal = Vector3.UnitY;
                    break;
                case Face.NegativeY:
                    a = new(rect.UMin, min.Y, rect.VMin);
                    b = new(rect.UMax, min.Y, rect.VMin);
                    c = new(rect.UMax, min.Y, rect.VMax);
                    d = new(rect.UMin, min.Y, rect.VMax);
                    normal = -Vector3.UnitY;
                    break;
                case Face.PositiveZ:
                    a = new(rect.UMin, rect.VMin, max.Z);
                    b = new(rect.UMax, rect.VMin, max.Z);
                    c = new(rect.UMax, rect.VMax, max.Z);
                    d = new(rect.UMin, rect.VMax, max.Z);
                    normal = Vector3.UnitZ;
                    break;
                default:
                    a = new(rect.UMax, rect.VMin, min.Z);
                    b = new(rect.UMin, rect.VMin, min.Z);
                    c = new(rect.UMin, rect.VMax, min.Z);
                    d = new(rect.UMax, rect.VMax, min.Z);
                    normal = -Vector3.UnitZ;
                    break;
            }

            uint start = (uint)vertices.Count;
            vertices.Add(new MeshVertex(a, normal, Vector2.Zero));
            vertices.Add(new MeshVertex(b, normal, Vector2.UnitX));
            vertices.Add(new MeshVertex(c, normal, Vector2.One));
            vertices.Add(new MeshVertex(d, normal, Vector2.UnitY));
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start);
            indices.Add(start + 2);
            indices.Add(start + 3);
        }
    }

    private static void Add(Dictionary<float, List<Rect>> map, float plane, Rect rect)
    {
        if (!map.TryGetValue(plane, out List<Rect>? list))
            map.Add(plane, list = []);
        list.Add(rect);
    }

    private static void Subtract(Rect source, Rect cover, List<Rect> output)
    {
        float u0 = MathF.Max(source.UMin, cover.UMin);
        float v0 = MathF.Max(source.VMin, cover.VMin);
        float u1 = MathF.Min(source.UMax, cover.UMax);
        float v1 = MathF.Min(source.VMax, cover.VMax);

        if (u1 <= u0 + 1e-6f || v1 <= v0 + 1e-6f)
        {
            output.Add(source);
            return;
        }

        AddIfValid(output, new Rect(source.UMin, source.VMin, source.UMax, v0));
        AddIfValid(output, new Rect(source.UMin, v1, source.UMax, source.VMax));
        AddIfValid(output, new Rect(source.UMin, v0, u0, v1));
        AddIfValid(output, new Rect(u1, v0, source.UMax, v1));
    }

    private static void AddIfValid(List<Rect> list, Rect rect)
    {
        if (rect.IsValid)
            list.Add(rect);
    }

    private enum Face
    {
        PositiveX,
        NegativeX,
        PositiveY,
        NegativeY,
        PositiveZ,
        NegativeZ
    }
}
