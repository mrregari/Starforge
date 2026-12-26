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
    private Vector3 _viewUpDirection = Vector3.UnitY;
    private Quaternion _orientation = Quaternion.Identity;
    private bool _useExplicitOrientation;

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

    /// <summary>Скорость поворота камеры к мировому направлению прицеливания, в 1/с.</summary>
    public float FollowResponsiveness { get; set; } = 11f;

    /// <summary>Скорость сглаженного сопровождения позиции корабля, в 1/с.</summary>
    public float TargetFollowResponsiveness { get; set; } = 10f;

    /// <summary>Скорость, с которой камера подстраивает свой верх под нормаль корабля, в 1/с.</summary>
    public float ViewUpFollowResponsiveness { get; set; } = 10f;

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
            if (_useExplicitOrientation)
                return Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, _orientation));

            if (IsOrbiting)
                return Vector3.Normalize(_orbitTarget - Position);

            float cosPitch = MathF.Cos(Pitch);
            return Vector3.Normalize(new Vector3(
                MathF.Sin(Yaw) * cosPitch,
                MathF.Sin(Pitch),
                -MathF.Cos(Yaw) * cosPitch));
        }
    }

    /// <summary>Полная ориентация камеры; в игровом полёте задаёт независимый локальный горизонт.</summary>
    public Quaternion Orientation => _orientation;

    /// <summary>Верх камеры: собственная локальная нормаль в режиме полёта или заданный up в редакторе.</summary>
    public Vector3 Up => _useExplicitOrientation
        ? Vector3.Normalize(Vector3.Transform(Vector3.UnitY, _orientation))
        : GetViewUp(Forward);

    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Forward, Up));

    public Matrix4x4 ViewMatrix => Matrix4x4.CreateLookAt(
        Position,
        IsOrbiting ? _orbitTarget : Position + Forward,
        Up);

    /// <summary>
    /// Задаёт полную ориентацию камеры. В отличие от мировых yaw/pitch, quaternion не имеет
    /// полюсного ограничения: обзор может проходить через вертикаль и продолжать полный оборот.
    /// </summary>
    public void SetOrientation(Quaternion orientation)
    {
        float lengthSquared = orientation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-10f)
            return;

        _orientation = Quaternion.Normalize(orientation);
        _useExplicitOrientation = true;
        RefreshOrbitPosition();
    }

    /// <summary>Мгновенно задаёт опорный верх камеры, например при входе в полёт.</summary>
    public void SetViewUpDirection(Vector3 worldUp)
    {
        if (!IsFinite(worldUp) || worldUp.LengthSquared() < 1e-10f)
            return;

        _viewUpDirection = Vector3.Normalize(worldUp);
    }

    /// <summary>
    /// Плавно поворачивает верх камеры вслед за нормалью корабля, не меняя направление взгляда.
    /// Это позволяет кораблю крениться вместе с камерой, не сдвигая экранный прицел.
    /// </summary>
    public void FollowViewUpDirection(Vector3 worldUp, float deltaSeconds)
    {
        if (!IsFinite(worldUp) || worldUp.LengthSquared() < 1e-10f
            || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0f
            || !float.IsFinite(ViewUpFollowResponsiveness) || ViewUpFollowResponsiveness <= 0f)
            return;

        Vector3 targetUp = Vector3.Normalize(worldUp);
        float blend = 1f - MathF.Exp(-ViewUpFollowResponsiveness * deltaSeconds);
        float dot = Math.Clamp(Vector3.Dot(_viewUpDirection, targetUp), -1f, 1f);

        if (dot > 0.9995f)
        {
            _viewUpDirection = Vector3.Normalize(Vector3.Lerp(_viewUpDirection, targetUp, blend));
            return;
        }

        Vector3 axis = Vector3.Cross(_viewUpDirection, targetUp);
        float axisLength = axis.Length();
        if (axisLength < 1e-6f)
        {
            // При развороте нормали ровно на 180° выбираем ось, не параллельную текущему верху.
            axis = Vector3.Cross(_viewUpDirection, Forward);
            axisLength = axis.Length();
            if (axisLength < 1e-6f)
            {
                axis = Vector3.Cross(_viewUpDirection, Vector3.UnitX);
                axisLength = axis.Length();
            }
        }

        if (axisLength < 1e-6f || !float.IsFinite(axisLength))
            return;

        float angle = MathF.Acos(dot) * blend;
        Quaternion rotation = Quaternion.CreateFromAxisAngle(axis / axisLength, angle);
        Vector3 nextUp = Vector3.Transform(_viewUpDirection, rotation);
        if (IsFinite(nextUp) && nextUp.LengthSquared() > 1e-10f)
            _viewUpDirection = Vector3.Normalize(nextUp);
    }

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

    /// <summary>Обновляет точку фокуса без сглаживания; подходит для редактора и точного позиционирования.</summary>
    public void SetOrbitTarget(Vector3 target)
    {
        if (!IsFinite(target))
            throw new ArgumentOutOfRangeException(nameof(target));

        _orbitTarget = target;
        RefreshOrbitPosition();
    }

    /// <summary>Плавно сопровождает движущуюся цель, сохраняя текущие углы и дистанцию камеры.</summary>
    public void FollowTarget(Vector3 target, float deltaSeconds)
    {
        if (!IsOrbiting || !IsFinite(target)
            || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0f
            || !float.IsFinite(TargetFollowResponsiveness) || TargetFollowResponsiveness <= 0f)
            return;

        float blend = 1f - MathF.Exp(-TargetFollowResponsiveness * deltaSeconds);
        _orbitTarget = Vector3.Lerp(_orbitTarget, target, blend);
        RefreshOrbitPosition();
    }

    /// <summary>
    /// Создаёт луч из позиции курсора в координатах окна.
    /// Использует ту же Vulkan-проекцию (с переворотом Y), что и рендерер.
    /// Координата (0,0) соответствует левому верхнему углу окна.
    /// </summary>
    public bool TryCreateScreenRay(
        float cursorX,
        float cursorY,
        float viewportWidth,
        float viewportHeight,
        out Vector3 origin,
        out Vector3 direction)
    {
        origin = Position;
        direction = Forward;

        if (!float.IsFinite(cursorX) || !float.IsFinite(cursorY)
            || !float.IsFinite(viewportWidth) || !float.IsFinite(viewportHeight)
            || viewportWidth <= 0f || viewportHeight <= 0f
            || cursorX < 0f || cursorX > viewportWidth
            || cursorY < 0f || cursorY > viewportHeight)
            return false;

        Matrix4x4 projection = CreateProjection(viewportWidth / viewportHeight);
        projection.M22 *= -1f;
        Matrix4x4 viewProjection = ViewMatrix * projection;
        if (!Matrix4x4.Invert(viewProjection, out Matrix4x4 inverseViewProjection))
            return false;

        float ndcX = cursorX / viewportWidth * 2f - 1f;
        // GLFW сообщает начало координат слева сверху; Vulkan после M22=-M22 использует тот же Y-направленный диапазон.
        float ndcY = cursorY / viewportHeight * 2f - 1f;

        if (!TryUnproject(ndcX, ndcY, 1f, inverseViewProjection, out Vector3 farPoint))
            return false;

        Vector3 ray = farPoint - Position;
        float lengthSquared = ray.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            return false;

        direction = ray / MathF.Sqrt(lengthSquared);
        return IsFinite(direction);
    }

    /// <summary>Проецирует мировое направление на экран; подходит для world-anchored прицела.</summary>
    public bool TryProjectDirectionToScreen(
        Vector3 worldDirection,
        float viewportWidth,
        float viewportHeight,
        out Vector2 screenPosition)
    {
        screenPosition = default;
        float directionLengthSquared = worldDirection.LengthSquared();
        if (!IsFinite(worldDirection)
            || !float.IsFinite(directionLengthSquared) || directionLengthSquared < 1e-12f
            || !float.IsFinite(viewportWidth) || !float.IsFinite(viewportHeight)
            || viewportWidth <= 0f || viewportHeight <= 0f)
            return false;

        Vector3 point = Position
            + worldDirection / MathF.Sqrt(directionLengthSquared) * Math.Clamp(_orbitDistance, 1f, 100f);
        Matrix4x4 projection = CreateProjection(viewportWidth / viewportHeight);
        projection.M22 *= -1f;
        Matrix4x4 viewProjection = ViewMatrix * projection;
        Vector4 clip = Vector4.Transform(new Vector4(point, 1f), viewProjection);
        if (!float.IsFinite(clip.W) || clip.W <= 1e-6f)
            return false;

        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        if (!float.IsFinite(ndcX) || !float.IsFinite(ndcY)
            || ndcX < -1f || ndcX > 1f || ndcY < -1f || ndcY > 1f)
            return false;

        screenPosition = new Vector2(
            (ndcX + 1f) * 0.5f * viewportWidth,
            (ndcY + 1f) * 0.5f * viewportHeight);
        return float.IsFinite(screenPosition.X) && float.IsFinite(screenPosition.Y);
    }

    private static bool TryUnproject(
        float x,
        float y,
        float z,
        Matrix4x4 inverseViewProjection,
        out Vector3 worldPosition)
    {
        Vector4 homogeneous = Vector4.Transform(new Vector4(x, y, z, 1f), inverseViewProjection);
        if (!float.IsFinite(homogeneous.W) || MathF.Abs(homogeneous.W) < 1e-8f)
        {
            worldPosition = default;
            return false;
        }

        float inverseW = 1f / homogeneous.W;
        worldPosition = new Vector3(
            homogeneous.X * inverseW,
            homogeneous.Y * inverseW,
            homogeneous.Z * inverseW);
        return IsFinite(worldPosition);
    }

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

        if (_useExplicitOrientation)
        {
            // Mouse look rotates around the camera's own up/right axes. There is no world-horizon
            // clamp, so moving through either pole does not stop or invert the camera controls.
            float yawDelta = -Math.Clamp(mouseDeltaX, -2000f, 2000f) * MouseSensitivity;
            float pitchDelta = -Math.Clamp(mouseDeltaY, -2000f, 2000f) * MouseSensitivity;
            if (yawDelta != 0f)
            {
                Quaternion yaw = Quaternion.CreateFromAxisAngle(Up, yawDelta);
                _orientation = Quaternion.Normalize(Quaternion.Multiply(yaw, _orientation));
            }

            if (pitchDelta != 0f)
            {
                Quaternion pitch = Quaternion.CreateFromAxisAngle(Right, pitchDelta);
                _orientation = Quaternion.Normalize(Quaternion.Multiply(pitch, _orientation));
            }

            RefreshOrbitPosition();
            return;
        }

        _yaw += mouseDeltaX * MouseSensitivity;
        _pitch = Math.Clamp(_pitch - mouseDeltaY * MouseSensitivity, MinimumPitch, MaximumPitch);
        RefreshOrbitPosition();
    }

    /// <summary>Вращает независимый горизонт камеры вокруг направления взгляда.</summary>
    public void RollAroundForward(float angleRadians)
    {
        if (!_useExplicitOrientation || !float.IsFinite(angleRadians) || MathF.Abs(angleRadians) < 1e-8f)
            return;

        Quaternion roll = Quaternion.CreateFromAxisAngle(Forward, angleRadians);
        _orientation = Quaternion.Normalize(Quaternion.Multiply(roll, _orientation));
        RefreshOrbitPosition();
    }

    /// <summary>
    /// Плавно подводит орбитальную камеру к заданному мировому направлению. Используется вместо жёсткого
    /// присваивания Yaw/Pitch: камера сохраняет инерцию и не телепортируется к цели.
    /// </summary>
    public void FollowOrientation(float targetYaw, float targetPitch, float deltaSeconds)
    {
        if (!float.IsFinite(targetYaw) || !float.IsFinite(targetPitch)
            || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        if (!float.IsFinite(FollowResponsiveness) || FollowResponsiveness <= 0f)
            return;

        // Экспоненциальное сглаживание не зависит от частоты кадров.
        float blend = 1f - MathF.Exp(-FollowResponsiveness * deltaSeconds);
        float yawDelta = MathF.IEEERemainder(targetYaw - _yaw, MathF.Tau);

        _yaw += yawDelta * blend;
        _pitch = Math.Clamp(
            _pitch + (targetPitch - _pitch) * blend,
            MinimumPitch,
            MaximumPitch);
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

        Vector3 forward;
        if (_useExplicitOrientation)
        {
            forward = Forward;
        }
        else
        {
            float cosPitch = MathF.Cos(_pitch);
            forward = Vector3.Normalize(new Vector3(
                MathF.Sin(_yaw) * cosPitch,
                MathF.Sin(_pitch),
                -MathF.Cos(_yaw) * cosPitch));
        }

        Position = _orbitTarget - forward * _orbitDistance;
    }

    private Vector3 GetViewUp(Vector3 forward)
    {
        Vector3 up = _viewUpDirection - forward * Vector3.Dot(_viewUpDirection, forward);
        float lengthSquared = up.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-8f)
        {
            // Fallback нужен только когда взгляд почти параллелен нормали корабля.
            Vector3 fallback = MathF.Abs(forward.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitZ;
            up = fallback - forward * Vector3.Dot(fallback, forward);
            lengthSquared = up.LengthSquared();
        }

        return lengthSquared > 1e-10f && float.IsFinite(lengthSquared)
            ? up / MathF.Sqrt(lengthSquared)
            : Vector3.UnitY;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
