using System.Numerics;
using Engine.Structures;

namespace Engine.Rendering;

/// <summary>Builds only exposed surfaces of an adaptive block, omitting faces between surviving neighbors.</summary>
public static class AdaptiveVoxelMeshBuilder
{
    private readonly record struct Rect(float UMin, float VMin, float UMax, float VMax)
    {
        public bool IsValid => UMax - UMin > 1e-6f && VMax - VMin > 1e-6f;
    }

    public static Mesh? Build(AdaptiveVoxelBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        IReadOnlyList<VoxelLeaf> leaves = block.GetLeaves();
        if (leaves.Count == 0) return null;

        var minX = new Dictionary<float, List<Rect>>();
        var maxX = new Dictionary<float, List<Rect>>();
        var minY = new Dictionary<float, List<Rect>>();
        var maxY = new Dictionary<float, List<Rect>>();
        var minZ = new Dictionary<float, List<Rect>>();
        var maxZ = new Dictionary<float, List<Rect>>();
        foreach (VoxelLeaf leaf in leaves)
        {
            Vector3 min = leaf.NormalizedMin * leaf.BlockSize, max = min + leaf.WorldSize;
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
            Vector3 min = leaf.NormalizedMin * leaf.BlockSize, max = min + leaf.WorldSize;
            Emit(min, max, minX, Face.PositiveX);
            Emit(min, max, maxX, Face.NegativeX);
            Emit(min, max, minY, Face.PositiveY);
            Emit(min, max, maxY, Face.NegativeY);
            Emit(min, max, minZ, Face.PositiveZ);
            Emit(min, max, maxZ, Face.NegativeZ);
        }
        return vertices.Count == 0 ? null : new Mesh(vertices, indices);

        void Emit(Vector3 min, Vector3 max, Dictionary<float, List<Rect>> neighbors, Face face)
        {
            float plane;
            Rect faceRect;
            switch (face)
            {
                case Face.PositiveX: plane = max.X; faceRect = new(min.Y, min.Z, max.Y, max.Z); break;
                case Face.NegativeX: plane = min.X; faceRect = new(min.Y, min.Z, max.Y, max.Z); break;
                case Face.PositiveY: plane = max.Y; faceRect = new(min.X, min.Z, max.X, max.Z); break;
                case Face.NegativeY: plane = min.Y; faceRect = new(min.X, min.Z, max.X, max.Z); break;
                case Face.PositiveZ: plane = max.Z; faceRect = new(min.X, min.Y, max.X, max.Y); break;
                default: plane = min.Z; faceRect = new(min.X, min.Y, max.X, max.Y); break;
            }

            var exposed = new List<Rect> { faceRect };
            if (neighbors.TryGetValue(plane, out List<Rect>? adjacent))
            {
                foreach (Rect cover in adjacent)
                {
                    if (exposed.Count == 0) break;
                    var next = new List<Rect>(exposed.Count + 2);
                    foreach (Rect current in exposed) Subtract(current, cover, next);
                    exposed = next;
                }
            }
            foreach (Rect rect in exposed) AddQuad(min, max, rect, face);
        }

        void AddQuad(Vector3 min, Vector3 max, Rect r, Face face)
        {
            Vector3 a, b, c, d, normal;
            switch (face)
            {
                case Face.PositiveX:
                    a = new(max.X, r.UMin, r.VMax); b = new(max.X, r.UMin, r.VMin);
                    c = new(max.X, r.UMax, r.VMin); d = new(max.X, r.UMax, r.VMax); normal = Vector3.UnitX; break;
                case Face.NegativeX:
                    a = new(min.X, r.UMin, r.VMin); b = new(min.X, r.UMin, r.VMax);
                    c = new(min.X, r.UMax, r.VMax); d = new(min.X, r.UMax, r.VMin); normal = -Vector3.UnitX; break;
                case Face.PositiveY:
                    a = new(r.UMin, max.Y, r.VMax); b = new(r.UMax, max.Y, r.VMax);
                    c = new(r.UMax, max.Y, r.VMin); d = new(r.UMin, max.Y, r.VMin); normal = Vector3.UnitY; break;
                case Face.NegativeY:
                    a = new(r.UMin, min.Y, r.VMin); b = new(r.UMax, min.Y, r.VMin);
                    c = new(r.UMax, min.Y, r.VMax); d = new(r.UMin, min.Y, r.VMax); normal = -Vector3.UnitY; break;
                case Face.PositiveZ:
                    a = new(r.UMin, r.VMin, max.Z); b = new(r.UMax, r.VMin, max.Z);
                    c = new(r.UMax, r.VMax, max.Z); d = new(r.UMin, r.VMax, max.Z); normal = Vector3.UnitZ; break;
                default:
                    a = new(r.UMax, r.VMin, min.Z); b = new(r.UMin, r.VMin, min.Z);
                    c = new(r.UMin, r.VMax, min.Z); d = new(r.UMax, r.VMax, min.Z); normal = -Vector3.UnitZ; break;
            }
            uint start = (uint)vertices.Count;
            vertices.Add(new MeshVertex(a, normal, Vector2.Zero));
            vertices.Add(new MeshVertex(b, normal, Vector2.UnitX));
            vertices.Add(new MeshVertex(c, normal, Vector2.One));
            vertices.Add(new MeshVertex(d, normal, Vector2.UnitY));
            indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
            indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
        }
    }

