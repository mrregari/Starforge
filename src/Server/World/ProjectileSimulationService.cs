using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Systems;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Server-authoritative swept projectile simulation for one sector.
/// Projectiles are ordinary transient ECS entities; their damage is resolved only here.
/// The server calls Update under its simulation lock after KinematicMovementSystem.
/// </summary>
public sealed class ProjectileSimulationService
{
    private readonly List<Entity> _projectileBuffer = [];
    private readonly List<Entity> _shipBuffer = [];

    public const int MaximumActiveProjectiles = 512;
    public const int MaximumProjectilesPerSalvo = 32;

    public int CountActive(EntityManager entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        entities.Query<TransformComponent, ProjectileComponent>(_projectileBuffer);
        return _projectileBuffer.Count;
    }

    public ProjectileImpact[] Update(
        SectorRuntime runtime,
        float deltaSeconds,
        Func<long, bool>? isTargetEligible = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        if (deltaSeconds <= 1e-6f)
            return [];

        runtime.Entities.Query<TransformComponent, ProjectileComponent>(_projectileBuffer);
        if (_projectileBuffer.Count == 0)
            return [];

        runtime.Entities.Query<TransformComponent, ShipStructureComponent>(_shipBuffer);
        var impacts = new List<ProjectileImpact>();

        foreach (Entity projectileEntity in _projectileBuffer)
        {
            if (!runtime.Entities.TryGet(projectileEntity.Id, out Entity? registeredProjectile)
                || !ReferenceEquals(registeredProjectile, projectileEntity)
                || !projectileEntity.TryGetComponent<ProjectileComponent>(out ProjectileComponent? projectile)
                || projectile is null)
            {
                continue;
            }

            TransformComponent projectileTransform = projectileEntity.GetComponent<TransformComponent>();
            ProjectileStep step = projectile.Advance(projectileTransform.Position, deltaSeconds);
            projectileTransform.Position = step.EndPosition;

            bool consumed = false;
            if (step.Distance > 1e-5f && step.Direction.LengthSquared() > 0.9f)
            {
                FindNearestShipHit(
                    runtime,
                    projectile,
                    step,
                    isTargetEligible,
                    out Entity? target,
                    out ShipStructureComponent? targetStructure,
                    out ClientTargetHit targetHit);

                bool hasStaticObstacle = runtime.TryRaycastStaticObstacle(
                    step.Origin,
                    step.Direction,
                    step.Distance,
                    out float obstacleDistance);

                if (target is not null
                    && targetStructure is not null
                    && (!hasStaticObstacle || targetHit.WorldDistance <= obstacleDistance + 1e-4f))
                {
                    DamageOutcome outcome = BlockConnectivitySystem.DamageBlockFromRayScalar(
                        targetStructure.Structure,
                        targetHit.LocalOrigin,
                        targetHit.LocalDirection,
                        targetHit.LocalReach,
                        projectile.Damage,
                        out BlockRaycastHit damagedHit);

                    if (outcome != DamageOutcome.None)
                    {
                        Block afterDamage = targetStructure.Structure.Grid.GetBlock(
                            damagedHit.X, damagedHit.Y, damagedHit.Z);
                        ushort previousHealth = damagedHit.Block.Health;
                        ushort currentHealth = afterDamage.IsAir ? (ushort)0 : afterDamage.Health;
                        BlockDefinition? definition =
                            targetStructure.Structure.Registry.Find(damagedHit.Block.Id);
                        string verb = outcome == DamageOutcome.Destroyed
                            ? "уничтожен"
                            : "повреждён";
                        string summary =
                            $"{verb} блок «{definition?.Name ?? "неизвестный блок"}»; " +
                            $"прочность {previousHealth} → {currentHealth}";

                        impacts.Add(new ProjectileImpact(
                            projectile.ShooterEntityId,
                            projectile.ShooterPlayerId,
                            target,
                            targetStructure,
                            outcome,
                            summary));
                    }

                    consumed = true;
                }
                else if (hasStaticObstacle)
                {
                    // Static arena geometry is authoritative too: slugs cannot fly through
                    // the same panels/walls that physically stop ships.
                    consumed = true;
                }
            }

            if (consumed || step.Expired)
                SectorEntityLifecycleService.Despawn(runtime, projectileEntity.Id);
        }

        return impacts.ToArray();
    }

