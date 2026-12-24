using System.Collections.ObjectModel;
using System.Numerics;

namespace Engine.World;

/// <summary>Физические свойства однородной выпуклой формы в локальных координатах экземпляра.</summary>
public readonly record struct ConvexShapeMassProperties(
    double Volume,
    double Mass,
    Vector3 CenterOffset,
    double Ixx,
    double Iyy,
    double Izz,
    double Ixy,
    double Ixz,
    double Iyz);

/// <summary>Полупространство выпуклой формы: dot(Normal, point) ≤ Distance.</summary>
public readonly record struct ConvexShapePlane(Vector3 Normal, float Distance);

/// <summary>Одна плоская грань выпуклой формы и индексы её вершин.</summary>
public sealed class ConvexShapeFace
{
    internal ConvexShapeFace(Vector3 normal, float distance, int[] vertexIndices)
    {
        Normal = normal;
        Distance = distance;
        VertexIndices = Array.AsReadOnly(vertexIndices);
    }

    public Vector3 Normal { get; }
    public float Distance { get; }
    public ReadOnlyCollection<int> VertexIndices { get; }
}

/// <summary>
/// Выпуклая форма блока в нормализованном пространстве [-0.5, 0.5]³.
/// Вершины и грани генерируются пересечением полупространств, поэтому эта же модель
/// сможет использоваться для SAT/GJK, raycast, проверки контактов и построения mesh.
/// </summary>
public sealed class ConvexBlockShape
{
    private const float GeometryTolerance = 1e-5f;
    private readonly Vector3[] _vertices;
    private readonly ConvexShapePlane[] _planes;

    private ConvexBlockShape(
        BlockShapeKind kind,
        Vector3[] vertices,
        ConvexBlockShapeFaceData[] faceData,
        ConvexShapePlane[] planes,
        double normalizedVolume)
    {
        Kind = kind;
        _vertices = vertices;
        _planes = planes;
        Vertices = Array.AsReadOnly(vertices);
        Faces = Array.AsReadOnly(faceData
            .Select(face => new ConvexShapeFace(face.Normal, face.Distance, face.VertexIndices))
            .ToArray());
        NormalizedVolume = normalizedVolume;
    }

    public BlockShapeKind Kind { get; }
    public ReadOnlyCollection<Vector3> Vertices { get; }
    public ReadOnlyCollection<ConvexShapeFace> Faces { get; }

    /// <summary>Доля объёма занимаемая формой внутри полного OBB с теми же габаритами.</summary>
    public double NormalizedVolume { get; }

    /// <summary>Объём экземпляра с заданными габаритами в метрах³.</summary>
    public double GetVolume(BlockDimensions dimensions)
    {
        if (!dimensions.IsValid)
            throw new ArgumentOutOfRangeException(nameof(dimensions));
        return NormalizedVolume * dimensions.Volume;
    }

