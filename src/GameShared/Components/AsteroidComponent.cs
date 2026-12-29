using Engine.Entities;

namespace GameShared.Components;

/// <summary>Авторитетная целостность каменной оболочки и отдельный запас руды астероида.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class AsteroidComponent : IComponent
{
    public const string DefaultResourceId = "iron_ore";
    public const int DefaultMaximumReserve = 500;
    public const int DefaultMaximumIntegrity = 100;
    public const float FracturedScaleMultiplier = 0.55f;

    public AsteroidComponent(
        string resourceId = DefaultResourceId,
        int maximumReserve = DefaultMaximumReserve,
        int? remainingReserve = null,
        int maximumIntegrity = DefaultMaximumIntegrity,
        int? remainingIntegrity = null)
    {
        if (!IsValidResourceId(resourceId))
            throw new ArgumentException("Идентификатор ресурса астероида некорректен.", nameof(resourceId));
        if (maximumReserve <= 0 || maximumReserve > 1_000_000_000)
            throw new ArgumentOutOfRangeException(nameof(maximumReserve));

        int remaining = remainingReserve ?? maximumReserve;
        if (remaining < 0 || remaining > maximumReserve)
            throw new ArgumentOutOfRangeException(nameof(remainingReserve));
        if (maximumIntegrity <= 0 || maximumIntegrity > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(maximumIntegrity));

        int integrity = remainingIntegrity ?? maximumIntegrity;
        if (integrity < 0 || integrity > maximumIntegrity)
            throw new ArgumentOutOfRangeException(nameof(remainingIntegrity));

        ResourceId = resourceId;
        MaximumReserve = maximumReserve;
        RemainingReserve = remaining;
        MaximumIntegrity = maximumIntegrity;
        RemainingIntegrity = integrity;
    }

    public string ResourceId { get; }
    public int MaximumReserve { get; }
    public int RemainingReserve { get; private set; }
    public int MaximumIntegrity { get; }
    public int RemainingIntegrity { get; private set; }
    public bool IsFractured => RemainingIntegrity == 0;

    /// <summary>Извлекает не больше запрошенного и имеющегося остатка руды.</summary>
    public int Extract(int requestedUnits)
    {
        if (requestedUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedUnits));

        int extracted = Math.Min(requestedUnits, RemainingReserve);
        RemainingReserve -= extracted;
        return extracted;
    }

    /// <summary>
    /// Попадание уменьшает целостность оболочки, но не расходует рудный запас.
    /// Возвращает true, когда оболочка разрушена.
    /// </summary>
    public bool ApplyImpactDamage(float damage)
    {
        if (!float.IsFinite(damage) || damage <= 0f || damage > 100_000f)
            throw new ArgumentOutOfRangeException(nameof(damage));

        if (IsFractured)
            return true;

        int appliedDamage = Math.Max(1, (int)Math.Ceiling(damage));
        RemainingIntegrity = Math.Max(0, RemainingIntegrity - appliedDamage);
        return IsFractured;
    }

    public static bool IsValidResourceId(string? resourceId) =>
        !string.IsNullOrWhiteSpace(resourceId)
        && resourceId.Length <= 64
        && resourceId.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');
}
