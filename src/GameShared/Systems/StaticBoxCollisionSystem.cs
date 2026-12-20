using System.Numerics;
using Engine.World;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;
using GameShared.Debugging;
using GameShared.Physics;

namespace GameShared.Systems;

/// <summary>
/// Авторитетная обработка столкновений кораблей с неподвижной геометрией тестового полигона.
/// Система выполняется после KinematicMovementSystem: откатывает интегрированное перемещение,
/// проверяет его swept SAT-ом, разрешает контакт и применяет импульс/трение.
/// </summary>
public sealed class StaticBoxCollisionSystem : IEntitySystem
{
    private const float SkinWidth = 0.002f;
    private const float MinimumClosingSpeedForDamage = 2f;
    private const float CollisionDamageEnergyPerPoint = 1_500f;
    private const float MaximumDamagePerImpact = 50f;
    private const float DamageRayExtraReach = 4f;
    private const int MaximumContactsPerStep = 6;
    private const int MaximumPenetrationCorrections = 6;
    private const float Restitution = 0.18f;
    private const float Friction = 0.28f;

    private readonly OrientedBox3[] _obstacles;

    public StaticBoxCollisionSystem(IEnumerable<DebugArenaPrimitive>? geometry = null)
    {
        IEnumerable<DebugArenaPrimitive> source = geometry ?? DebugArenaGeometry.Primitives;
        _obstacles = source
            .Where(static primitive => primitive.IsObstacle)
            .Select(static primitive => new OrientedBox3(
                primitive.Center,
                primitive.Dimensions * 0.5f,
                primitive.Rotation))
            .ToArray();

        if (_obstacles.Length == 0)
            throw new ArgumentException("Для collision system нужен хотя бы один статический коллайдер.", nameof(geometry));
    }

    public int ColliderCount => _obstacles.Length;

    /// <summary>Последний результат диагностики удара, полезен для тестов стенда и будущего debug HUD.</summary>
    public float LastImpactClosingSpeed { get; private set; }
    public float LastImpactEnergy { get; private set; }
    public int LastImpactDamage { get; private set; }
    public long LastImpactTargetBlockId { get; private set; }
    public DamageOutcome LastImpactDamageOutcome { get; private set; }

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (deltaSeconds <= 1e-6f)
            return;

