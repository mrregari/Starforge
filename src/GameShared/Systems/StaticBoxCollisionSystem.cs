using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Debugging;
using GameShared.Physics;

namespace GameShared.Systems;

/// <summary>
/// Авторитетная collision response для spatial-блоков корабля против статической геометрии.
/// OBB используется как broadphase, а реальное пересечение и sweep выполняются по convex hull блока.
/// </summary>
public sealed class StaticBoxCollisionSystem : IEntitySystem
{
    private const float SkinWidth = 0.002f;
    private const float MinimumClosingSpeedForDamage = 2f;
    private const float CollisionDamageEnergyPerPoint = 1_500f;
    private const float MaximumDamagePerImpact = 50f;
    private const int MaximumContactsPerStep = 6;
    private const int MaximumPenetrationCorrections = 6;
    private const float Restitution = 0.18f;
    private const float Friction = 0.28f;

    private readonly StaticCollider[] _obstacles;

    public StaticBoxCollisionSystem(IEnumerable<DebugArenaPrimitive>? geometry = null)
    {
        IEnumerable<DebugArenaPrimitive> source = geometry ?? DebugArenaGeometry.Primitives;
        ConvexBlockShape boxShape = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        _obstacles = source
            .Where(static primitive => primitive.IsObstacle)
            .Select(primitive =>
            {
                var dimensions = new BlockDimensions(primitive.Dimensions);
                var blockGeometry = new BlockInstanceGeometry(
                    primitive.Center, dimensions, primitive.Rotation);
                var broadphase = new OrientedBox3(
                    primitive.Center, primitive.Dimensions * 0.5f, primitive.Rotation);
                return new StaticCollider(boxShape, blockGeometry, broadphase);
            })
            .ToArray();

        if (_obstacles.Length == 0)
            throw new ArgumentException(
                "Для collision system нужен хотя бы один статический коллайдер.", nameof(geometry));
    }

    public int ColliderCount => _obstacles.Length;

    /// <summary>Последний результат диагностики удара, полезен для тестов стенда и будущего debug HUD.</summary>
    public float LastImpactClosingSpeed { get; private set; }
    public float LastImpactDamageClosingSpeed { get; private set; }
    public float LastImpactEnergy { get; private set; }
    public int LastImpactDamage { get; private set; }
    public long LastImpactTargetBlockId { get; private set; }
    public DamageOutcome LastImpactDamageOutcome { get; private set; }
    public Vector3 LastImpactContactPoint { get; private set; }
    public Vector3 LastImpactContactNormal { get; private set; }
    public Vector3 LastImpactContactVelocity { get; private set; }
    public Vector3 LastImpactDamageHitPoint { get; private set; }
    public bool LastImpactTargetContainsHitPoint { get; private set; }

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (deltaSeconds <= 1e-6f)
            return;

