using System.Numerics;

namespace Engine.World;

/// <summary>
/// Физические габариты одного экземпляра блока. Размеры задаются в метрах и могут быть дробными;
/// отдельные прототипы для 1×1, 0.25×0.25 и других масштабов не требуются.
/// </summary>
public readonly record struct BlockDimensions
{
    /// <summary>Минимальный размер блока по любой оси — один сантиметр.</summary>
    public const float MinimumSupportedDimension = 0.01f;

    /// <summary>Защитный предел числовой геометрии движка по одной оси.</summary>
    public const float MaximumSupportedDimension = 1_000_000f;

    public BlockDimensions(Vector3 value)
    {
        if (!IsSupported(value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                $"Размеры блока должны быть конечными и находиться в диапазоне {MinimumSupportedDimension}..{MaximumSupportedDimension} м по каждой оси.");
        }

        Value = value;
    }

    public Vector3 Value { get; }
    public float X => Value.X;
    public float Y => Value.Y;
    public float Z => Value.Z;

    /// <summary>Объём в кубических метрах с расчётом в double для снижения риска переполнения.</summary>
    public double Volume => (double)X * Y * Z;

    public static BlockDimensions Unit => new(Vector3.One);

    public bool IsValid => IsSupported(Value);

    public static bool IsSupported(Vector3 value) =>
        IsSupportedAxis(value.X)
        && IsSupportedAxis(value.Y)
        && IsSupportedAxis(value.Z);

    public static bool TryCreate(Vector3 value, out BlockDimensions dimensions)
    {
        if (!IsSupported(value))
        {
            dimensions = default;
            return false;
        }

        dimensions = new BlockDimensions(value);
        return true;
    }

    private static bool IsSupportedAxis(float value) =>
        float.IsFinite(value)
        && value >= MinimumSupportedDimension
        && value <= MaximumSupportedDimension;
}
