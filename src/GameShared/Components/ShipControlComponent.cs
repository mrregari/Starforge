namespace GameShared.Components;

/// <summary>Последний авторитетно принятый сервером ввод управления кораблём.</summary>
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

/// <summary>Нормализованный ввод управления: тяга, тангаж, рыскание и крен.</summary>
public readonly record struct ShipControlState(
    float Throttle,
    float Pitch,
    float Yaw,
    float Roll)
{
    public static ShipControlState Neutral => default;

    public bool IsValid =>
        IsAxisValid(Throttle)
        && IsAxisValid(Pitch)
        && IsAxisValid(Yaw)
        && IsAxisValid(Roll);

    private static bool IsAxisValid(float value) =>
        float.IsFinite(value) && value >= -1f && value <= 1f;
}