        LastImpactClosingSpeed = 0f;
        LastImpactDamageClosingSpeed = 0f;
        LastImpactEnergy = 0f;
        LastImpactDamage = 0;
        LastImpactTargetBlockId = 0;
        LastImpactDamageOutcome = DamageOutcome.None;
        LastImpactContactPoint = Vector3.Zero;
        LastImpactContactNormal = Vector3.Zero;
        LastImpactContactVelocity = Vector3.Zero;
        LastImpactDamageHitPoint = Vector3.Zero;
        LastImpactTargetContainsHitPoint = false;

        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            if (!entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? ship)
                || ship is null)
                continue;

            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            BlockStructure structure = ship.Structure;

            if (structure.IsDestroyed || structure.SpatialBlockCount == 0)
                continue;

            float actualMass = structure.Stats.TotalMass;
            if (float.IsFinite(actualMass) && actualMass > 1e-3f)
                physics.SetMass(actualMass);

            // KinematicMovementSystem already integrated the complete fixed step. Roll both
            // translation and world-space angular rotation back to the beginning before CCD.
            Vector3 integratedPosition = transform.Position;
            Quaternion integratedRotation = transform.Rotation;
            Vector3 intendedDisplacement = physics.LinearVelocity * deltaSeconds;
            Vector3 intendedAngularDisplacement = physics.AngularVelocity * deltaSeconds;
            if (!IsFinite(intendedDisplacement) || !IsFinite(intendedAngularDisplacement))
                continue;

            transform.Position = integratedPosition - intendedDisplacement;
            transform.Rotation = ApplyAngularDisplacement(
                integratedRotation, -intendedAngularDisplacement);
            float remainingTime = deltaSeconds;

            for (int contactIndex = 0; contactIndex < MaximumContactsPerStep; contactIndex++)
            {
                if (TryFindPenetration(transform, structure,
                        out CollisionCandidate overlap))
                {
                    Vector3 contactPoint = GetContactPoint(transform, overlap);
                    float closingSpeed = ResolveImpact(
                        transform, physics, structure, contactPoint, overlap.Normal);

                    RecordImpactDamage(
                        transform, physics, structure, contactPoint, closingSpeed, overlap);
                    transform.Position += overlap.Normal * (overlap.Penetration + SkinWidth);
                    continue;
                }

                Vector3 displacement = physics.LinearVelocity * remainingTime;
                Vector3 angularDisplacement = physics.AngularVelocity * remainingTime;
                if (!IsFinite(displacement) || !IsFinite(angularDisplacement)
                    || (displacement.LengthSquared() <= 1e-10f
                        && angularDisplacement.LengthSquared() <= 1e-10f))
                    break;

                if (!TryFindEarliestSweep(
                        transform, structure, displacement, angularDisplacement,
                        out CollisionCandidate impact))
                {
                    transform.Position += displacement;
                    transform.Rotation = ApplyAngularDisplacement(
                        transform.Rotation, angularDisplacement);
                    remainingTime = 0f;
                    break;
                }

                float timeOfImpact = Math.Clamp(impact.TimeOfImpact, 0f, 1f);
                transform.Position += displacement * timeOfImpact;
                transform.Rotation = ApplyAngularDisplacement(
                    transform.Rotation, angularDisplacement * timeOfImpact);

                Vector3 impactPoint = GetContactPoint(transform, impact);
                float impactClosingSpeed = ResolveImpact(
                    transform, physics, structure, impactPoint, impact.Normal);

                RecordImpactDamage(
                    transform, physics, structure, impactPoint, impactClosingSpeed, impact);
                transform.Position += impact.Normal * SkinWidth;

                remainingTime *= 1f - timeOfImpact;
                if (remainingTime <= 1e-5f)
                    break;
            }

            // Финальные ограниченные итерации устраняют остаточное проникновение без повторного урона.
            for (int correction = 0; correction < MaximumPenetrationCorrections; correction++)
            {
                if (!TryFindPenetration(transform, structure,
                        out CollisionCandidate overlap))
                    break;

                transform.Position += overlap.Normal * (overlap.Penetration + SkinWidth);
                RemoveInwardVelocity(physics, overlap.Normal);
            }
        }
    }

    private bool TryFindPenetration(
        TransformComponent transform,
        BlockStructure structure,
        out CollisionCandidate contact)
    {
        contact = default;
        float minimumPenetration = float.PositiveInfinity;
        bool found = false;

        foreach (SpatialBlock block in structure.EnumerateSpatialBlocks())
        {
            if (block.Block.Health == 0
                || !structure.IsSpatialBlockConnected(block.InstanceId))
                continue;

            BlockDefinition? definition = structure.Registry.Find(block.Block.Id);
            if (definition is null)
                continue;

            BlockInstanceGeometry worldGeometry = ToWorldGeometry(transform, block.Geometry);
            OrientedBox3 broadphase = ToBroadphaseBox(worldGeometry);

            foreach (StaticCollider obstacle in _obstacles)
            {
                if (!StaticBoxCollisionSolver.TryGetOverlap(
                        broadphase, obstacle.Broadphase,
                        out _, out _))
                    continue;

                if (!ConvexBlockCollision.TryGetOverlap(
                        definition.ShapeGeometry, worldGeometry,
                        obstacle.Shape, obstacle.Geometry,
                        out Vector3 normal, out float penetration))
                    continue;

                if (penetration >= minimumPenetration)
                    continue;

                minimumPenetration = penetration;
                contact = new CollisionCandidate(
                    block, definition, obstacle, 0f, normal, penetration);
                found = true;
            }
        }

        return found;
    }

    private bool TryFindEarliestSweep(
        TransformComponent transform,
        BlockStructure structure,
        Vector3 displacement,
        Vector3 angularDisplacement,
        out CollisionCandidate contact)
    {
        contact = default;
        float earliestTime = float.PositiveInfinity;
        bool found = false;

        foreach (SpatialBlock block in structure.EnumerateSpatialBlocks())
        {
            if (block.Block.Health == 0
                || !structure.IsSpatialBlockConnected(block.InstanceId))
                continue;

            BlockDefinition? definition = structure.Registry.Find(block.Block.Id);
            if (definition is null)
                continue;

            BlockInstanceGeometry worldGeometry = ToWorldGeometry(transform, block.Geometry);
            float rotationalMargin = GetRotationalBroadphaseMargin(
                definition.ShapeGeometry, worldGeometry, transform.Position, angularDisplacement);
            OrientedBox3 broadphase = new(
                worldGeometry.Center,
                worldGeometry.Dimensions.Value * 0.5f + new Vector3(rotationalMargin),
                worldGeometry.Orientation);

            foreach (StaticCollider obstacle in _obstacles)
            {
                // Conservative OBB envelope includes the maximum vertex travel caused by rotation.
                if (!StaticBoxCollisionSolver.TrySweep(
                        broadphase, displacement, obstacle.Broadphase,
                        out _, out _))
                    continue;

                if (!ConvexBlockCollision.TrySweepRotational(
                        definition.ShapeGeometry, worldGeometry,
                        transform.Position, displacement, angularDisplacement,
                        obstacle.Shape, obstacle.Geometry,
                        out float timeOfImpact, out Vector3 normal))
                    continue;

                if (timeOfImpact >= earliestTime)
                    continue;

                earliestTime = timeOfImpact;
                contact = new CollisionCandidate(
                    block, definition, obstacle, timeOfImpact, normal, 0f);
                found = true;
            }
        }

        return found;
    }

    private static BlockInstanceGeometry ToWorldGeometry(
        TransformComponent transform,
        BlockInstanceGeometry localGeometry)
    {
        Vector3 center = transform.Position
            + Vector3.Transform(localGeometry.Center, transform.Rotation);
        Quaternion orientation = Quaternion.Normalize(
            Quaternion.Multiply(transform.Rotation, localGeometry.Orientation));
        return new BlockInstanceGeometry(center, localGeometry.Dimensions, orientation);
    }

    private static OrientedBox3 ToBroadphaseBox(BlockInstanceGeometry geometry) =>
        new(geometry.Center, geometry.Dimensions.Value * 0.5f, geometry.Orientation);

    private static float GetRotationalBroadphaseMargin(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        Vector3 pivot,
        Vector3 angularDisplacement)
    {
        float angle = angularDisplacement.Length();
        if (!float.IsFinite(angle) || angle <= 1e-8f)
            return 0f;

        float radius = 0f;
        for (int index = 0; index < shape.Vertices.Count; index++)
        {
            float candidate = Vector3.Distance(shape.GetStructurePoint(geometry, index), pivot);
            radius = MathF.Max(radius, candidate);
        }

        float rotationalTravelBound = angle * radius;
        if (rotationalTravelBound <= ConvexBlockCollision.MinimumRotationalSweepTravel)
            return 0f;

        // Any point can travel at most angle * radius, and never more than the diameter 2r.
        return MathF.Min(angle, 2f) * radius;
    }

    private static Quaternion ApplyAngularDisplacement(
        Quaternion orientation,
        Vector3 angularDisplacement)
    {
        float angle = angularDisplacement.Length();
        if (!float.IsFinite(angle) || angle <= 1e-8f)
            return orientation;

        Quaternion delta = Quaternion.CreateFromAxisAngle(
            angularDisplacement / angle, angle);
        return Quaternion.Normalize(Quaternion.Concatenate(orientation, delta));
    }

    /// <summary>Центр опорной грани, ребра или вершины выпуклой формы.</summary>
    private static Vector3 GetSupportFeatureCenter(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        Vector3 direction)
    {
        float maximumProjection = float.NegativeInfinity;
        Vector3 sum = Vector3.Zero;
        int count = 0;
        const float supportTolerance = 1e-4f;

        for (int index = 0; index < shape.Vertices.Count; index++)
        {
            Vector3 point = shape.GetStructurePoint(geometry, index);
            float projection = Vector3.Dot(point, direction);
            if (projection > maximumProjection + supportTolerance)
            {
                maximumProjection = projection;
                sum = point;
                count = 1;
            }
            else if (maximumProjection - projection <= supportTolerance)
            {
                sum += point;
                count++;
            }
        }

        return count > 0
            ? sum / count
            : shape.GetSupportPoint(geometry, direction);
    }

    private static Vector3 GetContactPoint(
        TransformComponent transform,
        CollisionCandidate contact)
    {
        BlockInstanceGeometry shipGeometry = ToWorldGeometry(
            transform, contact.Block.Geometry);
        Vector3 shipSurfacePoint = GetSupportFeatureCenter(
            contact.Definition.ShapeGeometry, shipGeometry, -contact.Normal);
        Vector3 obstacleSurfacePoint = GetSupportFeatureCenter(
            contact.Obstacle.Shape, contact.Obstacle.Geometry, contact.Normal);
        return (shipSurfacePoint + obstacleSurfacePoint) * 0.5f;
    }

    /// <summary>Применяет нормальный импульс с restitution и ограниченный кулоновский импульс трения.</summary>
    private static float ResolveImpact(
        TransformComponent transform,
        PhysicsComponent physics,
        BlockStructure structure,
        Vector3 contactPoint,
        Vector3 normal)
    {
        float mass = MathF.Max(physics.Mass, 1e-3f);
        Quaternion rotation = transform.Rotation;
        Quaternion inverseRotation = Quaternion.Inverse(rotation);
        Vector3 worldCenterOfMass = transform.Position
            + Vector3.Transform(structure.Stats.CenterOfMass, rotation);
        Vector3 arm = contactPoint - worldCenterOfMass;
        StructureInertiaTensor inertia = structure.Stats.InertiaTensor;

        Vector3 contactVelocity = physics.LinearVelocity
            + Vector3.Cross(physics.AngularVelocity, arm);
        float normalSpeed = Vector3.Dot(contactVelocity, normal);
        if (!float.IsFinite(normalSpeed) || normalSpeed >= -1e-3f)
            return 0f;

        float inverseEffectiveMass = GetInverseEffectiveMass(
            mass, inertia, rotation, inverseRotation, arm, normal);
        if (!float.IsFinite(inverseEffectiveMass) || inverseEffectiveMass <= 1e-8f)
            inverseEffectiveMass = 1f / mass;

        float normalImpulseMagnitude = -(1f + Restitution) * normalSpeed / inverseEffectiveMass;
        if (!float.IsFinite(normalImpulseMagnitude) || normalImpulseMagnitude <= 0f)
            return 0f;

        ApplyImpulse(
            physics, inertia, rotation, inverseRotation, arm,
            normal * normalImpulseMagnitude, mass);

        contactVelocity = physics.LinearVelocity
            + Vector3.Cross(physics.AngularVelocity, arm);
        Vector3 tangentVelocity = contactVelocity - normal * Vector3.Dot(contactVelocity, normal);
        float tangentSpeed = tangentVelocity.Length();
        if (float.IsFinite(tangentSpeed) && tangentSpeed > 1e-4f)
        {
            Vector3 tangent = tangentVelocity / tangentSpeed;
            float inverseTangentMass = GetInverseEffectiveMass(
                mass, inertia, rotation, inverseRotation, arm, tangent);
            if (float.IsFinite(inverseTangentMass) && inverseTangentMass > 1e-8f)
            {
                float tangentImpulseMagnitude = -tangentSpeed / inverseTangentMass;
                float maximumFrictionImpulse = Friction * normalImpulseMagnitude;
                tangentImpulseMagnitude = Math.Clamp(
                    tangentImpulseMagnitude, -maximumFrictionImpulse, maximumFrictionImpulse);
                ApplyImpulse(
                    physics, inertia, rotation, inverseRotation, arm,
                    tangent * tangentImpulseMagnitude, mass);
            }
        }

        return -normalSpeed;
    }

    private static float GetInverseEffectiveMass(
        float mass,
        StructureInertiaTensor inertia,
        Quaternion rotation,
        Quaternion inverseRotation,
        Vector3 arm,
        Vector3 direction)
    {
        float inverseMass = 1f / mass;
        Vector3 angularImpulseLocal = Vector3.Transform(Vector3.Cross(arm, direction), inverseRotation);
        if (!inertia.TrySolve(angularImpulseLocal, out Vector3 angularResponseLocal))
            return inverseMass;

        Vector3 angularResponseWorld = Vector3.Transform(angularResponseLocal, rotation);
        float angularContribution = Vector3.Dot(
            direction, Vector3.Cross(angularResponseWorld, arm));
        float result = inverseMass + angularContribution;
        return float.IsFinite(result) && result > 0f ? result : inverseMass;
    }

    private static void ApplyImpulse(
        PhysicsComponent physics,
        StructureInertiaTensor inertia,
        Quaternion rotation,
        Quaternion inverseRotation,
        Vector3 arm,
        Vector3 impulse,
        float mass)
    {
        physics.LinearVelocity += impulse / mass;

        Vector3 angularImpulseLocal = Vector3.Transform(Vector3.Cross(arm, impulse), inverseRotation);
        if (inertia.TrySolve(angularImpulseLocal, out Vector3 angularDeltaLocal))
            physics.AngularVelocity += Vector3.Transform(angularDeltaLocal, rotation);
    }

    private static void RemoveInwardVelocity(PhysicsComponent physics, Vector3 normal)
    {
        float inwardSpeed = Vector3.Dot(physics.LinearVelocity, normal);
        if (inwardSpeed < 0f)
            physics.LinearVelocity -= normal * inwardSpeed;
    }

    private void RecordImpactDamage(
        TransformComponent transform,
        PhysicsComponent physics,
        BlockStructure structure,
        Vector3 worldContactPoint,
        float closingSpeed,
        CollisionCandidate contact)
    {
        LastImpactClosingSpeed = closingSpeed;
        LastImpactContactPoint = worldContactPoint;
        LastImpactContactNormal = contact.Normal;
        Vector3 worldCenterOfMass = transform.Position
            + Vector3.Transform(structure.Stats.CenterOfMass, transform.Rotation);
        LastImpactContactVelocity = physics.LinearVelocity
            + Vector3.Cross(physics.AngularVelocity, worldContactPoint - worldCenterOfMass);

        // Hit point проходит через ту же локальную геометрию, что и BlockStructure.DamageSpatialBlock.
        // Так мы не теряем точность на преобразовании world -> structure -> block для rotated instances.
        Vector3 localNormal = Vector3.Normalize(Vector3.Transform(
            contact.Normal, Quaternion.Inverse(transform.Rotation)));
        Vector3 localHitPoint = contact.Definition.ShapeGeometry.GetSupportPoint(
            contact.Block.Geometry, -localNormal) + localNormal * 0.005f;
        LastImpactDamageHitPoint = localHitPoint;
        LastImpactTargetContainsHitPoint = contact.Definition.ShapeGeometry.ContainsPoint(
            contact.Block.Geometry, localHitPoint, tolerance: 0.025f);

        DamageOutcome damageOutcome = ApplyImpactDamage(
            structure,
            contact.Block,
            localHitPoint,
            closingSpeed,
            out int damage,
            out float energy);

        // Physical contacts can revisit a voxel that an earlier contact already removed.
        // Keep the most recent successful damage event instead of replacing it with a later miss.
        if (damageOutcome != DamageOutcome.None)
        {
            LastImpactDamageOutcome = damageOutcome;
            LastImpactDamageClosingSpeed = closingSpeed;
            LastImpactEnergy = energy;
            LastImpactDamage = damage;
            LastImpactTargetBlockId = contact.Block.InstanceId;
        }
    }

    private static DamageOutcome ApplyImpactDamage(
        BlockStructure structure,
        SpatialBlock targetBlock,
        Vector3 localHitPoint,
        float closingSpeed,
        out int damage,
        out float impactEnergy)
    {
        damage = 0;
        impactEnergy = 0f;
        if (!float.IsFinite(closingSpeed) || closingSpeed < MinimumClosingSpeedForDamage
            || structure.IsDestroyed || targetBlock.Block.Health == 0)
            return DamageOutcome.None;

        impactEnergy = 0.5f * structure.Stats.TotalMass * closingSpeed * closingSpeed;
        if (!float.IsFinite(impactEnergy) || impactEnergy < CollisionDamageEnergyPerPoint)
            return DamageOutcome.None;

        damage = (int)Math.Clamp(
            Math.Floor(impactEnergy / CollisionDamageEnergyPerPoint),
            1d,
            MaximumDamagePerImpact);

        return BlockConnectivitySystem.DamageSpatialBlock(
            structure, targetBlock.InstanceId, localHitPoint, damage);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct StaticCollider(
        ConvexBlockShape Shape,
        BlockInstanceGeometry Geometry,
        OrientedBox3 Broadphase);

    private readonly record struct CollisionCandidate(
        SpatialBlock Block,
        BlockDefinition Definition,
        StaticCollider Obstacle,
        float TimeOfImpact,
        Vector3 Normal,
        float Penetration);
}