    private void FindNearestShipHit(
        SectorRuntime runtime,
        ProjectileComponent projectile,
        ProjectileStep step,
        Func<long, bool>? isTargetEligible,
        out Entity? bestTarget,
        out ShipStructureComponent? bestStructure,
        out ClientTargetHit bestHit)
    {
        bestTarget = null;
        bestStructure = null;
        bestHit = default;
        float bestDistance = float.PositiveInfinity;

        foreach (Entity candidate in _shipBuffer)
        {
            if (candidate.Id == projectile.ShooterEntityId
                || !runtime.Sectors.TryGetSector(candidate.Id, out SectorId candidateSector)
                || candidateSector != runtime.Id
                || (isTargetEligible is not null && !isTargetEligible(candidate.Id))
                || !candidate.TryGetComponent<TransformComponent>(out TransformComponent? targetTransform)
                || targetTransform is null
                || !candidate.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? targetStructure)
                || targetStructure is null
                || targetStructure.Structure.IsDestroyed)
            {
                continue;
            }

            Matrix4x4 targetWorld =
                Matrix4x4.CreateScale(targetTransform.Scale)
                * Matrix4x4.CreateFromQuaternion(targetTransform.Rotation)
                * Matrix4x4.CreateTranslation(targetTransform.Position);
            if (!Matrix4x4.Invert(targetWorld, out Matrix4x4 inverseTargetWorld))
                continue;

            Vector3 localOrigin = Vector3.Transform(step.Origin, inverseTargetWorld);
            Vector3 localDirectionRaw = Vector3.TransformNormal(step.Direction, inverseTargetWorld);
            float localDirectionLength = localDirectionRaw.Length();
            if (!IsFinite(localOrigin)
                || !IsFinite(localDirectionRaw)
                || !float.IsFinite(localDirectionLength)
                || localDirectionLength < 1e-8f)
            {
                continue;
            }

            Vector3 localDirection = localDirectionRaw / localDirectionLength;
            float localReach = step.Distance * localDirectionLength;
            if (!targetStructure.Structure.Raycast(
                    localOrigin, localDirection, localReach, out BlockRaycastHit hit))
            {
                continue;
            }

            Vector3 gridCenter = new(
                targetStructure.Structure.Grid.SizeX * 0.5f,
                targetStructure.Structure.Grid.SizeY * 0.5f,
                targetStructure.Structure.Grid.SizeZ * 0.5f);
            Vector3 structureLocalHitPoint = hit.Point - gridCenter;
            Vector3 worldHitPoint = Vector3.Transform(structureLocalHitPoint, targetWorld);
            float worldDistance = Vector3.Distance(step.Origin, worldHitPoint);
            if (!float.IsFinite(worldDistance)
                || worldDistance < 0f
                || worldDistance > step.Distance + 1e-3f
                || worldDistance >= bestDistance)
            {
                continue;
            }

            bestDistance = worldDistance;
            bestTarget = candidate;
            bestStructure = targetStructure;
            bestHit = new ClientTargetHit(
                localOrigin,
                localDirection,
                localReach,
                worldDistance);
        }
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct ClientTargetHit(
        Vector3 LocalOrigin,
        Vector3 LocalDirection,
        float LocalReach,
        float WorldDistance);
}

/// <summary>One projectile hit after server damage has been applied.</summary>
public sealed record ProjectileImpact(
    long ShooterEntityId,
    Guid ShooterPlayerId,
    Entity Target,
    ShipStructureComponent Structure,
    DamageOutcome Outcome,
    string HitSummary);