    /// <summary>
    /// Точные массовые свойства однородного выпуклого многогранника.
    /// Поверхность разбивается на ориентированные тетраэдры от начала координат; объём,
    /// первые и вторые моменты интегрируются аналитически. Плотность задана в kg/m³.
    /// </summary>
    public ConvexShapeMassProperties CalculateMassProperties(BlockDimensions dimensions, double density)
    {
        if (!dimensions.IsValid)
            throw new ArgumentOutOfRangeException(nameof(dimensions));
        if (!double.IsFinite(density) || density <= 0d)
            throw new ArgumentOutOfRangeException(nameof(density));

        Vector3 size = dimensions.Value;
        double volume = 0d;
        double firstX = 0d, firstY = 0d, firstZ = 0d;
        double secondXX = 0d, secondYY = 0d, secondZZ = 0d;
        double secondXY = 0d, secondXZ = 0d, secondYZ = 0d;

        foreach (ConvexShapeFace face in Faces)
        {
            Vector3 first = _vertices[face.VertexIndices[0]] * size;
            for (int i = 1; i < face.VertexIndices.Count - 1; i++)
            {
                Vector3 second = _vertices[face.VertexIndices[i]] * size;
                Vector3 third = _vertices[face.VertexIndices[i + 1]] * size;

                // Signed volume of tetrahedron (origin, first, second, third).
                double tetraVolume = TripleProduct(first, second, third) / 6d;
                if (Math.Abs(tetraVolume) < 1e-14d)
                    continue;

                double sx = first.X + second.X + third.X;
                double sy = first.Y + second.Y + third.Y;
                double sz = first.Z + second.Z + third.Z;
                volume += tetraVolume;
                firstX += tetraVolume * sx / 4d;
                firstY += tetraVolume * sy / 4d;
                firstZ += tetraVolume * sz / 4d;

                // Integral over a tetrahedron: V/20 * (sum(v_i v_i^T) + s s^T).
                secondXX += tetraVolume / 20d
                    * (Square(first.X) + Square(second.X) + Square(third.X) + Square(sx));
                secondYY += tetraVolume / 20d
                    * (Square(first.Y) + Square(second.Y) + Square(third.Y) + Square(sy));
                secondZZ += tetraVolume / 20d
                    * (Square(first.Z) + Square(second.Z) + Square(third.Z) + Square(sz));
                secondXY += tetraVolume / 20d
                    * (first.X * first.Y + second.X * second.Y + third.X * third.Y + sx * sy);
                secondXZ += tetraVolume / 20d
                    * (first.X * first.Z + second.X * second.Z + third.X * third.Z + sx * sz);
                secondYZ += tetraVolume / 20d
                    * (first.Y * first.Z + second.Y * second.Z + third.Y * third.Z + sy * sz);
            }
        }

        if (!double.IsFinite(volume) || Math.Abs(volume) <= 1e-12d)
            throw new InvalidOperationException($"Форма {Kind} не имеет конечного объёма.");

        // All surface faces are outward-oriented, but normalize the accumulated sign defensively.
        double sign = Math.Sign(volume);
        volume *= sign;
        firstX *= sign; firstY *= sign; firstZ *= sign;
        secondXX *= sign; secondYY *= sign; secondZZ *= sign;
        secondXY *= sign; secondXZ *= sign; secondYZ *= sign;

        double centerX = firstX / volume;
        double centerY = firstY / volume;
        double centerZ = firstZ / volume;
        double mass = density * volume;

        // Convert raw second moments to centroidal mass moments.
        double centralXX = density * (secondXX - volume * centerX * centerX);
        double centralYY = density * (secondYY - volume * centerY * centerY);
        double centralZZ = density * (secondZZ - volume * centerZ * centerZ);
        double centralXY = density * (secondXY - volume * centerX * centerY);
        double centralXZ = density * (secondXZ - volume * centerX * centerZ);
        double centralYZ = density * (secondYZ - volume * centerY * centerZ);

        return new ConvexShapeMassProperties(
            volume,
            mass,
            new Vector3((float)centerX, (float)centerY, (float)centerZ),
            centralYY + centralZZ,
            centralXX + centralZZ,
            centralXX + centralYY,
            -centralXY,
            -centralXZ,
            -centralYZ);
    }

    /// <summary>Проверяет, лежит ли точка в выпуклой форме. Точка задана в нормализованных локальных координатах.</summary>
    public bool ContainsNormalizedPoint(Vector3 point, float tolerance = GeometryTolerance)
    {
        if (!IsFinite(point) || !float.IsFinite(tolerance) || tolerance < 0f)
            return false;

        foreach (ConvexShapePlane plane in _planes)
            if (Vector3.Dot(plane.Normal, point) > plane.Distance + tolerance)
                return false;
        return true;
    }

    /// <summary>Опорная точка формы для алгоритмов выпуклого столкновения (GJK).</summary>
    public Vector3 GetSupportPoint(Vector3 direction)
    {
        if (!IsFinite(direction) || direction.LengthSquared() < 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(direction));

        int bestIndex = 0;
        float bestProjection = Vector3.Dot(_vertices[0], direction);
        for (int i = 1; i < _vertices.Length; i++)
        {
            float projection = Vector3.Dot(_vertices[i], direction);
            if (projection <= bestProjection)
                continue;
            bestProjection = projection;
            bestIndex = i;
        }
        return _vertices[bestIndex];
    }

