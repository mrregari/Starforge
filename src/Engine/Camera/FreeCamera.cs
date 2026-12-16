using System.Numerics;

namespace Engine.Camera;

/// <summary>Математическая модель свободной камеры. Ввод платформы обрабатывает Client.</summary>
public sealed class FreeCamera
{
    private float _yaw;
    private float _pitch;

    public Vector3 Position { get; set; } = new(8f, 8f, 14f);
    public float Yaw
    {
        get => _yaw;
        set => _yaw = value;
    }
    public float Pitch
    {
        get => _pitch;
        set => _pitch = Math.Clamp(value, -1.553343f, 1.553343f);
    }
    public float MoveSpeed { get; set; } = 8f;
    public float MouseSensitivity { get; set; } = 0.0025f;
    public float FieldOfViewRadians { get; set; } = MathF.PI / 3f;
    public float NearPlane { get; set; } = 0.05f;
    public float FarPlane { get; set; } = 1000f;

    public Vector3 Forward
    {
        get
        {
            float cosPitch = MathF.Cos(Pitch);
            return Vector3.Normalize(new Vector3(
                MathF.Sin(Yaw) * cosPitch,
                MathF.Sin(Pitch),
                -MathF.Cos(Yaw) * cosPitch));
        }
    }

    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
    public Vector3 Up => Vector3.Normalize(Vector3.Cross(Right, Forward));

    public Matrix4x4 ViewMatrix => Matrix4x4.CreateLookAt(Position, Position + Forward, Vector3.UnitY);

    public Matrix4x4 CreateProjection(float aspectRatio)
    {
        if (aspectRatio <= 0)
            throw new ArgumentOutOfRangeException(nameof(aspectRatio));

        return Matrix4x4.CreatePerspectiveFieldOfView(
            FieldOfViewRadians, aspectRatio, NearPlane, FarPlane);
    }

    public void Rotate(float mouseDeltaX, float mouseDeltaY)
    {
        Yaw += mouseDeltaX * MouseSensitivity;
        Pitch -= mouseDeltaY * MouseSensitivity;
    }

    public void Move(Vector3 localDirection, float deltaSeconds)
    {
        if (deltaSeconds <= 0)
            return;

        if (localDirection.LengthSquared() > 1f)
            localDirection = Vector3.Normalize(localDirection);

        Vector3 horizontalForward = Vector3.Normalize(new Vector3(Forward.X, 0, Forward.Z));
        Vector3 movement = Right * localDirection.X +
                           Vector3.UnitY * localDirection.Y +
                           horizontalForward * localDirection.Z;
        Position += movement * MoveSpeed * deltaSeconds;
    }
}
