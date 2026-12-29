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
    private readonly List<Entity> _dynamicColliderBuffer = [];
    private readonly List<Entity> _effectBuffer = [];
    private int _activeEffectCount;
    private bool _effectCountInitialized;

    public const int MaximumActiveProjectiles = 512;
    public const int MaximumProjectilesPerSalvo = 32;
    public const int MaximumActiveCombatEffects = 256;

    public int CountActive(EntityManager entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        entities.Query<TransformComponent, ProjectileComponent>(_projectileBuffer);
        return _projectileBuffer.Count;
    }

    /// <summary>
    /// Spawns a replicated muzzle flash. Effects are bounded and transient: they cannot
    /// be used to create gameplay damage and are never included in sector snapshots.
    /// </summary>
    public bool TrySpawnMuzzleFlash(SectorRuntime runtime, Vector3 position, Quaternion rotation)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!IsFinite(position) || !IsFinite(rotation))
            return false;

        EnsureEffectCount(runtime);
        if (_activeEffectCount >= MaximumActiveCombatEffects)
            return false;

        SectorEntityLifecycleService.Spawn(runtime, "effect_muzzle_flash", entity =>
        {
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            transform.Position = position;
            transform.Rotation = Quaternion.Normalize(rotation);
        });
        _activeEffectCount++;
        return true;
    }
    /// <summary>
    /// Spawns a short-lived replicated beam after a successful server mining extraction.
    /// This visual effect does not perform mining or alter cargo.
    /// </summary>
    public bool TrySpawnMiningBeam(SectorRuntime runtime, Vector3 start, Vector3 end)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!IsFinite(start) || !IsFinite(end))
            return false;

        Vector3 displacement = end - start;
        float length = displacement.Length();
        if (!float.IsFinite(length) || length < 0.1f || length > 24f)
            return false;

        EnsureEffectCount(runtime);
        if (_activeEffectCount >= MaximumActiveCombatEffects)
            return false;

        Quaternion rotation = CreateRotationFromNegativeZ(displacement);
        SectorEntityLifecycleService.Spawn(runtime, "effect_mining_beam", entity =>
        {
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            transform.Position = (start + end) * 0.5f;
            transform.Rotation = rotation;
            transform.Scale = new Vector3(0.055f, 0.055f, length);
        });
        _activeEffectCount++;
        return true;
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

        runtime.Entities.Query<TransformComponent, CombatEffectComponent>(_effectBuffer);
        _activeEffectCount = 0;
        foreach (Entity effectEntity in _effectBuffer)
        {
            if (!runtime.Entities.TryGet(effectEntity.Id, out Entity? registeredEffect)
                || !ReferenceEquals(registeredEffect, effectEntity)
                || !effectEntity.TryGetComponent<CombatEffectComponent>(out CombatEffectComponent? effect)
                || effect is null)
            {
                continue;
            }

            if (!effect.Advance(deltaSeconds))
                SectorEntityLifecycleService.Despawn(runtime, effectEntity.Id);
            else
                _activeEffectCount++;
        }
        _effectCountInitialized = true;

        runtime.Entities.Query<TransformComponent, ProjectileComponent>(_projectileBuffer);
        if (_projectileBuffer.Count == 0)
            return [];

        runtime.Entities.Query<TransformComponent, ShipStructureComponent>(_shipBuffer);
        runtime.Entities.Query<TransformComponent, DynamicColliderComponent>(_dynamicColliderBuffer);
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
            if (step.Distance > 1e-5f)
                projectileTransform.Rotation = CreateRotationFromNegativeZ(step.Direction);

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

                FindNearestDynamicColliderHit(
                    runtime,
                    projectile,
                    step,
                    isTargetEligible,
                    out Entity? dynamicTarget,
                    out DynamicColliderHit dynamicHit);

                bool hasStaticObstacle = runtime.TryRaycastStaticObstacle(
                    step.Origin,
                    step.Direction,
                    step.Distance,
                    out float obstacleDistance);

                bool dynamicColliderIsNearest = dynamicTarget is not null
                    && dynamicHit.WorldDistance < (target is null
                        ? float.PositiveInfinity
                        : targetHit.WorldDistance)
                    && (!hasStaticObstacle || dynamicHit.WorldDistance < obstacleDistance);

                if (dynamicColliderIsNearest)
                {
                    // Asteroids have a separate shell-integrity value. Breaking the shell
                    // removes the solid collider but intentionally preserves the ore core
                    // for the dedicated mining-laser command.
                    if (dynamicTarget!.TryGetComponent<AsteroidComponent>(
                            out AsteroidComponent? asteroid) && asteroid is not null)
                    {
                        bool wasFractured = asteroid.IsFractured;
                        bool fractured = asteroid.ApplyImpactDamage(projectile.Damage);
                        if (fractured && !wasFractured)
                        {
                            dynamicTarget.RemoveComponent<DynamicColliderComponent>();
                            TransformComponent asteroidTransform =
                                dynamicTarget.GetComponent<TransformComponent>();
                            asteroidTransform.Scale *= AsteroidComponent.FracturedScaleMultiplier;
                        }
                    }

                    SpawnImpactEffect(
                        runtime,
                        dynamicHit.WorldPosition - step.Direction * 0.06f,
                        step.Direction);
                    consumed = true;
                }
                else if (target is not null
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

                    SpawnImpactEffect(runtime,
                        targetHit.WorldPosition - step.Direction * 0.06f,
                        step.Direction);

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
                    SpawnImpactEffect(runtime,
                        step.Origin + step.Direction * obstacleDistance,
                        step.Direction);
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
                worldDistance,
                worldHitPoint);
        }
    }

    /// <summary>
    /// Finds the first exact convex hit-shape intersection on this projectile segment.
    /// Geometry composition matches DynamicShipCollisionSystem so bullets and physical
    /// contacts agree on the authoritative pose of moving world objects.
    /// </summary>
    private void FindNearestDynamicColliderHit(
        SectorRuntime runtime,
        ProjectileComponent projectile,
        ProjectileStep step,
        Func<long, bool>? isTargetEligible,
        out Entity? bestTarget,
        out DynamicColliderHit bestHit)
    {
        bestTarget = null;
        bestHit = default;
        float bestDistance = float.PositiveInfinity;

        foreach (Entity candidate in _dynamicColliderBuffer)
        {
            if (candidate.Id == projectile.ShooterEntityId
                || !runtime.Sectors.TryGetSector(candidate.Id, out SectorId candidateSector)
                || candidateSector != runtime.Id
                || (isTargetEligible is not null && !isTargetEligible(candidate.Id))
                || !candidate.TryGetComponent<TransformComponent>(out TransformComponent? targetTransform)
                || targetTransform is null
                || !candidate.TryGetComponent<DynamicColliderComponent>(out DynamicColliderComponent? dynamicCollider)
                || dynamicCollider is null)
            {
                continue;
            }

            float rotationLengthSquared = targetTransform.Rotation.LengthSquared();
            if (!IsFinite(targetTransform.Position)
                || !IsFinite(targetTransform.Rotation)
                || !float.IsFinite(rotationLengthSquared)
                || rotationLengthSquared < 1e-12f)
            {
                continue;
            }

            foreach (DynamicColliderShape collider in dynamicCollider.Colliders)
            {
                BlockInstanceGeometry worldGeometry = ToWorldGeometry(targetTransform, collider.Geometry);
                if (!collider.Shape.TryRaycast(
                        worldGeometry,
                        step.Origin,
                        step.Direction,
                        step.Distance,
                        out float hitDistance,
                        out _)
                    || !float.IsFinite(hitDistance)
                    || hitDistance < 0f
                    || hitDistance > step.Distance
                    || hitDistance >= bestDistance)
                {
                    continue;
                }

                bestDistance = hitDistance;
                bestTarget = candidate;
                bestHit = new DynamicColliderHit(
                    hitDistance,
                    step.Origin + step.Direction * hitDistance);
            }
        }
    }

    private static BlockInstanceGeometry ToWorldGeometry(
        TransformComponent transform,
        BlockInstanceGeometry localGeometry)
    {
        Quaternion entityRotation = Quaternion.Normalize(transform.Rotation);
        Vector3 center = transform.Position
            + Vector3.Transform(localGeometry.Center, entityRotation);
        Quaternion orientation = Quaternion.Normalize(
            Quaternion.Multiply(entityRotation, localGeometry.Orientation));
        return new BlockInstanceGeometry(center, localGeometry.Dimensions, orientation);
    }

    private void EnsureEffectCount(SectorRuntime runtime)
    {
        if (_effectCountInitialized)
            return;

        runtime.Entities.Query<TransformComponent, CombatEffectComponent>(_effectBuffer);
        _activeEffectCount = _effectBuffer.Count;
        _effectCountInitialized = true;
    }

    private void SpawnImpactEffect(SectorRuntime runtime, Vector3 position, Vector3 direction)
    {
        if (_activeEffectCount >= MaximumActiveCombatEffects
            || !IsFinite(position)
            || !IsFinite(direction)
            || direction.LengthSquared() < 1e-10f)
        {
            return;
        }

        Quaternion rotation = CreateRotationFromNegativeZ(direction);
        SectorEntityLifecycleService.Spawn(runtime, "effect_projectile_impact", entity =>
        {
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            transform.Position = position;
            transform.Rotation = rotation;
        });
        _activeEffectCount++;
    }

    private static Quaternion CreateRotationFromNegativeZ(Vector3 forward)
    {
        Vector3 normalizedForward = Vector3.Normalize(forward);
        Vector3 sourceForward = -Vector3.UnitZ;
        float dot = Math.Clamp(Vector3.Dot(sourceForward, normalizedForward), -1f, 1f);
        if (dot >= 1f - 1e-6f)
            return Quaternion.Identity;
        if (dot <= -1f + 1e-6f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);

        Vector3 axis = Vector3.Cross(sourceForward, normalizedForward);
        return Quaternion.Normalize(new Quaternion(axis, 1f + dot));
    }

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct ClientTargetHit(
        Vector3 LocalOrigin,
        Vector3 LocalDirection,
        float LocalReach,
        float WorldDistance,
        Vector3 WorldPosition);

    private readonly record struct DynamicColliderHit(
        float WorldDistance,
        Vector3 WorldPosition);
}

/// <summary>One projectile hit after server damage has been applied.</summary>
public sealed record ProjectileImpact(
    long ShooterEntityId,
    Guid ShooterPlayerId,
    Entity Target,
    ShipStructureComponent Structure,
    DamageOutcome Outcome,
    string HitSummary);
