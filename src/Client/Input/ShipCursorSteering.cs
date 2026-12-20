namespace Starforge.Client;

/// <summary>Преобразует абсолютное положение свободного курсора в пропорциональные команды поворота.</summary>
public static class ShipCursorSteering
{
    /// <summary>Мёртвая зона в доле половины размера окна.</summary>
    public const float DefaultDeadZone = 0.04f;

    /// <summary>
    /// Центральная точка экрана означает отсутствие команды. Чем дальше курсор от центра,
    /// тем выше нормализованная команда углового поворота. Курсор не перемещается вслед за кораблём.
    /// </summary>
    public static (float Pitch, float Yaw) FromCursorPosition(
        float cursorX,
        float cursorY,
        float viewportWidth,
        float viewportHeight,
        float deadZone = DefaultDeadZone)
    {
        if (!float.IsFinite(cursorX) || !float.IsFinite(cursorY)
            || !float.IsFinite(viewportWidth) || !float.IsFinite(viewportHeight)
            || viewportWidth <= 0f || viewportHeight <= 0f
            || !float.IsFinite(deadZone) || deadZone < 0f || deadZone >= 1f)
            return default;

        float horizontal = Math.Clamp(
            (cursorX - viewportWidth * 0.5f) / (viewportWidth * 0.5f),
            -1f,
            1f);
        float vertical = Math.Clamp(
            (viewportHeight * 0.5f - cursorY) / (viewportHeight * 0.5f),
            -1f,
            1f);

        // Положительный yaw вращает нос влево в локальных осях Starforge.
        return (ApplyDeadZone(vertical, deadZone), -ApplyDeadZone(horizontal, deadZone));
    }

    private static float ApplyDeadZone(float value, float deadZone)
    {
        float magnitude = MathF.Abs(value);
        if (magnitude <= deadZone)
            return 0f;

        float remapped = (magnitude - deadZone) / (1f - deadZone);
        return MathF.CopySign(Math.Clamp(remapped, 0f, 1f), value);
    }
}
