using System.Numerics;

namespace Engine.Structures;

/// <summary>
/// Симметричный тензор инерции относительно центра масс, выраженный в локальных осях корабля.
/// Компоненты XY/XZ/YZ хранят обычные внедиагональные элементы физического тензора (со знаком минус).
/// Единицы измерения: масса × метр².
/// </summary>
public readonly record struct StructureInertiaTensor(
    double Ixx,
    double Iyy,
    double Izz,
    double Ixy,
    double Ixz,
    double Iyz)
{
    public static StructureInertiaTensor Zero => default;

    /// <summary>Тензор однородного прямоугольного блока относительно его центра масс.</summary>
    public static StructureInertiaTensor ForBox(double mass, Vector3 dimensions)
    {
        if (!double.IsFinite(mass) || mass < 0d
            || !IsPositiveFinite(dimensions.X)
            || !IsPositiveFinite(dimensions.Y)
            || !IsPositiveFinite(dimensions.Z))
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса и габариты блока должны быть конечными и неотрицательными.");

        double x2 = (double)dimensions.X * dimensions.X;
        double y2 = (double)dimensions.Y * dimensions.Y;
        double z2 = (double)dimensions.Z * dimensions.Z;
        return new StructureInertiaTensor(
            mass * (y2 + z2) / 12d,
            mass * (x2 + z2) / 12d,
            mass * (x2 + y2) / 12d,
            0d, 0d, 0d);
    }

    /// <summary>Поворачивает тензор из локальных осей блока в координаты конструкции: R·I·Rᵀ.</summary>
    public StructureInertiaTensor Rotated(Quaternion orientation)
    {
        if (!IsFinite(orientation) || orientation.LengthSquared() < 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(orientation));
        orientation = Quaternion.Normalize(orientation);

        Vector3 x = Vector3.Transform(Vector3.UnitX, orientation);
        Vector3 y = Vector3.Transform(Vector3.UnitY, orientation);
        Vector3 z = Vector3.Transform(Vector3.UnitZ, orientation);

        // Copy struct fields before the local function; C# disallows capturing struct this.
        double ixx = Ixx, iyy = Iyy, izz = Izz;
        double ixy = Ixy, ixz = Ixz, iyz = Iyz;

        double Element(int row, int column)
        {
            static double Component(Vector3 vector, int axis) => axis switch
            {
                0 => vector.X,
                1 => vector.Y,
                _ => vector.Z
            };

            double xx = Component(x, row) * Component(x, column);
            double yy = Component(y, row) * Component(y, column);
            double zz = Component(z, row) * Component(z, column);
            double xy = Component(x, row) * Component(y, column)
                + Component(y, row) * Component(x, column);
            double xz = Component(x, row) * Component(z, column)
                + Component(z, row) * Component(x, column);
            double yz = Component(y, row) * Component(z, column)
                + Component(z, row) * Component(y, column);

            return ixx * xx + iyy * yy + izz * zz
                + ixy * xy + ixz * xz + iyz * yz;
        }

        return new StructureInertiaTensor(
            Element(0, 0),
            Element(1, 1),
            Element(2, 2),
            Element(0, 1),
            Element(0, 2),
            Element(1, 2));
    }

    /// <summary>Умножает тензор инерции на вектор в локальных осях тела: angular momentum = I · angular velocity.</summary>
    public bool TryMultiply(Vector3 value, out Vector3 result)
    {
        result = Vector3.Zero;
        if (!IsFinite(value)
            || !double.IsFinite(Ixx) || !double.IsFinite(Iyy) || !double.IsFinite(Izz)
            || !double.IsFinite(Ixy) || !double.IsFinite(Ixz) || !double.IsFinite(Iyz))
            return false;

        double x = Ixx * value.X + Ixy * value.Y + Ixz * value.Z;
        double y = Ixy * value.X + Iyy * value.Y + Iyz * value.Z;
        double z = Ixz * value.X + Iyz * value.Y + Izz * value.Z;

        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)
            || Math.Abs(x) > float.MaxValue
            || Math.Abs(y) > float.MaxValue
            || Math.Abs(z) > float.MaxValue)
            return false;

        result = new Vector3((float)x, (float)y, (float)z);
        return IsFinite(result);
    }

    /// <summary>
    /// Решает уравнение Эйлера для углового ускорения в локальных осях тела:
    /// I · alpha = torque. Возвращает false для сингулярного, неопределённого
    /// или численно неустойчивого тензора.
    /// </summary>
    public bool TrySolve(Vector3 torque, out Vector3 angularAcceleration)
    {
        angularAcceleration = Vector3.Zero;
        if (!IsFinite(torque)
            || !double.IsFinite(Ixx) || !double.IsFinite(Iyy) || !double.IsFinite(Izz)
            || !double.IsFinite(Ixy) || !double.IsFinite(Ixz) || !double.IsFinite(Iyz))
            return false;

        double scale = Math.Max(
            Math.Max(Math.Abs(Ixx), Math.Abs(Iyy)),
            Math.Max(Math.Max(Math.Abs(Izz), Math.Abs(Ixy)),
                Math.Max(Math.Abs(Ixz), Math.Abs(Iyz))));
        if (!double.IsFinite(scale) || scale <= 0d)
            return false;

        // Проверяем положительную определённость по критерию Сильвестра.
        // Относительные пороги не зависят от единиц массы и масштаба корабля.
        double tolerance = 1e-12d;
        double firstMinor = Ixx;
        double secondMinor = Ixx * Iyy - Ixy * Ixy;
        double determinant =
            Ixx * (Iyy * Izz - Iyz * Iyz)
            - Ixy * (Ixy * Izz - Iyz * Ixz)
            + Ixz * (Ixy * Iyz - Iyy * Ixz);

        if (!double.IsFinite(firstMinor) || !double.IsFinite(secondMinor)
            || !double.IsFinite(determinant)
            || firstMinor <= scale * tolerance
            || secondMinor <= scale * scale * tolerance
            || determinant <= scale * scale * scale * tolerance)
            return false;

        // Симметричная матрица: вычисляем её adjugate и умножаем на torque.
        double c11 = Iyy * Izz - Iyz * Iyz;
        double c12 = Ixz * Iyz - Ixy * Izz;
        double c13 = Ixy * Iyz - Ixz * Iyy;
        double c22 = Ixx * Izz - Ixz * Ixz;
        double c23 = Ixy * Ixz - Ixx * Iyz;
        double c33 = Ixx * Iyy - Ixy * Ixy;

        double x = (c11 * torque.X + c12 * torque.Y + c13 * torque.Z) / determinant;
        double y = (c12 * torque.X + c22 * torque.Y + c23 * torque.Z) / determinant;
        double z = (c13 * torque.X + c23 * torque.Y + c33 * torque.Z) / determinant;

        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)
            || Math.Abs(x) > float.MaxValue
            || Math.Abs(y) > float.MaxValue
            || Math.Abs(z) > float.MaxValue)
            return false;

        angularAcceleration = new Vector3((float)x, (float)y, (float)z);
        return IsFinite(angularAcceleration);
    }

    /// <summary>Добавляет вклад параллельного переноса от центра масс тела к новому центру отсчёта.</summary>
    public StructureInertiaTensor AddParallelAxis(double mass, Vector3 offset)
    {
        if (!double.IsFinite(mass) || mass < 0d
            || !float.IsFinite(offset.X) || !float.IsFinite(offset.Y) || !float.IsFinite(offset.Z))
            throw new ArgumentOutOfRangeException(nameof(mass));

        double x = offset.X, y = offset.Y, z = offset.Z;
        return new StructureInertiaTensor(
            Ixx + mass * (y * y + z * z),
            Iyy + mass * (x * x + z * z),
            Izz + mass * (x * x + y * y),
            Ixy - mass * x * y,
            Ixz - mass * x * z,
            Iyz - mass * y * z);
    }

    public static StructureInertiaTensor operator +(
        StructureInertiaTensor left,
        StructureInertiaTensor right) =>
        new(
            left.Ixx + right.Ixx,
            left.Iyy + right.Iyy,
            left.Izz + right.Izz,
            left.Ixy + right.Ixy,
            left.Ixz + right.Ixz,
            left.Iyz + right.Iyz);

    private static bool IsPositiveFinite(float value) => float.IsFinite(value) && value > 0f;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
