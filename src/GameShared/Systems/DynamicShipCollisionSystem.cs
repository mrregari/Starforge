using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Physics;

namespace GameShared.Systems;

/// <summary>
/// Авторитетные столкновения двух динамических кораблей в одном SectorRuntime.
/// Broadphase использует границы конструкций и OBB отдельных блоков, narrowphase —
/// фактические convex hull блоков. Реакция учитывает массу, COM и полный тензор инерции.
/// </summary>
public sealed class DynamicShipCollisionSystem(PhysicsStepContext? stepContext = null) : IEntitySystem
{
    private readonly PhysicsStepContext? _stepContext = stepContext;

    private const float Restitution = 0.08f;
    private const float Friction = 0.24f;
    private const float PositionSlop = 0.005f;
    private const float PositionCorrectionPercent = 0.65f;
    private const float MinimumClosingSpeed = 1e-3f;

    public int LastBodyCount { get; private set; }
    public int LastBroadphasePairCount { get; private set; }
    public int LastNarrowphaseTestCount { get; private set; }
    public int LastResolvedContactCount { get; private set; }
    public int LastSweptContactCount { get; private set; }
    public long LastFirstEntityId { get; private set; }
    public long LastSecondEntityId { get; private set; }
    public Vector3 LastContactPoint { get; private set; }
    public Vector3 LastContactNormal { get; private set; }
    public float LastPenetration { get; private set; }
    public float LastNormalImpulse { get; private set; }

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        ResetDiagnostics();
        if (deltaSeconds <= 1e-6f)
            return;

        List<CollisionBody> bodies = GatherBodies(entities);
        LastBodyCount = bodies.Count;

        // Стабильный порядок пар нужен для повторяемости server-authoritative simulation.
        bodies.Sort(static (first, second) => first.Entity.Id.CompareTo(second.Entity.Id));

