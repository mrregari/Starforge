using System.Numerics;

namespace Engine.Camera;

/// <summary>
/// Математическая модель камеры. Поддерживает свободное перемещение и орбитальный режим редактора кораблей.
/// Ввод платформы обрабатывает Client.
/// </summary>
public sealed class FreeCamera
{
    private const float MinimumOrbitDistance = 3f;
    private const float MaximumOrbitDistance = 250f;
    private const float MinimumPitch = -1.553343f;
    private const float MaximumPitch = 1.553343f;

    private float _yaw;
    private float _pitch;
    private Vector3 _orbitTarget;
    private float _orbitDistance = 18f;

    public Vector3 Position { get; set; } = new(8f, 8f, 14f);
    public float Yaw
    {
        get => _yaw;
        set
        {
            _yaw = value;
            RefreshOrbitPosition();
        }
    }

    public float Pitch
    {
        get => _pitch;
        set
        {
            _pitch = Math.Clamp(value, MinimumPitch, MaximumPitch);
            RefreshOrbitPosition();
        }
    }

    public float MoveSpeed { get; set; } = 8f;
    public float MouseSensitivity { get; set; } = 0.0035f;
    public float FieldOfViewRadians { get; set; } = MathF.PI / 3f;
    public float NearPlane { get; set; } = 0.05f;
    public float FarPlane { get; set; } = 1000f;

    public bool IsOrbiting { get; private set; }
    public Vector3 OrbitTarget => _orbitTarget;
    public float OrbitDistance => _orbitDistance;

    public Vector3 Forward
    {
        get
        {
            if (IsOrbiting)
                return Vector3.Normalize(_orbitTarget - Position);

            float cosPitch = MathF.Cos(Pitch);
            return Vector3.Normalize(new Vector3(
                MathF.Sin(Yaw) * cosPitch,
                MathF.Sin(Pitch),
                -MathF.Cos(Yaw) * cosPitch));
        }
    }

    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
    public Vector3 Up => Vector3.Normalize(Vector3.Cross(Right, Forward));

    public Matrix4x4 ViewMatrix => Matrix4x4.CreateLookAt(
        Position,
        IsOrbiting ? _orbitTarget : Position + Forward,
        Vector3.UnitY);

    /// <summary>Включает орбитальную камеру вокруг указанной точки.</summary>
    public void BeginOrbit(Vector3 target, float distance)
    {
        if (!IsFinite(target))
            throw new ArgumentOutOfRangeException(nameof(target));
        if (!float.IsFinite(distance) || distance <= 0f)
            throw new ArgumentOutOfRangeException(nameof(distance));

        _orbitTarget = target;
        _orbitDistance = Math.Clamp(distance, MinimumOrbitDistance, MaximumOrbitDistance);
        IsOrbiting = true;
        RefreshOrbitPosition();
    }

    /// <summary>Обновляет точку фокуса, не меняя дистанцию и углы камеры.</summary>
    public void SetOrbitTarget(Vector3 target)
    {
        if (!IsFinite(target))
            throw new ArgumentOutOfRangeException(nameof(target));

        _orbitTarget = target;
        RefreshOrbitPosition();
    }

    public void CreateProjectionGuard() { }

    public Matrix4x4 CreateProjection(float aspectRatio)
    {
        if (!float.IsFinite(aspectRatio) || aspectRatio <= 0f)
            throw new ArgumentOutOfRangeException(nameof(aspectRatio));

        return Matrix4x4.CreatePerspectiveFieldOfView(
            FieldOfViewRadians, aspectRatio, NearPlane, FarPlane);
    }

    /// <summary>Вращает свободную камеру или орбитальную камеру вокруг её точки фокуса.</summary>
    public void Rotate(float mouseDeltaX, float mouseDeltaY)
    {
        if (!float.IsFinite(mouseDeltaX) || !float.IsFinite(mouseDeltaY))
            return;

        _yaw += mouseDeltaX * MouseSensitivity;
        _pitch = Math.Clamp(_pitch - mouseDeltaY * MouseSensitivity, MinimumPitch, MaximumPitch);
        RefreshOrbitPosition();
    }

    /// <summary>Изменяет расстояние до точки фокуса. Положительное значение приближает камеру.</summary>
    public void Zoom(float scrollDelta)
    {
        if (!IsOrbiting || !float.IsFinite(scrollDelta) || scrollDelta == 0f)
            return;

        _orbitDistance = Math.Clamp(
            _orbitDistance * MathF.Exp(-scrollDelta * 0.16f),
            MinimumOrbitDistance,
            MaximumOrbitDistance);
        RefreshOrbitPosition();
    }

    /// <summary>Движение свободной камеры; в орбитальном режиме перемещает точку фокуса.</summary>
    public void Move(Vector3 localDirection, float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        if (localDirection.LengthSquared() > 1f)
            localDirection = Vector3.Normalize(localDirection);

        Vector3 horizontalForward = Vector3.Normalize(new Vector3(Forward.X, 0, Forward.Z));
        Vector3 movement = Right * localDirection.X +
                           Vector3.UnitY * localDirection.Y +
                           horizontalForward * localDirection.Z;
        movement *= MoveSpeed * deltaSeconds;

        if (IsOrbiting)
        {
            _orbitTarget += movement;
            RefreshOrbitPosition();
        }
        else
        {
            Position += movement;
        }
    }

    private void RefreshOrbitPosition()
    {
        if (!IsOrbiting)
            return;

        float cosPitch = MathF.Cos(_pitch);
        Vector3 forward = Vector3.Normalize(new Vector3(
            MathF.Sin(_yaw) * cosPitch,
            MathF.Sin(_pitch),
            -MathF.Cos(_yaw) * cosPitch));
        Position = _orbitTarget - forward * _orbitDistance;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