        LastImpactClosingSpeed = 0f;
        LastImpactEnergy = 0f;
        LastImpactDamage = 0;
        LastImpactTargetBlockId = 0;
        LastImpactDamageOutcome = DamageOutcome.None;

        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            if (!entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? ship)
                || ship is null)
                continue;

            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            BlockStructure structure = ship.Structure;

            if (structure.IsDestroyed || !TryGetShipHalfExtents(structure, out Vector3 halfExtents))
                continue;

            float actualMass = structure.Stats.TotalMass;
            if (float.IsFinite(actualMass) && actualMass > 1e-3f)
                physics.SetMass(actualMass);

            // KinematicMovementSystem уже применил velocity * dt. Возвращаем трансформ к
            // началу шага и повторно проходим оставшееся время с учётом контактов.
            Vector3 integratedPosition = transform.Position;
            Vector3 intendedDisplacement = physics.LinearVelocity * deltaSeconds;
            if (!IsFinite(intendedDisplacement))
                continue;

            transform.Position = integratedPosition - intendedDisplacement;
            float remainingTime = deltaSeconds;

            for (int contactIndex = 0; contactIndex < MaximumContactsPerStep; contactIndex++)
            {
                if (TryFindPenetration(transform, halfExtents, out OrientedBox3 overlappingObstacle,
                        out Vector3 penetrationNormal, out float penetration))
                {
                    OrientedBox3 shipBox = CreateShipBox(transform, halfExtents);
                    Vector3 contactPoint = GetContactPoint(shipBox, overlappingObstacle, penetrationNormal);
                    float closingSpeed = ResolveImpact(
                        transform, physics, structure, contactPoint, penetrationNormal);

                    transform.Position += penetrationNormal * (penetration + SkinWidth);
                    RecordImpactDamage(transform, structure, halfExtents, contactPoint,
                        penetrationNormal, closingSpeed);
                    continue;
                }

                Vector3 displacement = physics.LinearVelocity * remainingTime;
                if (!IsFinite(displacement) || displacement.LengthSquared() <= 1e-10f)
                    break;

                OrientedBox3 movingBox = CreateShipBox(transform, halfExtents);
                if (!TryFindEarliestSweep(movingBox, displacement,
                        out OrientedBox3 obstacle, out float timeOfImpact, out Vector3 normal))
                {
                    transform.Position += displacement;
                    remainingTime = 0f;
                    break;
                }

                timeOfImpact = Math.Clamp(timeOfImpact, 0f, 1f);
                transform.Position += displacement * timeOfImpact;

                OrientedBox3 impactBox = CreateShipBox(transform, halfExtents);
                Vector3 impactPoint = GetContactPoint(impactBox, obstacle, normal);
                float impactClosingSpeed = ResolveImpact(
                    transform, physics, structure, impactPoint, normal);

                transform.Position += normal * SkinWidth;
                RecordImpactDamage(transform, structure, halfExtents, impactPoint,
                    normal, impactClosingSpeed);

                remainingTime *= 1f - timeOfImpact;
                if (remainingTime <= 1e-5f)
                    break;
            }

            // Из-за вращения и погрешностей float может остаться небольшой overlap.
            // Финальные итерации устраняют проникновение, не добавляя повторный урон.
            for (int correction = 0; correction < MaximumPenetrationCorrections; correction++)
            {
                if (!TryFindPenetration(transform, halfExtents, out _,
                        out Vector3 normal, out float penetration))
                    break;

                transform.Position += normal * (penetration + SkinWidth);
                RemoveInwardVelocity(physics, normal);
            }
        }
    }

    private bool TryFindPenetration(
        TransformComponent transform,
        Vector3 halfExtents,
        out OrientedBox3 obstacle,
        out Vector3 normal,
        out float penetration)
    {
        obstacle = default;
        normal = Vector3.Zero;
        penetration = float.PositiveInfinity;
        OrientedBox3 shipBox = CreateShipBox(transform, halfExtents);
        bool found = false;

        foreach (OrientedBox3 candidate in _obstacles)
        {
            if (!StaticBoxCollisionSolver.TryGetOverlap(
                    shipBox, candidate, out Vector3 candidateNormal, out float candidatePenetration))
                continue;

            if (candidatePenetration >= penetration)
                continue;

            found = true;
            obstacle = candidate;
            normal = candidateNormal;
            penetration = candidatePenetration;
        }

        return found;
    }

    private bool TryFindEarliestSweep(
        OrientedBox3 moving,
        Vector3 displacement,
        out OrientedBox3 obstacle,
        out float timeOfImpact,
        out Vector3 normal)
    {
        obstacle = default;
        timeOfImpact = float.PositiveInfinity;
        normal = Vector3.Zero;
        bool found = false;

        foreach (OrientedBox3 candidate in _obstacles)
        {
            if (!StaticBoxCollisionSolver.TrySweep(
                    moving, displacement, candidate, out float candidateTime, out Vector3 candidateNormal)
                || candidateTime >= timeOfImpact)
                continue;

            found = true;
            obstacle = candidate;
            timeOfImpact = candidateTime;
            normal = candidateNormal;
        }

        return found;
    }

    private static OrientedBox3 CreateShipBox(TransformComponent transform, Vector3 halfExtents) =>
        new(transform.Position, halfExtents, transform.Rotation);

    private static bool TryGetShipHalfExtents(BlockStructure structure, out Vector3 halfExtents)
    {
        Vector3 min = structure.Stats.BoundsMin;
        Vector3 max = structure.Stats.BoundsMax;
        halfExtents = Vector3.Max(Vector3.Abs(min), Vector3.Abs(max));

        return IsFinite(halfExtents)
            && halfExtents.X > 0.01f
            && halfExtents.Y > 0.01f
            && halfExtents.Z > 0.01f;
    }

    private static Vector3 GetContactPoint(
        OrientedBox3 ship,
        OrientedBox3 obstacle,
        Vector3 normal)
    {
        // Tangential coordinates are anchored to the ship face. The static wall can be
        // much taller/wider than the actual hull, so averaging both face centers could place
        // the impact point outside the ship's real occupied area and miss the damaged block.
        Vector3 shipFace = FaceCenterToward(ship, -normal);
        Vector3 obstacleFace = FaceCenterToward(obstacle, normal);
        float obstaclePlane = Vector3.Dot(obstacleFace, normal);
        float shipPlane = Vector3.Dot(shipFace, normal);
        return shipFace + normal * ((obstaclePlane - shipPlane) * 0.5f);
    }

    private static Vector3 FaceCenterToward(OrientedBox3 box, Vector3 direction)
    {
        Vector3 point = box.Center;
        Vector3 axisX = box.AxisX;
        Vector3 axisY = box.AxisY;
        Vector3 axisZ = box.AxisZ;

        float x = Vector3.Dot(axisX, direction);
        float y = Vector3.Dot(axisY, direction);
        float z = Vector3.Dot(axisZ, direction);

        if (MathF.Abs(x) > 1e-4f)
            point += axisX * (MathF.Sign(x) * box.HalfExtents.X);
        if (MathF.Abs(y) > 1e-4f)
            point += axisY * (MathF.Sign(y) * box.HalfExtents.Y);
        if (MathF.Abs(z) > 1e-4f)
            point += axisZ * (MathF.Sign(z) * box.HalfExtents.Z);

        return point;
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

        // Трение не может изменить знак нормальной скорости и ограничено mu * normalImpulse.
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
        BlockStructure structure,
        Vector3 halfExtents,
        Vector3 worldContactPoint,
        Vector3 worldNormal,
        float closingSpeed)
    {
        LastImpactClosingSpeed = closingSpeed;
        LastImpactDamageOutcome = ApplyImpactDamage(
            transform,
            structure,
            halfExtents,
            worldContactPoint,
            worldNormal,
            closingSpeed,
            out long targetId,
            out int damage,
            out float energy);
        LastImpactTargetBlockId = targetId;
        LastImpactDamage = damage;
        LastImpactEnergy = energy;
    }

    private static DamageOutcome ApplyImpactDamage(
        TransformComponent transform,
        BlockStructure structure,
        Vector3 halfExtents,
        Vector3 worldContactPoint,
        Vector3 worldNormal,
        float closingSpeed,
        out long targetInstanceId,
        out int damage,
        out float impactEnergy)
    {
        targetInstanceId = 0;
        damage = 0;
        impactEnergy = 0f;

        if (!float.IsFinite(closingSpeed) || closingSpeed < MinimumClosingSpeedForDamage
            || structure.IsDestroyed)
            return DamageOutcome.None;

        impactEnergy = 0.5f * structure.Stats.TotalMass * closingSpeed * closingSpeed;
        if (!float.IsFinite(impactEnergy) || impactEnergy < CollisionDamageEnergyPerPoint)
            return DamageOutcome.None;

        damage = (int)Math.Clamp(
            Math.Floor(impactEnergy / CollisionDamageEnergyPerPoint),
            1d,
            MaximumDamagePerImpact);

        Quaternion inverseRotation = Quaternion.Inverse(transform.Rotation);
        Vector3 localNormal = Vector3.Normalize(Vector3.Transform(worldNormal, inverseRotation));
        Vector3 localContact = Vector3.Transform(
            worldContactPoint - transform.Position,
            inverseRotation);

        // Коллайдер корабля — консервативный OBB, поэтому точка его контакта может попасть
        // в пустоту вогнутого корпуса. Ищем настоящий spatial-блок, который сильнее всего
        // выступает на сторону удара, а среди почти одинаковых граней выбираем ближайший.
        Vector3 targetHitPoint = Vector3.Zero;
        float nearestSurfacePlane = float.PositiveInfinity;
        float nearestTangentialDistanceSquared = float.PositiveInfinity;

        foreach (SpatialBlock block in structure.EnumerateSpatialBlocks())
        {
            BlockDefinition? definition = structure.Registry.Find(block.Block.Id);
            if (definition is null || block.Block.Health == 0)
                continue;

            Vector3 surfacePoint = definition.ShapeGeometry.GetSupportPoint(
                block.Geometry, -localNormal);
            Vector3 delta = surfacePoint - localContact;
            float planeDistance = Vector3.Dot(delta, localNormal);
            Vector3 tangentialDelta = delta - localNormal * planeDistance;
            float tangentialDistanceSquared = tangentialDelta.LengthSquared();
            if (!float.IsFinite(planeDistance) || !float.IsFinite(tangentialDistanceSquared))
                continue;

            bool isCloserToObstacle = planeDistance < nearestSurfacePlane - 0.05f;
            bool isSameLeadingSurface = MathF.Abs(planeDistance - nearestSurfacePlane) <= 0.05f;
            bool isBetterTangentialMatch = tangentialDistanceSquared < nearestTangentialDistanceSquared;
            if (!isCloserToObstacle && !(isSameLeadingSurface && isBetterTangentialMatch))
                continue;

            nearestSurfacePlane = planeDistance;
            nearestTangentialDistanceSquared = tangentialDistanceSquared;
            targetInstanceId = block.InstanceId;
            // Смещаемся чуть внутрь материала, чтобы не попасть точно на плавающую границу.
            targetHitPoint = surfacePoint + localNormal * 0.005f;
        }

        if (targetInstanceId == 0)
            return DamageOutcome.None;

        return BlockConnectivitySystem.DamageSpatialBlock(
            structure, targetInstanceId, targetHitPoint, damage);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