        for (int firstIndex = 0; firstIndex < bodies.Count; firstIndex++)
        {
            CollisionBody first = bodies[firstIndex];
            for (int secondIndex = firstIndex + 1; secondIndex < bodies.Count; secondIndex++)
            {
                CollisionBody second = bodies[secondIndex];
                if (!first.SweptBounds.Overlaps(second.SweptBounds))
                    continue;

                LastBroadphasePairCount++;
                if (!TryFindContact(first, second, out CollisionContact contact))
                    continue;

                if (contact.IsSwept)
                {
                    ResolveSweptContact(first, second, contact, deltaSeconds);
                    LastSweptContactCount++;
                }
                else
                {
                    ResolveContact(first, second, contact);
                }
                // Контакт меняет траекторию тел внутри текущего шага. Старую линейную
                // траекторию больше нельзя использовать для CCD с третьим кораблём.
                first.InvalidateMotionHistory();
                second.InvalidateMotionHistory();
                // Обновляем broadphase перед следующей парой.
                first.Refresh();
                second.Refresh();
                LastResolvedContactCount++;
                LastFirstEntityId = first.Entity.Id;
                LastSecondEntityId = second.Entity.Id;
                LastContactPoint = contact.Point;
                LastContactNormal = contact.Normal;
                LastPenetration = contact.Penetration;
            }
        }
    }

    private static List<CollisionBody> GatherBodies(EntityManager entities)
    {
        var result = new List<CollisionBody>();
        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            if (!entity.TryGetComponent<ShipStructureComponent>(
                    out ShipStructureComponent? ship) || ship is null)
            {
                continue;
            }

            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            BlockStructure structure = ship.Structure;
            if (structure.IsDestroyed || structure.SpatialBlockCount == 0)
                continue;

            float actualMass = structure.Stats.TotalMass;
            if (!float.IsFinite(actualMass) || actualMass <= 1e-3f)
                continue;

            physics.SetMass(actualMass);
            PhysicsStepPose startPose = default;
            bool hasStepHistory = _stepContext is not null
                && _stepContext.TryGetStartPose(entity.Id, out startPose);
            Vector3 startPosition = hasStepHistory ? startPose.Position : transform.Position;
            Quaternion startRotation = hasStepHistory ? startPose.Rotation : transform.Rotation;
            var localColliders = new List<LocalBlockCollider>();

            foreach (SpatialBlock block in structure.EnumerateSpatialBlocks())
            {
                if (block.Block.Health == 0
                    || !structure.IsSpatialBlockConnected(block.InstanceId))
                {
                    continue;
                }

                BlockDefinition? definition = structure.Registry.Find(block.Block.Id);
                if (definition is null)
                    continue;

                localColliders.Add(new LocalBlockCollider(
                    definition.ShapeGeometry, block.Geometry));
            }

            if (localColliders.Count == 0)
                continue;

            var body = new CollisionBody(
                entity,
                transform,
                physics,
                structure,
                actualMass,
                structure.Stats.InertiaTensor,
                localColliders.ToArray(),
                hasStepHistory,
                startPosition,
                startRotation);
            body.Refresh();
            result.Add(body);
        }

        return result;
    }

    private bool TryFindContact(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact contact)
    {
        contact = default;
        float deepestPenetration = 0f;
        bool found = false;

        foreach (BlockCollider firstBlock in first.Blocks)
        foreach (BlockCollider secondBlock in second.Blocks)
        {
            if (!StaticBoxCollisionSolver.TryGetOverlap(
                    firstBlock.Broadphase,
                    secondBlock.Broadphase,
                    out _,
                    out _))
            {
                continue;
            }

            LastNarrowphaseTestCount++;
            if (!ConvexBlockCollision.TryGetOverlap(
                    firstBlock.Shape,
                    firstBlock.Geometry,
                    secondBlock.Shape,
                    secondBlock.Geometry,
                    out Vector3 normal,
                    out float penetration))
            {
                continue;
            }

            if (penetration <= deepestPenetration)
                continue;

            Vector3 firstSurface = GetSupportFeatureCenter(
                firstBlock.Shape, firstBlock.Geometry, -normal);
            Vector3 secondSurface = GetSupportFeatureCenter(
                secondBlock.Shape, secondBlock.Geometry, normal);

            deepestPenetration = penetration;
            contact = new CollisionContact(
                (firstSurface + secondSurface) * 0.5f,
                normal,
                penetration);
            found = true;
        }

        return found || TryFindSweptContact(first, second, out contact);
    }

    private bool TryFindSweptContact(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact contact)
    {
        contact = default;
        if (!first.CanUseStepHistory || !second.CanUseStepHistory
            || HasRotated(first.StartRotation, first.Transform.Rotation)
            || HasRotated(second.StartRotation, second.Transform.Rotation))
        {
            return false;
        }

        Vector3 firstDisplacement = first.Transform.Position - first.StartPosition;
        Vector3 secondDisplacement = second.Transform.Position - second.StartPosition;
        Vector3 relativeDisplacement = firstDisplacement - secondDisplacement;
        float relativeLengthSquared = relativeDisplacement.LengthSquared();
        if (!float.IsFinite(relativeLengthSquared) || relativeLengthSquared <= 1e-10f)
            return false;

        float earliestTime = float.PositiveInfinity;
        bool found = false;
        foreach (LocalBlockCollider firstBlock in first.LocalBlocks)
        foreach (LocalBlockCollider secondBlock in second.LocalBlocks)
        {
            BlockInstanceGeometry firstStartGeometry = ToWorldGeometry(
                first.StartPosition, first.StartRotation, firstBlock.Geometry);
            BlockInstanceGeometry secondStartGeometry = ToWorldGeometry(
                second.StartPosition, second.StartRotation, secondBlock.Geometry);
            OrientedBox3 firstStartBounds = ToBroadphaseBox(firstStartGeometry);
            OrientedBox3 secondStartBounds = ToBroadphaseBox(secondStartGeometry);

            if (!StaticBoxCollisionSolver.TrySweep(
                    firstStartBounds, relativeDisplacement, secondStartBounds,
                    out _, out _))
            {
                continue;
            }

            LastNarrowphaseTestCount++;
            // Начальное пересечение — задача дискретного solver предыдущего/текущего шага,
            // а не новый swept impact при расхождении тел.
            if (ConvexBlockCollision.TryGetOverlap(
                    firstBlock.Shape, firstStartGeometry,
                    secondBlock.Shape, secondStartGeometry,
                    out _, out _))
            {
                continue;
            }

            if (!ConvexBlockCollision.TrySweep(
                    firstBlock.Shape,
                    firstStartGeometry,
                    relativeDisplacement,
                    secondBlock.Shape,
                    secondStartGeometry,
                    out float timeOfImpact,
                    out Vector3 normal))
            {
                continue;
            }

            if (timeOfImpact >= earliestTime)
                continue;

            BlockInstanceGeometry firstImpactGeometry = TranslateGeometry(
                firstStartGeometry, firstDisplacement * timeOfImpact);
            BlockInstanceGeometry secondImpactGeometry = TranslateGeometry(
                secondStartGeometry, secondDisplacement * timeOfImpact);
            Vector3 firstSurface = GetSupportFeatureCenter(
                firstBlock.Shape, firstImpactGeometry, -normal);
            Vector3 secondSurface = GetSupportFeatureCenter(
                secondBlock.Shape, secondImpactGeometry, normal);

            earliestTime = timeOfImpact;
            contact = new CollisionContact(
                (firstSurface + secondSurface) * 0.5f,
                normal,
                0f,
                IsSwept: true,
                TimeOfImpact: timeOfImpact);
            found = true;
        }

        return found;
    }

    private static bool HasRotated(Quaternion start, Quaternion end)
    {
        float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(start, end)), 0f, 1f);
        float angle = 2f * MathF.Acos(dot);
        return !float.IsFinite(angle) || angle > 1e-4f;
    }

    private static void ResolveSweptContact(
        CollisionBody first,
        CollisionBody second,
        CollisionContact contact,
        float deltaSeconds)
    {
        Vector3 firstDisplacement = first.Transform.Position - first.StartPosition;
        Vector3 secondDisplacement = second.Transform.Position - second.StartPosition;
        float timeOfImpact = Math.Clamp(contact.TimeOfImpact, 0f, 1f);

        first.Transform.Position = first.StartPosition + firstDisplacement * timeOfImpact;
        second.Transform.Position = second.StartPosition + secondDisplacement * timeOfImpact;
        first.Transform.Rotation = first.StartRotation;
        second.Transform.Rotation = second.StartRotation;

        ResolveContact(first, second, contact with { Penetration = 0f });

        float remainingSeconds = deltaSeconds * (1f - timeOfImpact);
        if (remainingSeconds <= 1e-6f)
            return;

        first.Transform.Position += first.Physics.LinearVelocity * remainingSeconds;
        second.Transform.Position += second.Physics.LinearVelocity * remainingSeconds;
        first.Transform.Rotation = ApplyAngularDisplacement(
            first.Transform.Rotation, first.Physics.AngularVelocity * remainingSeconds);
        second.Transform.Rotation = ApplyAngularDisplacement(
            second.Transform.Rotation, second.Physics.AngularVelocity * remainingSeconds);
    }

    private static BlockInstanceGeometry TranslateGeometry(
        BlockInstanceGeometry geometry,
        Vector3 displacement) =>
        new(geometry.Center + displacement, geometry.Dimensions, geometry.Orientation);

    private static OrientedBox3 ToBroadphaseBox(BlockInstanceGeometry geometry) =>
        new(geometry.Center, geometry.Dimensions.Value * 0.5f, geometry.Orientation);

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

    private void ResolveContact(
        CollisionBody first,
        CollisionBody second,
        CollisionContact contact)
    {
        Vector3 firstWorldCenterOfMass = GetWorldCenterOfMass(first);
        Vector3 secondWorldCenterOfMass = GetWorldCenterOfMass(second);
        Vector3 firstArm = contact.Point - firstWorldCenterOfMass;
        Vector3 secondArm = contact.Point - secondWorldCenterOfMass;
        Vector3 normal = contact.Normal;

        Vector3 relativeVelocity =
            GetContactVelocity(first.Physics, firstArm)
            - GetContactVelocity(second.Physics, secondArm);
        float normalSpeed = Vector3.Dot(relativeVelocity, normal);
        float normalImpulseMagnitude = 0f;

        float inverseFirstMass = 1f / first.Mass;
        float inverseSecondMass = 1f / second.Mass;
        float inverseMassSum = inverseFirstMass + inverseSecondMass;

        if (float.IsFinite(normalSpeed) && normalSpeed < -MinimumClosingSpeed)
        {
            float inverseEffectiveMass =
                GetInverseEffectiveMass(first, firstArm, normal)
                + GetInverseEffectiveMass(second, secondArm, normal);

            if (!float.IsFinite(inverseEffectiveMass) || inverseEffectiveMass <= 1e-8f)
                inverseEffectiveMass = inverseMassSum;

            normalImpulseMagnitude =
                -(1f + Restitution) * normalSpeed / inverseEffectiveMass;

            if (float.IsFinite(normalImpulseMagnitude) && normalImpulseMagnitude > 0f)
            {
                Vector3 normalImpulse = normal * normalImpulseMagnitude;
                ApplyImpulse(first, firstArm, normalImpulse);
                ApplyImpulse(second, secondArm, -normalImpulse);

                // Ограниченный кулоновский импульс трения после нормального импульса.
                relativeVelocity =
                    GetContactVelocity(first.Physics, firstArm)
                    - GetContactVelocity(second.Physics, secondArm);
                Vector3 tangentVelocity =
                    relativeVelocity - normal * Vector3.Dot(relativeVelocity, normal);
                float tangentSpeed = tangentVelocity.Length();

                if (float.IsFinite(tangentSpeed) && tangentSpeed > 1e-4f)
                {
                    Vector3 tangent = tangentVelocity / tangentSpeed;
                    float inverseTangentMass =
                        GetInverseEffectiveMass(first, firstArm, tangent)
                        + GetInverseEffectiveMass(second, secondArm, tangent);

                    if (float.IsFinite(inverseTangentMass) && inverseTangentMass > 1e-8f)
                    {
                        float tangentImpulseMagnitude = -tangentSpeed / inverseTangentMass;
                        float maximumFrictionImpulse = Friction * normalImpulseMagnitude;
                        tangentImpulseMagnitude = Math.Clamp(
                            tangentImpulseMagnitude,
                            -maximumFrictionImpulse,
                            maximumFrictionImpulse);

                        Vector3 tangentImpulse = tangent * tangentImpulseMagnitude;
                        ApplyImpulse(first, firstArm, tangentImpulse);
                        ApplyImpulse(second, secondArm, -tangentImpulse);
                    }
                }
            }
        }

        LastNormalImpulse = normalImpulseMagnitude;

        // Раздвигаем оба тела пропорционально обратной массе. Это устраняет остаточное
        // проникновение, не перемещая неподвижный/более тяжёлый корабль как лёгкий.
        float correctionDepth = MathF.Max(contact.Penetration - PositionSlop, 0f);
        if (correctionDepth <= 0f || inverseMassSum <= 1e-8f)
            return;

        float correctionMagnitude =
            correctionDepth * PositionCorrectionPercent / inverseMassSum;
        first.Transform.Position += normal * (correctionMagnitude * inverseFirstMass);
        second.Transform.Position -= normal * (correctionMagnitude * inverseSecondMass);
    }

    private static Vector3 GetWorldCenterOfMass(CollisionBody body) =>
        body.Transform.Position
        + Vector3.Transform(body.Structure.Stats.CenterOfMass, body.Transform.Rotation);

    private static Vector3 GetContactVelocity(PhysicsComponent physics, Vector3 arm) =>
        physics.LinearVelocity + Vector3.Cross(physics.AngularVelocity, arm);

    private static float GetInverseEffectiveMass(
        CollisionBody body,
        Vector3 arm,
        Vector3 direction)
    {
        float inverseMass = 1f / body.Mass;
        Quaternion rotation = body.Transform.Rotation;
        Quaternion inverseRotation = Quaternion.Inverse(rotation);
        Vector3 angularImpulseLocal = Vector3.Transform(
            Vector3.Cross(arm, direction), inverseRotation);

        if (!body.Inertia.TrySolve(angularImpulseLocal, out Vector3 angularResponseLocal))
            return inverseMass;

        Vector3 angularResponseWorld = Vector3.Transform(angularResponseLocal, rotation);
        float angularContribution = Vector3.Dot(
            direction, Vector3.Cross(angularResponseWorld, arm));
        float result = inverseMass + angularContribution;
        return float.IsFinite(result) && result > 0f ? result : inverseMass;
    }

    private static void ApplyImpulse(
        CollisionBody body,
        Vector3 arm,
        Vector3 impulse)
    {
        body.Physics.LinearVelocity += impulse / body.Mass;

        Quaternion rotation = body.Transform.Rotation;
        Quaternion inverseRotation = Quaternion.Inverse(rotation);
        Vector3 angularImpulseLocal = Vector3.Transform(
            Vector3.Cross(arm, impulse), inverseRotation);

        if (body.Inertia.TrySolve(angularImpulseLocal, out Vector3 angularDeltaLocal))
        {
            body.Physics.AngularVelocity += Vector3.Transform(angularDeltaLocal, rotation);
        }
    }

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

    private static BlockInstanceGeometry ToWorldGeometry(
        TransformComponent transform,
        BlockInstanceGeometry localGeometry) =>
        ToWorldGeometry(transform.Position, transform.Rotation, localGeometry);

    private static BlockInstanceGeometry ToWorldGeometry(
        Vector3 position,
        Quaternion rotation,
        BlockInstanceGeometry localGeometry)
    {
        Vector3 center = position
            + Vector3.Transform(localGeometry.Center, rotation);
        Quaternion orientation = Quaternion.Normalize(
            Quaternion.Multiply(rotation, localGeometry.Orientation));
        return new BlockInstanceGeometry(center, localGeometry.Dimensions, orientation);
    }

    private void ResetDiagnostics()
    {
        LastBodyCount = 0;
        LastBroadphasePairCount = 0;
        LastNarrowphaseTestCount = 0;
        LastResolvedContactCount = 0;
        LastSweptContactCount = 0;
        LastFirstEntityId = 0;
        LastSecondEntityId = 0;
        LastContactPoint = Vector3.Zero;
        LastContactNormal = Vector3.Zero;
        LastPenetration = 0f;
        LastNormalImpulse = 0f;
    }

    private sealed class CollisionBody
    {
        public CollisionBody(
            Entity entity,
            TransformComponent transform,
            PhysicsComponent physics,
            BlockStructure structure,
            float mass,
            StructureInertiaTensor inertia,
            LocalBlockCollider[] localBlocks,
            bool hasStepHistory,
            Vector3 startPosition,
            Quaternion startRotation)
        {
            Entity = entity;
            Transform = transform;
            Physics = physics;
            Structure = structure;
            Mass = mass;
            Inertia = inertia;
            LocalBlocks = localBlocks;
            HasStepHistory = hasStepHistory;
            StartPosition = startPosition;
            StartRotation = startRotation;
            StartBounds = hasStepHistory
                ? BuildBounds(localBlocks, startPosition, startRotation)
                : WorldBounds.Empty;
        }

        public Entity Entity { get; }
        public TransformComponent Transform { get; }
        public PhysicsComponent Physics { get; }
        public BlockStructure Structure { get; }
        public float Mass { get; }
        public StructureInertiaTensor Inertia { get; }
        public LocalBlockCollider[] LocalBlocks { get; }
        public bool CanUseStepHistory { get; private set; } = hasStepHistory;
        public Vector3 StartPosition { get; }
        public Quaternion StartRotation { get; }
        public WorldBounds StartBounds { get; }
        public BlockCollider[] Blocks { get; private set; } = [];
        public WorldBounds Bounds { get; private set; } = WorldBounds.Empty;
        public WorldBounds SweptBounds => CanUseStepHistory ? Bounds.Union(StartBounds) : Bounds;

        public void InvalidateMotionHistory() => CanUseStepHistory = false;

        public void Refresh()
        {
            var worldBlocks = new BlockCollider[LocalBlocks.Length];
            WorldBounds bounds = WorldBounds.Empty;
            for (int index = 0; index < LocalBlocks.Length; index++)
            {
                LocalBlockCollider local = LocalBlocks[index];
                BlockInstanceGeometry worldGeometry = ToWorldGeometry(Transform, local.Geometry);
                OrientedBox3 broadphase = ToBroadphaseBox(worldGeometry);
                worldBlocks[index] = new BlockCollider(
                    local.Shape, worldGeometry, broadphase);
                bounds = bounds.Include(broadphase);
            }

            Blocks = worldBlocks;
            Bounds = bounds;
        }

        private static WorldBounds BuildBounds(
            LocalBlockCollider[] blocks,
            Vector3 position,
            Quaternion rotation)
        {
            WorldBounds bounds = WorldBounds.Empty;
            foreach (LocalBlockCollider block in blocks)
            {
                BlockInstanceGeometry geometry = ToWorldGeometry(position, rotation, block.Geometry);
                bounds = bounds.Include(ToBroadphaseBox(geometry));
            }

            return bounds;
        }
    }

    private readonly record struct LocalBlockCollider(
        ConvexBlockShape Shape,
        BlockInstanceGeometry Geometry);

    private readonly record struct BlockCollider(
        ConvexBlockShape Shape,
        BlockInstanceGeometry Geometry,
        OrientedBox3 Broadphase);

    private readonly record struct CollisionContact(
        Vector3 Point,
        Vector3 Normal,
        float Penetration,
        bool IsSwept = false,
        float TimeOfImpact = 0f);

    private readonly record struct WorldBounds(
        Vector3 Minimum,
        Vector3 Maximum,
        bool IsValid)
    {
        public static WorldBounds Empty =>
            new(new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity), false);

        public WorldBounds Include(OrientedBox3 box)
        {
            Vector3 radius = new(
                box.ProjectedRadius(Vector3.UnitX),
                box.ProjectedRadius(Vector3.UnitY),
                box.ProjectedRadius(Vector3.UnitZ));
            Vector3 minimum = box.Center - radius;
            Vector3 maximum = box.Center + radius;

            if (!IsValid)
                return new WorldBounds(minimum, maximum, true);

            return new WorldBounds(
                Vector3.Min(Minimum, minimum),
                Vector3.Max(Maximum, maximum),
                true);
        }

        public WorldBounds Union(WorldBounds other)
        {
            if (!IsValid)
                return other;
            if (!other.IsValid)
                return this;

            return new WorldBounds(
                Vector3.Min(Minimum, other.Minimum),
                Vector3.Max(Maximum, other.Maximum),
                true);
        }

        public bool Overlaps(WorldBounds other) =>
            IsValid && other.IsValid
            && Minimum.X <= other.Maximum.X && Maximum.X >= other.Minimum.X
            && Minimum.Y <= other.Maximum.Y && Maximum.Y >= other.Minimum.Y
            && Minimum.Z <= other.Maximum.Z && Maximum.Z >= other.Minimum.Z;
    }
}