    /// <summary>
    /// Опорная точка в локальном пространстве конструкции для ориентированного и масштабированного экземпляра.
    /// Направление задаётся в пространстве конструкции.
    /// </summary>
    public Vector3 GetSupportPoint(BlockInstanceGeometry geometry, Vector3 structureDirection)
    {
        if (!geometry.IsValid || !IsFinite(structureDirection) || structureDirection.LengthSquared() < 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(geometry));

        Quaternion inverse = Quaternion.Inverse(geometry.Orientation);
        Vector3 localDirection = Vector3.Transform(structureDirection, inverse)
            * geometry.Dimensions.Value;
        Vector3 localPoint = GetSupportPoint(localDirection) * geometry.Dimensions.Value;
        return geometry.Center + Vector3.Transform(localPoint, geometry.Orientation);
    }

    /// <summary>Возвращает точный AABB экземпляра по вершинам формы, а не по полному OBB.</summary>
    public (Vector3 Min, Vector3 Max) GetAxisAlignedBounds(BlockInstanceGeometry geometry)
    {
        if (!geometry.IsValid)
            throw new ArgumentOutOfRangeException(nameof(geometry));

        Vector3 min = new(float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity);
        Vector3 dimensions = geometry.Dimensions.Value;
        foreach (Vector3 vertex in _vertices)
        {
            Vector3 point = geometry.Center
                + Vector3.Transform(vertex * dimensions, geometry.Orientation);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        return (min, max);
    }

    /// <summary>Проверяет, содержит ли shape конкретную точку в пространстве конструкции.</summary>
    public bool ContainsPoint(BlockInstanceGeometry geometry, Vector3 structurePoint, float tolerance = GeometryTolerance)
    {
        if (!geometry.IsValid || !IsFinite(structurePoint))
            return false;

        Vector3 local = geometry.ToBlockPoint(structurePoint);
        Vector3 dimensions = geometry.Dimensions.Value;
        Vector3 normalized = new(local.X / dimensions.X, local.Y / dimensions.Y, local.Z / dimensions.Z);
        return ContainsNormalizedPoint(normalized, tolerance);
    }

    /// <summary>Преобразует вершину грани в локальные координаты конструкции.</summary>
    public Vector3 GetStructurePoint(BlockInstanceGeometry geometry, int vertexIndex)
    {
        if (!geometry.IsValid || (uint)vertexIndex >= (uint)_vertices.Length)
            throw new ArgumentOutOfRangeException(nameof(vertexIndex));
        return geometry.Center
            + Vector3.Transform(_vertices[vertexIndex] * geometry.Dimensions.Value, geometry.Orientation);
    }

    /// <summary>Преобразует нормаль грани с учётом неравномерного масштаба и поворота.</summary>
    public Vector3 GetStructureNormal(BlockInstanceGeometry geometry, ConvexShapeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (!geometry.IsValid)
            throw new ArgumentOutOfRangeException(nameof(geometry));

        Vector3 dimensions = geometry.Dimensions.Value;
        Vector3 normal = new(
            face.Normal.X / dimensions.X,
            face.Normal.Y / dimensions.Y,
            face.Normal.Z / dimensions.Z);
        return Vector3.Normalize(Vector3.Transform(normal, geometry.Orientation));
    }

    /// <summary>
    /// Точное пересечение луча с выпуклой формой методом clipping по её полупространствам.
    /// Направление нормализуется; distance возвращается в метрах вдоль луча.
    /// </summary>
    public bool TryRaycast(
        BlockInstanceGeometry geometry,
        Vector3 origin,
        Vector3 direction,
        float maximumDistance,
        out float distance,
        out Vector3 structureNormal)
    {
        distance = 0f;
        structureNormal = Vector3.Zero;
        float directionLength = direction.LengthSquared();
        if (!geometry.IsValid || !IsFinite(origin) || !IsFinite(direction)
            || !float.IsFinite(directionLength) || directionLength < 1e-12f
            || !float.IsFinite(maximumDistance) || maximumDistance < 0f)
            return false;

        direction = Vector3.Normalize(direction);
        Vector3 dimensions = geometry.Dimensions.Value;
        Quaternion inverse = Quaternion.Inverse(geometry.Orientation);
        Vector3 localOrigin = geometry.ToBlockPoint(origin);
        Vector3 localDirection = Vector3.Transform(direction, inverse);
        Vector3 normalizedOrigin = new(
            localOrigin.X / dimensions.X,
            localOrigin.Y / dimensions.Y,
            localOrigin.Z / dimensions.Z);
        Vector3 normalizedDirection = new(
            localDirection.X / dimensions.X,
            localDirection.Y / dimensions.Y,
            localDirection.Z / dimensions.Z);

        if (ContainsNormalizedPoint(normalizedOrigin))
            return true;

        float nearDistance = 0f;
        float farDistance = maximumDistance;
        ConvexShapePlane nearPlane = default;
        bool hasNearPlane = false;

        foreach (ConvexShapePlane plane in _planes)
        {
            float numerator = plane.Distance - Vector3.Dot(plane.Normal, normalizedOrigin);
            float denominator = Vector3.Dot(plane.Normal, normalizedDirection);

            if (MathF.Abs(denominator) < 1e-8f)
            {
                if (numerator < -GeometryTolerance)
                    return false;
                continue;
            }

            float intersection = numerator / denominator;
            if (denominator < 0f)
            {
                if (intersection > nearDistance)
                {
                    nearDistance = intersection;
                    nearPlane = plane;
                    hasNearPlane = true;
                }
            }
            else
            {
                farDistance = MathF.Min(farDistance, intersection);
            }

            if (nearDistance > farDistance)
                return false;
        }

        if (!hasNearPlane || farDistance < 0f || nearDistance < 0f || nearDistance > maximumDistance)
            return false;

        distance = nearDistance;
        Vector3 localNormal = new(
            nearPlane.Normal.X / dimensions.X,
            nearPlane.Normal.Y / dimensions.Y,
            nearPlane.Normal.Z / dimensions.Z);
        structureNormal = Vector3.Normalize(Vector3.Transform(localNormal, geometry.Orientation));
        return true;
    }

    internal static ConvexBlockShape Create(BlockShapeKind kind, params ConvexShapePlane[] planes)
    {
        ArgumentNullException.ThrowIfNull(planes);
        if (!Enum.IsDefined(kind) || planes.Length < 4)
            throw new ArgumentOutOfRangeException(nameof(kind));

        var vertices = new List<Vector3>();
        for (int i = 0; i < planes.Length - 2; i++)
        for (int j = i + 1; j < planes.Length - 1; j++)
        for (int k = j + 1; k < planes.Length; k++)
        {
            if (!TryIntersect(planes[i], planes[j], planes[k], out Vector3 point)
                || planes.Any(plane => Vector3.Dot(plane.Normal, point) > plane.Distance + GeometryTolerance))
                continue;

            if (vertices.Any(existing => Vector3.DistanceSquared(existing, point) <= 1e-10f))
                continue;
            vertices.Add(point);
        }

        if (vertices.Count < 4)
            throw new InvalidOperationException($"Форма {kind} не образует объёмный выпуклый многогранник.");

        // Стабильный порядок вершин нужен для одинаковых prototype manifests на сервере и клиентах.
        vertices.Sort(static (left, right) =>
        {
            int x = left.X.CompareTo(right.X);
            if (x != 0) return x;
            int y = left.Y.CompareTo(right.Y);
            return y != 0 ? y : left.Z.CompareTo(right.Z);
        });

        var faces = new List<ConvexBlockShapeFaceData>(planes.Length);
        foreach (ConvexShapePlane plane in planes)
        {
            int[] indices = Enumerable.Range(0, vertices.Count)
                .Where(index => MathF.Abs(Vector3.Dot(plane.Normal, vertices[index]) - plane.Distance) <= GeometryTolerance * 4f)
                .ToArray();
            if (indices.Length < 3)
                continue;

            Vector3 center = Vector3.Zero;
            foreach (int index in indices)
                center += vertices[index];
            center /= indices.Length;

            Vector3 reference = MathF.Abs(Vector3.Dot(plane.Normal, Vector3.UnitX)) < 0.8f
                ? Vector3.UnitX
                : Vector3.UnitY;
            Vector3 axisU = Vector3.Normalize(Vector3.Cross(reference, plane.Normal));
            Vector3 axisV = Vector3.Cross(plane.Normal, axisU);
            int[] ordered = indices
                .OrderBy(index =>
                {
                    Vector3 relative = vertices[index] - center;
                    return MathF.Atan2(Vector3.Dot(relative, axisV), Vector3.Dot(relative, axisU));
                })
                .ToArray();

            Vector3 winding = Vector3.Cross(
                vertices[ordered[1]] - vertices[ordered[0]],
                vertices[ordered[2]] - vertices[ordered[0]]);
            if (Vector3.Dot(winding, plane.Normal) < 0f)
                Array.Reverse(ordered);

            faces.Add(new ConvexBlockShapeFaceData(plane.Normal, plane.Distance, ordered));
        }

        if (faces.Count < 4)
            throw new InvalidOperationException($"Форма {kind} имеет недостаточно граней.");

        double signedVolume = 0d;
        foreach (ConvexBlockShapeFaceData face in faces)
        {
            Vector3 origin = vertices[face.VertexIndices[0]];
            for (int i = 1; i < face.VertexIndices.Length - 1; i++)
            {
                Vector3 second = vertices[face.VertexIndices[i]];
                Vector3 third = vertices[face.VertexIndices[i + 1]];
                signedVolume += Vector3.Dot(origin, Vector3.Cross(second, third)) / 6d;
            }
        }

        double volume = Math.Abs(signedVolume);
        if (!double.IsFinite(volume) || volume <= 1e-8d || volume > 1d + 1e-5d)
            throw new InvalidOperationException($"Форма {kind} имеет недопустимый нормализованный объём {volume}.");

        var shape = new ConvexBlockShape(kind, vertices.ToArray(), faces.ToArray(), planes, volume);
        if (!shape.ContainsNormalizedPoint(Vector3.Zero))
        {
            // У тетраэдрального клина начало координат находится вне формы, что допустимо.
            // Проверяем только, что каждая построенная вершина принадлежит всем полупространствам.
        }

        return shape;
    }

    private static bool TryIntersect(
        ConvexShapePlane first,
        ConvexShapePlane second,
        ConvexShapePlane third,
        out Vector3 point)
    {
        Vector3 cross23 = Vector3.Cross(second.Normal, third.Normal);
        Vector3 cross31 = Vector3.Cross(third.Normal, first.Normal);
        Vector3 cross12 = Vector3.Cross(first.Normal, second.Normal);
        float determinant = Vector3.Dot(first.Normal, cross23);
        if (!float.IsFinite(determinant) || MathF.Abs(determinant) < 1e-7f)
        {
            point = default;
            return false;
        }

        point = (first.Distance * cross23
            + second.Distance * cross31
            + third.Distance * cross12) / determinant;
        return IsFinite(point);
    }

    private static double TripleProduct(Vector3 first, Vector3 second, Vector3 third) =>
        (double)first.X * ((double)second.Y * third.Z - (double)second.Z * third.Y)
        + (double)first.Y * ((double)second.Z * third.X - (double)second.X * third.Z)
        + (double)first.Z * ((double)second.X * third.Y - (double)second.Y * third.X);

    private static double Square(double value) => value * value;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct ConvexBlockShapeFaceData(
        Vector3 Normal,
        float Distance,
        int[] VertexIndices);
}

/// <summary>Каталог базовых выпуклых форм в нормализованном кубе 1×1×1.</summary>
public static class ConvexBlockShapeLibrary
{
    private static readonly IReadOnlyDictionary<BlockShapeKind, ConvexBlockShape> Shapes =
        new ReadOnlyDictionary<BlockShapeKind, ConvexBlockShape>(
            new Dictionary<BlockShapeKind, ConvexBlockShape>
            {
                [BlockShapeKind.Box] = BuildBox(),
                [BlockShapeKind.Wedge] = BuildWedge(),
                [BlockShapeKind.CornerWedge] = BuildCornerWedge(),
                [BlockShapeKind.BeveledBox] = BuildBeveledBox(),
                [BlockShapeKind.MirroredWedge] = BuildMirroredWedge(),
                [BlockShapeKind.MirroredCornerWedge] = BuildMirroredCornerWedge()
            });