    private static void Add(Dictionary<float, List<Rect>> map, float plane, Rect rect)
    {
        if (!map.TryGetValue(plane, out List<Rect>? list)) map.Add(plane, list = []);
        list.Add(rect);
    }

    private static void Subtract(Rect source, Rect cover, List<Rect> output)
    {
        float u0 = MathF.Max(source.UMin, cover.UMin), v0 = MathF.Max(source.VMin, cover.VMin);
        float u1 = MathF.Min(source.UMax, cover.UMax), v1 = MathF.Min(source.VMax, cover.VMax);
        if (u1 <= u0 + 1e-6f || v1 <= v0 + 1e-6f) { output.Add(source); return; }
        AddIfValid(output, new Rect(source.UMin, source.VMin, source.UMax, v0));
        AddIfValid(output, new Rect(source.UMin, v1, source.UMax, source.VMax));
        AddIfValid(output, new Rect(source.UMin, v0, u0, v1));
        AddIfValid(output, new Rect(u1, v0, source.UMax, v1));
    }

    private static void AddIfValid(List<Rect> list, Rect rect) { if (rect.IsValid) list.Add(rect); }
    private enum Face { PositiveX, NegativeX, PositiveY, NegativeY, PositiveZ, NegativeZ }
    /// <summary>
    /// Combines all adaptive cells of a structure into one local-space mesh. This keeps the renderer
    /// from issuing one draw call per fragment or per damaged cell.
    /// </summary>
    public static Mesh? BuildStructure(Engine.Structures.BlockStructure structure)
    {
        ArgumentNullException.ThrowIfNull(structure);
        var vertices = new List<MeshVertex>();
        var indices = new List<uint>();
        var grid = structure.Grid;

        for (int z = 0; z < grid.SizeZ; z++)
        for (int y = 0; y < grid.SizeY; y++)
        for (int x = 0; x < grid.SizeX; x++)
        {
            if (!structure.TryGetAdaptiveBlock(x, y, z, out AdaptiveVoxelBlock adaptive))
                continue;

            Mesh? cellMesh = Build(adaptive);
            if (cellMesh is null)
                continue;

            uint vertexOffset = (uint)vertices.Count;
            Vector3 cellOffset = new(x, y, z);
            foreach (MeshVertex vertex in cellMesh.Vertices.Span)
                vertices.Add(vertex with { Position = vertex.Position + cellOffset });

            foreach (uint index in cellMesh.Indices.Span)
                indices.Add(vertexOffset + index);
        }

        return vertices.Count == 0 ? null : new Mesh(vertices, indices);
    }

}
