using System.Numerics;

namespace Starforge.Client;

/// <summary>
/// Преобразует движение мыши в желаемый мировой курс и автоматически доворачивает корабль.
/// Это не прямое управление соплами: результатом являются нормализованные команды ориентации,
/// которые серверный allocator распределяет между установленными двигателями.
/// </summary>
public sealed class ShipAimController
{
    private const float MouseSensitivity = 0.0025f;
    private const float MaximumPitch = 1.48f;
    private const float ProportionalGain = 2.8f;
    private const float DerivativeGain = 1.65f;
    private const float AimDeadZone = 0.0015f;
    private const float AngularVelocityDeadZone = 0.002f;

    private float _targetYaw;
    private float _targetPitch;
    private Quaternion _previousRotation = Quaternion.Identity;
    private bool _initialized;
    private bool _hasPreviousRotation;

    public float TargetYaw => _targetYaw;
    public float TargetPitch => _targetPitch;

    public Vector3 TargetDirection
    {
        get
        {
            float cosPitch = MathF.Cos(_targetPitch);
            return Vector3.Normalize(new Vector3(
                MathF.Sin(_targetYaw) * cosPitch,
                MathF.Sin(_targetPitch),
                -MathF.Cos(_targetYaw) * cosPitch));
        }
    }

    /// <summary>Сбрасывает курс на текущее направление носа корабля.</summary>
    public void Reset(Quaternion currentRotation)
    {
        currentRotation = NormalizeRotation(currentRotation);
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, currentRotation);
        _targetYaw = MathF.Atan2(forward.X, -forward.Z);
        _targetPitch = Math.Clamp(MathF.Asin(Math.Clamp(forward.Y, -1f, 1f)), -MaximumPitch, MaximumPitch);
        _previousRotation = currentRotation;
        _initialized = true;
        _hasPreviousRotation = true;
    }

    /// <summary>Задаёт абсолютное мировое направление прицеливания, например по экранному лучу камеры.</summary>
    public void SetTargetDirection(Vector3 worldDirection)
    {
        if (!float.IsFinite(worldDirection.X) || !float.IsFinite(worldDirection.Y)
            || !float.IsFinite(worldDirection.Z) || worldDirection.LengthSquared() < 1e-8f)
            return;

        worldDirection = Vector3.Normalize(worldDirection);
        _targetYaw = MathF.Atan2(worldDirection.X, -worldDirection.Z);
        _targetPitch = Math.Clamp(
            MathF.Asin(Math.Clamp(worldDirection.Y, -1f, 1f)),
            -MaximumPitch,
            MaximumPitch);
    }

    /// <summary>
    /// Обновляет целевой курс относительным движением мыши и рассчитывает PD-команду
    /// по угловой ошибке и фактической угловой скорости, чтобы корабль не бесконечно раскручивался.
    /// </summary>
    public (float Pitch, float Yaw) Update(
        Quaternion currentRotation,
        float mouseDeltaX,
        float mouseDeltaY,
        float deltaSeconds)
    {
        currentRotation = NormalizeRotation(currentRotation);
        if (!_initialized)
            Reset(currentRotation);

        if (float.IsFinite(mouseDeltaX) && float.IsFinite(mouseDeltaY))
        {
            _targetYaw = MathF.IEEERemainder(
                _targetYaw + Math.Clamp(mouseDeltaX, -500f, 500f) * MouseSensitivity,
                MathF.Tau);
            _targetPitch = Math.Clamp(
                _targetPitch - Math.Clamp(mouseDeltaY, -500f, 500f) * MouseSensitivity,
                -MaximumPitch,
                MaximumPitch);
        }

        float safeDelta = float.IsFinite(deltaSeconds)
            ? Math.Clamp(deltaSeconds, 1f / 240f, 0.1f)
            : 1f / 60f;

        Vector3 currentForward = Vector3.Transform(-Vector3.UnitZ, currentRotation);
        Vector3 desiredForward = TargetDirection;
        float dot = Math.Clamp(Vector3.Dot(currentForward, desiredForward), -1f, 1f);
        Vector3 cross = Vector3.Cross(currentForward, desiredForward);
        float crossLength = cross.Length();
        float angle = MathF.Atan2(crossLength, dot);

        Vector3 worldError;
        if (crossLength > 1e-6f)
        {
            worldError = cross * (angle / crossLength);
        }
        else if (dot < 0f)
        {
            // При развороте почти на 180° выбираем однозначную ось тангажа.
            Vector3 pitchAxis = Vector3.Transform(Vector3.UnitX, currentRotation);
            worldError = pitchAxis * MathF.PI;
        }
        else
        {
            worldError = Vector3.Zero;
        }

        Quaternion inverseRotation = Quaternion.Inverse(currentRotation);
        Vector3 localError = Vector3.Transform(worldError, inverseRotation);
        Vector3 localAngularVelocity = EstimateLocalAngularVelocity(
            currentRotation,
            inverseRotation,
            safeDelta);

        if (localError.LengthSquared() < AimDeadZone * AimDeadZone
            && localAngularVelocity.LengthSquared() < AngularVelocityDeadZone * AngularVelocityDeadZone)
        {
            _previousRotation = currentRotation;
            _hasPreviousRotation = true;
            return (0f, 0f);
        }

        Vector3 requestedControl = localError * ProportionalGain
            - localAngularVelocity * DerivativeGain;

        _previousRotation = currentRotation;
        _hasPreviousRotation = true;

        return (
            Math.Clamp(requestedControl.X, -1f, 1f),
            Math.Clamp(requestedControl.Y, -1f, 1f));
    }

    /// <summary>
    /// Calculates all three local orientation controls against the camera's full target rotation.
    /// Unlike forward-vector aiming this also steers hull roll toward the camera's own horizon.
    /// </summary>
    public (float Pitch, float Yaw, float Roll) UpdateOrientation(
        Quaternion currentRotation,
        Quaternion desiredRotation,
        float deltaSeconds)
    {
        currentRotation = NormalizeRotation(currentRotation);
        desiredRotation = NormalizeRotation(desiredRotation);
        if (!_initialized)
            Reset(currentRotation);

        float safeDelta = float.IsFinite(deltaSeconds)
            ? Math.Clamp(deltaSeconds, 1f / 240f, 0.1f)
            : 1f / 60f;

        Quaternion inverseRotation = Quaternion.Inverse(currentRotation);
        Quaternion worldDelta = Quaternion.Normalize(
            Quaternion.Multiply(desiredRotation, inverseRotation));

        // q and -q represent the same orientation; use the shortest rotation.
        if (worldDelta.W < 0f)
        {
            worldDelta = new Quaternion(
                -worldDelta.X, -worldDelta.Y, -worldDelta.Z, -worldDelta.W);
        }

        Vector3 axis = new(worldDelta.X, worldDelta.Y, worldDelta.Z);
        float axisLength = axis.Length();
        Vector3 worldError = Vector3.Zero;
        if (float.IsFinite(axisLength) && axisLength > 1e-6f)
        {
            float angle = 2f * MathF.Atan2(
                axisLength, Math.Clamp(worldDelta.W, -1f, 1f));
            worldError = axis / axisLength * angle;
        }

        Vector3 localError = Vector3.Transform(worldError, inverseRotation);
        Vector3 localAngularVelocity = EstimateLocalAngularVelocity(
            currentRotation, inverseRotation, safeDelta);

        if (localError.LengthSquared() < AimDeadZone * AimDeadZone
            && localAngularVelocity.LengthSquared() < AngularVelocityDeadZone * AngularVelocityDeadZone)
        {
            _previousRotation = currentRotation;
            _hasPreviousRotation = true;
            return (0f, 0f, 0f);
        }

        Vector3 requestedControl = localError * ProportionalGain
            - localAngularVelocity * DerivativeGain;

        _previousRotation = currentRotation;
        _hasPreviousRotation = true;

        return (
            Math.Clamp(requestedControl.X, -1f, 1f),
            Math.Clamp(requestedControl.Y, -1f, 1f),
            Math.Clamp(requestedControl.Z, -1f, 1f));
    }

    private Vector3 EstimateLocalAngularVelocity(
        Quaternion currentRotation,
        Quaternion inverseCurrentRotation,
        float deltaSeconds)
    {
        if (!_hasPreviousRotation)
            return Vector3.Zero;

        Quaternion deltaRotation = Quaternion.Normalize(
            currentRotation * Quaternion.Inverse(_previousRotation));

        // q и -q описывают один поворот; выбираем кратчайшую дугу.
        if (deltaRotation.W < 0f)
        {
            deltaRotation = new Quaternion(
                -deltaRotation.X,
                -deltaRotation.Y,
                -deltaRotation.Z,
                -deltaRotation.W);
        }

        Vector3 axis = new(deltaRotation.X, deltaRotation.Y, deltaRotation.Z);
        float axisLength = axis.Length();
        if (!float.IsFinite(axisLength) || axisLength < 1e-6f)
            return Vector3.Zero;

        float angle = 2f * MathF.Atan2(axisLength, Math.Clamp(deltaRotation.W, -1f, 1f));
        Vector3 worldAngularVelocity = axis / axisLength * (angle / deltaSeconds);
        return Vector3.Transform(worldAngularVelocity, inverseCurrentRotation);
    }

    private static Quaternion NormalizeRotation(Quaternion rotation)
    {
        float lengthSquared = rotation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            return Quaternion.Identity;

        return Quaternion.Normalize(rotation);
    }
}