    public static IReadOnlyCollection<BlockShapeKind> SupportedKinds => Shapes.Keys.ToArray();

    public static ConvexBlockShape Get(BlockShapeKind kind) =>
        Shapes.TryGetValue(kind, out ConvexBlockShape? shape)
            ? shape
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Неизвестная форма блока.");

    private static ConvexBlockShape BuildBox() => ConvexBlockShape.Create(
        BlockShapeKind.Box,
        Plane(Vector3.UnitX, 0.5f),
        Plane(-Vector3.UnitX, 0.5f),
        Plane(Vector3.UnitY, 0.5f),
        Plane(-Vector3.UnitY, 0.5f),
        Plane(Vector3.UnitZ, 0.5f),
        Plane(-Vector3.UnitZ, 0.5f));

    private static ConvexBlockShape BuildWedge() => ConvexBlockShape.Create(
        BlockShapeKind.Wedge,
        Plane(-Vector3.UnitX, 0.5f),
        Plane(-Vector3.UnitY, 0.5f),
        Plane(new Vector3(1f, 1f, 0f), 0f),
        Plane(Vector3.UnitZ, 0.5f),
        Plane(-Vector3.UnitZ, 0.5f));

    private static ConvexBlockShape BuildMirroredWedge() => ConvexBlockShape.Create(
        BlockShapeKind.MirroredWedge,
        Plane(Vector3.UnitX, 0.5f),
        Plane(-Vector3.UnitY, 0.5f),
        Plane(new Vector3(-1f, 1f, 0f), 0f),
        Plane(Vector3.UnitZ, 0.5f),
        Plane(-Vector3.UnitZ, 0.5f));

