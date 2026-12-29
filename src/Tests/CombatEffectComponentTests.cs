using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class CombatEffectComponentTests
{
    [Fact]
    public void CombatEffectComponent_ExpiresOnlyAfterConfiguredLifetime()
    {
        var effect = new CombatEffectComponent(
            CombatEffectKind.MuzzleFlash,
            lifetimeSeconds: 0.18f);

        Assert.Equal(CombatEffectKind.MuzzleFlash, effect.Kind);
        Assert.True(effect.Advance(0.05f));
        Assert.Equal(0.13f, effect.RemainingLifetimeSeconds, 3);
        Assert.True(effect.Advance(0.12f));
        Assert.False(effect.Advance(0.02f));
        Assert.Equal(0f, effect.RemainingLifetimeSeconds);
    }

    [Fact]
    public void CombatEffectComponent_RejectsInvalidKindAndLifetime()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CombatEffectComponent((CombatEffectKind)99, 0.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CombatEffectComponent(CombatEffectKind.ProjectileImpact, 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CombatEffectComponent(CombatEffectKind.ProjectileImpact, 2.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CombatEffectComponent(CombatEffectKind.ProjectileImpact, float.NaN));
    }

    [Fact]
    public void CombatEffectPrototypes_LoadAsRuntimeReplicatedEntities()
    {
        GameContent content = ContentLoader.Load();
        Entity muzzleFlash = content.CreateEntityManager().Spawn("effect_muzzle_flash");
        Entity impact = content.CreateEntityManager().Spawn("effect_projectile_impact");
        Entity miningBeam = content.CreateEntityManager().Spawn("effect_mining_beam");

        CombatEffectComponent muzzle = muzzleFlash.GetComponent<CombatEffectComponent>();
        CombatEffectComponent hit = impact.GetComponent<CombatEffectComponent>();
        CombatEffectComponent beam = miningBeam.GetComponent<CombatEffectComponent>();

        Assert.Equal(CombatEffectKind.MuzzleFlash, muzzle.Kind);
        Assert.Equal(CombatEffectKind.ProjectileImpact, hit.Kind);
        Assert.Equal(CombatEffectKind.MiningBeam, beam.Kind);
        Assert.Equal(0.18f, muzzle.RemainingLifetimeSeconds);
        Assert.Equal(0.28f, hit.RemainingLifetimeSeconds);
        Assert.Equal(0.24f, beam.RemainingLifetimeSeconds);
        Assert.Equal(
            ComponentStatePolicy.RuntimeState | ComponentStatePolicy.PrototypeData,
            ComponentStatePolicyContract.GetRequiredPolicy<CombatEffectComponent>());
    }
}
