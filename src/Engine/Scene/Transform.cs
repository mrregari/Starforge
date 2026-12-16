using System.Numerics;

namespace Engine.Scene;

/// <summary>
/// Локальное преобразование объекта относительно родителя.
/// Используется соглашение System.Numerics: векторы умножаются на матрицу слева.
/// </summary>
public sealed class Transform
{
    private Vector3 _position;
    private Quaternion _rotation = Quaternion.Identity;
    private Vector3 _scale = Vector3.One;

    public Vector3 Position
    {
        get => _position;
        set => _position = value;
    }

    public Quaternion Rotation
    {
        get => _rotation;
        set => _rotation = value.LengthSquared() < 1e-12f
            ? Quaternion.Identity
            : Quaternion.Normalize(value);
    }

    public Vector3 Scale
    {
        get => _scale;
        set => _scale = value;
    }

    public Matrix4x4 LocalMatrix =>
        Matrix4x4.CreateScale(_scale) *
        Matrix4x4.CreateFromQuaternion(_rotation) *
        Matrix4x4.CreateTranslation(_position);

    public Vector3 Forward => Vector3.Transform(-Vector3.UnitZ, _rotation);
    public Vector3 Right => Vector3.Transform(Vector3.UnitX, _rotation);
    public Vector3 Up => Vector3.Transform(Vector3.UnitY, _rotation);

    public void SetEulerRadians(Vector3 euler)
    {
        Rotation = Quaternion.CreateFromYawPitchRoll(euler.Y, euler.X, euler.Z);
    }
}