    private static ConvexBlockShape BuildMirroredCornerWedge() => ConvexBlockShape.Create(
        BlockShapeKind.MirroredCornerWedge,
        Plane(Vector3.UnitX, 0.5f),
        Plane(-Vector3.UnitY, 0.5f),
        Plane(-Vector3.UnitZ, 0.5f),
        Plane(new Vector3(-1f, 1f, 1f), -0.5f));

    private static ConvexBlockShape BuildCornerWedge() => ConvexBlockShape.Create(
        BlockShapeKind.CornerWedge,
        Plane(-Vector3.UnitX, 0.5f),
        Plane(-Vector3.UnitY, 0.5f),
        Plane(-Vector3.UnitZ, 0.5f),
        Plane(new Vector3(1f, 1f, 1f), -0.5f));

    private static ConvexBlockShape BuildBeveledBox()
    {
        var planes = new List<ConvexShapePlane>
        {
            Plane(Vector3.UnitX, 0.5f),
            Plane(-Vector3.UnitX, 0.5f),
            Plane(Vector3.UnitY, 0.5f),
            Plane(-Vector3.UnitY, 0.5f),
            Plane(Vector3.UnitZ, 0.5f),
            Plane(-Vector3.UnitZ, 0.5f)
        };

        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        for (int z = -1; z <= 1; z += 2)
            planes.Add(Plane(new Vector3(x, y, z), 1f));

        return ConvexBlockShape.Create(BlockShapeKind.BeveledBox, planes.ToArray());
    }

    private static ConvexShapePlane Plane(Vector3 normal, float distance)
    {
        float length = normal.Length();
        return new ConvexShapePlane(normal / length, distance / length);
    }
}
