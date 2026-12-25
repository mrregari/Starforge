using Engine.Entities;

namespace GameShared.Components;

/// <summary>Авторитетный ресурсный запас астероида.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class AsteroidComponent : IComponent
{
    public const string DefaultResourceId = "iron_ore";
    public const int DefaultMaximumReserve = 500;

    public AsteroidComponent(
        string resourceId = DefaultResourceId,
        int maximumReserve = DefaultMaximumReserve,
        int? remainingReserve = null)
    {
        if (!IsValidResourceId(resourceId))
            throw new ArgumentException("Идентификатор ресурса астероида некорректен.", nameof(resourceId));
        if (maximumReserve <= 0 || maximumReserve > 1_000_000_000)
            throw new ArgumentOutOfRangeException(nameof(maximumReserve));

        int remaining = remainingReserve ?? maximumReserve;
        if (remaining < 0 || remaining > maximumReserve)
            throw new ArgumentOutOfRangeException(nameof(remainingReserve));

        ResourceId = resourceId;
        MaximumReserve = maximumReserve;
        RemainingReserve = remaining;
    }

    public string ResourceId { get; }
    public int MaximumReserve { get; }
    public int RemainingReserve { get; private set; }

    /// <summary>Извлекает не больше запрошенного и имеющегося остатка.</summary>
    public int Extract(int requestedUnits)
    {
        if (requestedUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedUnits));

        int extracted = Math.Min(requestedUnits, RemainingReserve);
        RemainingReserve -= extracted;
        return extracted;
    }

    public static bool IsValidResourceId(string? resourceId) =>
        !string.IsNullOrWhiteSpace(resourceId)
        && resourceId.Length <= 64
        && resourceId.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');
}
