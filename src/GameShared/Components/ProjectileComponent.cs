using System.Numerics;
using Engine.Entities;

namespace GameShared.Components;

/// <summary>
/// Runtime state of a server-authoritative ballistic projectile.
/// The component is intentionally transient and is never written to sector snapshots.
/// </summary>
[ComponentStatePolicy(ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Replicated)]
public sealed class ProjectileComponent : IComponent
{
    private const float MinimumLifetimeSeconds = 0.05f;
    private const float MaximumLifetimeSeconds = 15f;

    public ProjectileComponent(
        long shooterEntityId,
        Guid shooterPlayerId,
        long weaponInstanceId,
        int weaponGroup,
        float damage,
        float maximumRange,
        float maximumLifetimeSeconds,
        Vector3 initialPosition)
    {
        if (shooterEntityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(shooterEntityId));
        if (shooterPlayerId == Guid.Empty)
            throw new ArgumentException("PlayerId снаряда не может быть пустым.", nameof(shooterPlayerId));
        if (weaponInstanceId <= 0)
            throw new ArgumentOutOfRangeException(nameof(weaponInstanceId));
        if (weaponGroup is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(weaponGroup));
        if (!float.IsFinite(damage) || damage <= 0f || damage > 100_000f)
            throw new ArgumentOutOfRangeException(nameof(damage));
        if (!float.IsFinite(maximumRange) || maximumRange <= 0f || maximumRange > 100_000f)
            throw new ArgumentOutOfRangeException(nameof(maximumRange));
        if (!float.IsFinite(maximumLifetimeSeconds)
            || maximumLifetimeSeconds < MinimumLifetimeSeconds
            || maximumLifetimeSeconds > MaximumLifetimeSeconds)
            throw new ArgumentOutOfRangeException(nameof(maximumLifetimeSeconds));
        if (!IsFinite(initialPosition))
            throw new ArgumentOutOfRangeException(nameof(initialPosition));

        ShooterEntityId = shooterEntityId;
        ShooterPlayerId = shooterPlayerId;
        WeaponInstanceId = weaponInstanceId;
        WeaponGroup = weaponGroup;
        Damage = damage;
        RemainingRange = maximumRange;
        RemainingLifetimeSeconds = maximumLifetimeSeconds;
        LastProcessedPosition = initialPosition;
    }

    public long ShooterEntityId { get; }
    public Guid ShooterPlayerId { get; }
    public long WeaponInstanceId { get; }
    public int WeaponGroup { get; }
    public float Damage { get; }
    public float RemainingRange { get; private set; }
    public float RemainingLifetimeSeconds { get; private set; }
    public Vector3 LastProcessedPosition { get; private set; }

    /// <summary>
    /// Converts the physics-integrated transform into a finite swept segment.
    /// The segment is clipped to remaining range and lifetime to avoid overshooting either.
    /// </summary>
    public ProjectileStep Advance(Vector3 integratedPosition, float deltaSeconds)
    {
        if (!IsFinite(integratedPosition))
            throw new ArgumentOutOfRangeException(nameof(integratedPosition));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        Vector3 origin = LastProcessedPosition;
        Vector3 displacement = integratedPosition - origin;
        float requestedDistance = displacement.Length();
        if (!float.IsFinite(requestedDistance))
            throw new InvalidOperationException("Снаряд получил некорректное перемещение.");

        Vector3 direction = requestedDistance > 1e-8f
            ? displacement / requestedDistance
            : Vector3.Zero;

        float lifetimeFraction = deltaSeconds <= 1e-8f
            ? 0f
            : Math.Clamp(RemainingLifetimeSeconds / deltaSeconds, 0f, 1f);
        float lifetimeDistance = requestedDistance * lifetimeFraction;
        float distance = Math.Min(requestedDistance, Math.Min(lifetimeDistance, RemainingRange));
        Vector3 endPosition = origin + direction * distance;

        RemainingRange = Math.Max(0f, RemainingRange - distance);
        RemainingLifetimeSeconds = Math.Max(0f, RemainingLifetimeSeconds - deltaSeconds);
        LastProcessedPosition = endPosition;

        bool expired = RemainingRange <= 1e-5f || RemainingLifetimeSeconds <= 1e-5f;
        return new ProjectileStep(origin, direction, distance, endPosition, expired);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

/// <summary>Один swept segment снаряда за фиксированный шаг симуляции.</summary>
public readonly record struct ProjectileStep(
    Vector3 Origin,
    Vector3 Direction,
    float Distance,
    Vector3 EndPosition,
    bool Expired);
