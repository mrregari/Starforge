using System.Numerics;

namespace Engine.Rendering;

/// <summary>Вершина CPU-меша. GPU-формат будет определён рендерером Client.</summary>
public readonly record struct MeshVertex(Vector3 Position, Vector3 Normal, Vector2 TexCoord);

/// <summary>Геометрия меша на стороне Engine, не зависящая от Vulkan.</summary>
public sealed class Mesh
{
    private readonly MeshVertex[] _vertices;
    private readonly uint[] _indices;

    public Mesh(IEnumerable<MeshVertex> vertices, IEnumerable<uint> indices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);

        _vertices = vertices.ToArray();
        _indices = indices.ToArray();

        if (_vertices.Length == 0)
            throw new ArgumentException("Меш должен содержать вершины.", nameof(vertices));
        if (_indices.Length == 0 || _indices.Length % 3 != 0)
            throw new ArgumentException("Индексы меша должны задавать треугольники.", nameof(indices));

        for (int i = 0; i < _indices.Length; i++)
            if (_indices[i] >= _vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), "Индекс вершины выходит за границы массива.");
    }

    public ReadOnlyMemory<MeshVertex> Vertices => _vertices;
    public ReadOnlyMemory<uint> Indices => _indices;
    public int VertexCount => _vertices.Length;
    public int IndexCount => _indices.Length;

    /// <summary>Создаёт куб размером size с отдельными вершинами для каждой грани.</summary>
    public static Mesh CreateCube(float size = 1f)
    {
        if (size <= 0 || !float.IsFinite(size))
            throw new ArgumentOutOfRangeException(nameof(size));

        float h = size * 0.5f;
        var vertices = new List<MeshVertex>(24);
        var indices = new List<uint>(36);

        AddFace(new(-h, -h, h), new(h, -h, h), new(h, h, h), new(-h, h, h), Vector3.UnitZ);
        AddFace(new(h, -h, -h), new(-h, -h, -h), new(-h, h, -h), new(h, h, -h), -Vector3.UnitZ);
        AddFace(new(h, -h, h), new(h, -h, -h), new(h, h, -h), new(h, h, h), Vector3.UnitX);
        AddFace(new(-h, -h, -h), new(-h, -h, h), new(-h, h, h), new(-h, h, -h), -Vector3.UnitX);
        AddFace(new(-h, h, h), new(h, h, h), new(h, h, -h), new(-h, h, -h), Vector3.UnitY);
        AddFace(new(-h, -h, -h), new(h, -h, -h), new(h, -h, h), new(-h, -h, h), -Vector3.UnitY);

        return new Mesh(vertices, indices);

        void AddFace(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
        {
            uint start = (uint)vertices.Count;
            vertices.Add(new MeshVertex(a, normal, new Vector2(0, 0)));
            vertices.Add(new MeshVertex(b, normal, new Vector2(1, 0)));
            vertices.Add(new MeshVertex(c, normal, new Vector2(1, 1)));
            vertices.Add(new MeshVertex(d, normal, new Vector2(0, 1)));
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start);
            indices.Add(start + 2);
            indices.Add(start + 3);
        }
    }
}
