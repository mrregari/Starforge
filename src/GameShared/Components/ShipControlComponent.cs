namespace GameShared.Components;

/// <summary>Последний авторитетно принятый сервером ввод управления кораблём.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData | Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class ShipControlComponent : Engine.Entities.IComponent
{
    public ShipControlState Input { get; private set; }

    public void SetInput(ShipControlState input)
    {
        if (!input.IsValid)
            throw new ArgumentOutOfRangeException(nameof(input), "Управление должно содержать конечные значения от -1 до 1.");

        Input = input;
    }
}

/// <summary>Нормализованный ввод: продольная, боковая и вертикальная тяга, а также вращение.</summary>
public readonly record struct ShipControlState(
    float Throttle,
    float Pitch,
    float Yaw,
    float Roll,
    float Strafe = 0f,
    float Vertical = 0f,
    float Brake = 0f)
{
    public static ShipControlState Neutral => default;

    public bool IsValid =>
        IsAxisValid(Throttle)
        && IsAxisValid(Pitch)
        && IsAxisValid(Yaw)
        && IsAxisValid(Roll)
        && IsAxisValid(Strafe)
        && IsAxisValid(Vertical)
        && float.IsFinite(Brake)
        && Brake >= 0f
        && Brake <= 1f;

    private static bool IsAxisValid(float value) =>
        float.IsFinite(value) && value >= -1f && value <= 1f;
}


/// <summary>Преобразует относительное движение мыши в ожидаемое направление поворота корабля.</summary>
public static class ShipMouseSteering
{
    private const float MouseSensitivity = 0.0025f;
    private const float MaximumAngularRate = 1.2f;

    /// <summary>
    /// Движение мыши вправо поворачивает нос вправо, движение вверх поднимает нос.
    /// Положительный yaw в System.Numerics вращает нос корабля влево, поэтому ось X мыши инвертируется.
    /// </summary>
    public static (float Pitch, float Yaw) FromRelativeMotion(
        float deltaX,
        float deltaY,
        float deltaSeconds)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY))
            return default;

        float frameTime = float.IsFinite(deltaSeconds) && deltaSeconds > 0f
            ? Math.Clamp(deltaSeconds, 1f / 240f, 1f / 15f)
            : 1f / 60f;

        float scale = MouseSensitivity / frameTime / MaximumAngularRate;
        float yaw = Math.Clamp(-deltaX * scale, -1f, 1f);
        float pitch = Math.Clamp(-deltaY * scale, -1f, 1f);
        return (pitch, yaw);
    }
}
