using Engine.Entities;

namespace GameShared.Components;

/// <summary>Краткоживущий серверный эффект выстрела/попадания, реплицируемый как обычная ECS-сущность.</summary>
public enum CombatEffectKind
{
    MuzzleFlash,
    ProjectileImpact
}

[ComponentStatePolicy(ComponentStatePolicy.PrototypeData | ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Replicated)]
public sealed class CombatEffectComponent : IComponent
{
    public CombatEffectComponent(CombatEffectKind kind, float lifetimeSeconds)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (!float.IsFinite(lifetimeSeconds) || lifetimeSeconds is < 0.05f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(lifetimeSeconds));

        Kind = kind;
        RemainingLifetimeSeconds = lifetimeSeconds;
    }

    public CombatEffectKind Kind { get; }
    public float RemainingLifetimeSeconds { get; private set; }

    /// <summary>Обновляет lifetime на серверном fixed tick; true означает, что эффект ещё жив.</summary>
    public bool Advance(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        RemainingLifetimeSeconds = Math.Max(0f, RemainingLifetimeSeconds - deltaSeconds);
        return RemainingLifetimeSeconds > 1e-5f;
    }
}
