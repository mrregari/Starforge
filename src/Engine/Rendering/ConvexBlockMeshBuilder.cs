using System.Numerics;
using Engine.World;

namespace Engine.Rendering;

/// <summary>
/// Maps convex block prototypes to renderer mesh IDs and triangulates their shared shape description.
/// Mesh vertices stay in normalized prototype space [-0.5, 0.5]³; the draw item's model matrix applies size/rotation.
/// </summary>
public static class ConvexBlockMeshBuilder
{
    /// <summary>Mesh IDs 1 and 2 are reserved for the adaptive ship/drone meshes.</summary>
    public const int ShapeMeshIdBase = 100;

    public static int GetMeshId(BlockShapeKind kind)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        // The existing unit cube is already uploaded as mesh 0 and is the canonical Box renderer.
        return kind == BlockShapeKind.Box ? 0 : ShapeMeshIdBase + (int)kind;
    }

    /// <summary>Negative mesh IDs select the translucent ghost pipeline; -1 is the existing Box ghost.</summary>
    public static int GetDrawMeshId(BlockShapeKind kind, bool ghost = false)
    {
        int meshId = GetMeshId(kind);
        return ghost ? -(meshId + 1) : meshId;
    }

    public static bool TryGetShapeForMeshId(int meshId, out BlockShapeKind kind)
    {
        kind = default;
        if (meshId < ShapeMeshIdBase || meshId >= ShapeMeshIdBase + Enum.GetValues<BlockShapeKind>().Length)
            return false;

        int rawKind = meshId - ShapeMeshIdBase;
        if (!Enum.IsDefined((BlockShapeKind)rawKind))
            return false;

        kind = (BlockShapeKind)rawKind;
        return kind != BlockShapeKind.Box;
    }

    /// <summary>Строит индексированный triangle mesh по выпуклым граням прототипа.</summary>
    public static Mesh Build(BlockShapeKind kind) =>
        Build(ConvexBlockShapeLibrary.Get(kind));

    public static Mesh Build(ConvexBlockShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var vertices = new List<MeshVertex>();
        var indices = new List<uint>();

        foreach (ConvexShapeFace face in shape.Faces)
        {
            if (face.VertexIndices.Count < 3)
                continue;

            Vector3 normal = face.Normal;
            Vector3 reference = MathF.Abs(Vector3.Dot(normal, Vector3.UnitX)) < 0.8f
                ? Vector3.UnitX
                : Vector3.UnitY;
            Vector3 axisU = Vector3.Normalize(Vector3.Cross(reference, normal));
            Vector3 axisV = Vector3.Cross(normal, axisU);

            int firstVertex = vertices.Count;
            float minU = float.PositiveInfinity, minV = float.PositiveInfinity;
            float maxU = float.NegativeInfinity, maxV = float.NegativeInfinity;
            var projected = new Vector2[face.VertexIndices.Count];
            for (int i = 0; i < face.VertexIndices.Count; i++)
            {
                Vector3 position = shape.Vertices[face.VertexIndices[i]];
                float u = Vector3.Dot(position, axisU);
                float v = Vector3.Dot(position, axisV);
                projected[i] = new Vector2(u, v);
                minU = MathF.Min(minU, u);
                minV = MathF.Min(minV, v);
                maxU = MathF.Max(maxU, u);
                maxV = MathF.Max(maxV, v);
            }

            float rangeU = MathF.Max(maxU - minU, 1e-6f);
            float rangeV = MathF.Max(maxV - minV, 1e-6f);
            for (int i = 0; i < face.VertexIndices.Count; i++)
            {
                Vector3 position = shape.Vertices[face.VertexIndices[i]];
                Vector2 uv = new(
                    (projected[i].X - minU) / rangeU,
                    (projected[i].Y - minV) / rangeV);
                vertices.Add(new MeshVertex(position, normal, uv));
            }

            // Face.VertexIndices are already ordered so the winding points out of the solid.
            // A triangle fan preserves that winding for every convex polygon.
            for (int i = 1; i < face.VertexIndices.Count - 1; i++)
            {
                indices.Add((uint)firstVertex);
                indices.Add((uint)(firstVertex + i));
                indices.Add((uint)(firstVertex + i + 1));
            }
        }

        if (vertices.Count == 0 || indices.Count == 0)
            throw new InvalidOperationException($"Форма {shape.Kind} не содержит triangulated surface.");

        return new Mesh(vertices, indices);
    }
}
