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
    private const int ManifoldSolverIterations = 8;
    private const int MaximumManifoldPoints = 4;

    public int LastBodyCount { get; private set; }
    public int LastBroadphasePairCount { get; private set; }
    public int LastNarrowphaseTestCount { get; private set; }
    public int LastResolvedContactCount { get; private set; }
    public int LastSweptContactCount { get; private set; }
    public int LastResolvedManifoldCount { get; private set; }
    public int LastResolvedManifoldPointCount { get; private set; }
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
                if (!TryFindContacts(first, second, out CollisionContact[] contacts))
                    continue;

                // Все независимые плоскости контакта пары решаются в одном fixed step.
                // Обновляем геометрию тел после всей группы, а не между manifold'ами.
                foreach (CollisionContact contact in contacts)
                {
                    if (contact.IsSwept)
                    {
                        ResolveSweptContact(first, second, contact, deltaSeconds);
                        LastSweptContactCount++;
                    }
                    else
                    {
                        ResolveContact(first, second, contact);
                    }

                    LastResolvedManifoldCount++;
                    LastResolvedManifoldPointCount += contact.Points.Length;
                    LastFirstEntityId = first.Entity.Id;
                    LastSecondEntityId = second.Entity.Id;
                    LastContactPoint = contact.Point;
                    LastContactNormal = contact.Normal;
                    LastPenetration = MathF.Max(LastPenetration, contact.Penetration);
                }

                // Счётчик контактов сохраняет прежнюю семантику: одна пара тел,
                // независимо от числа независимых manifold-групп.
                LastResolvedContactCount++;

                // Контакт меняет траекторию тел внутри текущего шага. Старую линейную
                // траекторию больше нельзя использовать для CCD с третьим кораблём.
                first.InvalidateMotionHistory();
                second.InvalidateMotionHistory();
                // Обновляем broadphase перед следующей парой.
                first.Refresh();
                second.Refresh();
            }
        }
    }

    private List<CollisionBody> GatherBodies(EntityManager entities)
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
            Vector3 angularDisplacement = hasStepHistory
                ? GetAngularDisplacement(startRotation, transform.Rotation)
                : Vector3.Zero;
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
                startRotation,
                angularDisplacement);
            body.Refresh();
            result.Add(body);
        }

        return result;
    }

    private bool TryFindContacts(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact[] contacts)
    {
        contacts = [];
        var candidates = new List<BlockContactCandidate>();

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
            if (!ConvexBlockCollision.TryGetContactManifold(
                    firstBlock.Shape,
                    firstBlock.Geometry,
                    secondBlock.Shape,
                    secondBlock.Geometry,
                    out Vector3 normal,
                    out float penetration,
                    out Vector3[] points,
                    MaximumManifoldPoints))
            {
                continue;
            }

            // SAT возвращает нормаль от B к A, но у составного корабля отдельные блоки
            // могут уже оказаться по разные стороны друг друга из-за глубокого перекрытия.
            // Для одной пары rigid bodies фиксируем полусферу по центрам масс кораблей,
            // чтобы локальные пары блоков не создавали встречные импульсы при расхождении.
            Vector3 bodyCenterDirection =
                GetWorldCenterOfMass(first) - GetWorldCenterOfMass(second);
            float normalAlignment = Vector3.Dot(normal, bodyCenterDirection);

            // Если центры масс не задают направление для этой плоскости (боковой контакт),
            // используем локальный вектор между центрами конкретных блоков.
            if (MathF.Abs(normalAlignment) <= 1e-5f)
            {
                Vector3 blockCenterDirection =
                    firstBlock.Geometry.Center - secondBlock.Geometry.Center;
                normalAlignment = Vector3.Dot(normal, blockCenterDirection);
            }

            if (normalAlignment < 0f)
                normal = -normal;

            candidates.Add(new BlockContactCandidate(normal, penetration, points));
        }

        if (candidates.Count == 0)
        {
            if (!TryFindSweptContact(first, second, out CollisionContact sweptContact))
                return false;

            contacts = [sweptContact];
            return true;
        }

        // Разные нормали означают разные физические плоскости контакта.
        // Не отбрасываем боковые/угловые контакты только потому, что другая группа глубже.
        var groups = new List<List<BlockContactCandidate>>();
        foreach (BlockContactCandidate candidate in candidates)
        {
            List<BlockContactCandidate>? matchingGroup = groups.FirstOrDefault(group =>
                Vector3.Dot(group[0].Normal, candidate.Normal) >= 0.94f);

            if (matchingGroup is null)
                groups.Add([candidate]);
            else
                matchingGroup.Add(candidate);
        }

        var manifolds = new List<CollisionContact>(groups.Count);
        foreach (List<BlockContactCandidate> group in groups
                     .OrderByDescending(group => group.Max(candidate => candidate.Penetration)))
        {
            BlockContactCandidate deepest = group
                .OrderByDescending(candidate => candidate.Penetration)
                .First();
            var mergedPoints = new List<Vector3>();
            float maximumPenetration = deepest.Penetration;

            foreach (BlockContactCandidate candidate in group)
            {
                maximumPenetration = MathF.Max(maximumPenetration, candidate.Penetration);
                foreach (Vector3 point in candidate.Points)
                {
                    if (mergedPoints.Any(existing =>
                            Vector3.DistanceSquared(existing, point) <= 1e-4f))
                    {
                        continue;
                    }

                    mergedPoints.Add(point);
                }
            }

            Vector3[] contactPoints = SelectContactPoints(
                mergedPoints, deepest.Normal, MaximumManifoldPoints);
            if (contactPoints.Length == 0)
                continue;

            manifolds.Add(new CollisionContact(
                contactPoints,
                deepest.Normal,
                maximumPenetration));
        }

        contacts = manifolds.ToArray();
        return contacts.Length > 0;
    }

    private bool TryFindSweptContact(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact contact)
    {
        contact = default;
        if (!first.CanUseStepHistory || !second.CanUseStepHistory)
            return false;

        Vector3 firstDisplacement = first.Transform.Position - first.StartPosition;
        Vector3 secondDisplacement = second.Transform.Position - second.StartPosition;
        float earliestTime = float.PositiveInfinity;
        bool found = false;

        foreach (LocalBlockCollider firstBlock in first.LocalBlocks)
        foreach (LocalBlockCollider secondBlock in second.LocalBlocks)
        {
            WorldBounds firstBlockBounds = BuildBlockSweptBounds(first, firstBlock);
            WorldBounds secondBlockBounds = BuildBlockSweptBounds(second, secondBlock);
            if (!firstBlockBounds.Overlaps(secondBlockBounds))
                continue;

            BlockInstanceGeometry firstStartGeometry = ToWorldGeometry(
                first.StartPosition, first.StartRotation, firstBlock.Geometry);
            BlockInstanceGeometry secondStartGeometry = ToWorldGeometry(
                second.StartPosition, second.StartRotation, secondBlock.Geometry);

            LastNarrowphaseTestCount++;
            if (!ConvexBlockCollision.TrySweepRotationalPair(
                    firstBlock.Shape,
                    firstStartGeometry,
                    first.StartPosition,
                    firstDisplacement,
                    first.AngularDisplacement,
                    secondBlock.Shape,
                    secondStartGeometry,
                    second.StartPosition,
                    secondDisplacement,
                    second.AngularDisplacement,
                    out float timeOfImpact,
                    out Vector3 normal,
                    out BlockInstanceGeometry firstImpactGeometry,
                    out BlockInstanceGeometry secondImpactGeometry))
            {
                continue;
            }

            if (timeOfImpact >= earliestTime)
                continue;

            Vector3 firstSurface = GetSupportFeatureCenter(
                firstBlock.Shape, firstImpactGeometry, -normal);
            Vector3 secondSurface = GetSupportFeatureCenter(
                secondBlock.Shape, secondImpactGeometry, normal);

            earliestTime = timeOfImpact;
            contact = new CollisionContact(
                [(firstSurface + secondSurface) * 0.5f],
                normal,
                0f,
                IsSwept: true,
                TimeOfImpact: timeOfImpact);
            found = true;
        }

        return found;
    }

    private static Vector3[] SelectContactPoints(
        IReadOnlyList<Vector3> points,
        Vector3 normal,
        int maximumPoints)
    {
        if (points.Count <= maximumPoints)
            return points.ToArray();

        (Vector3 axisU, Vector3 axisV) = BuildContactPlaneBasis(normal);
        var selected = new List<int>(maximumPoints);

        AddExtreme(point => Vector3.Dot(point, axisU));
        AddExtreme(point => -Vector3.Dot(point, axisU));
        AddExtreme(point => Vector3.Dot(point, axisV));
        AddExtreme(point => -Vector3.Dot(point, axisV));

        while (selected.Count < maximumPoints)
        {
            int bestIndex = -1;
            float bestDistance = float.NegativeInfinity;
            for (int candidate = 0; candidate < points.Count; candidate++)
            {
                if (selected.Contains(candidate))
                    continue;

                float nearestDistance = float.PositiveInfinity;
                foreach (int existing in selected)
                {
                    nearestDistance = MathF.Min(
                        nearestDistance,
                        Vector3.DistanceSquared(points[candidate], points[existing]));
                }

                if (nearestDistance <= bestDistance)
                    continue;
                bestDistance = nearestDistance;
                bestIndex = candidate;
            }

            if (bestIndex < 0)
                break;
            selected.Add(bestIndex);
        }

        return selected.Select(index => points[index]).ToArray();

        void AddExtreme(Func<Vector3, float> projection)
        {
            if (selected.Count >= maximumPoints)
                return;

            int bestIndex = 0;
            float bestValue = projection(points[0]);
            for (int index = 1; index < points.Count; index++)
            {
                float value = projection(points[index]);
                if (value <= bestValue)
                    continue;
                bestValue = value;
                bestIndex = index;
            }

            if (!selected.Contains(bestIndex))
                selected.Add(bestIndex);
        }
    }

    private static (Vector3 U, Vector3 V) BuildContactPlaneBasis(Vector3 normal)
    {
        Vector3 reference = MathF.Abs(Vector3.Dot(normal, Vector3.UnitX)) < 0.8f
            ? Vector3.UnitX
            : Vector3.UnitY;
        Vector3 axisU = Vector3.Normalize(Vector3.Cross(reference, normal));
        return (axisU, Vector3.Cross(normal, axisU));
    }

    private static WorldBounds BuildBlockSweptBounds(
        CollisionBody body,
        LocalBlockCollider block)
    {
        if (body.AngularDisplacement.LengthSquared() <= 1e-10f)
        {
            BlockInstanceGeometry startGeometry = ToWorldGeometry(
                body.StartPosition, body.StartRotation, block.Geometry);
            BlockInstanceGeometry endGeometry = ToWorldGeometry(
                body.Transform, block.Geometry);
            return WorldBounds.Empty
                .Include(ToBroadphaseBox(startGeometry))
                .Include(ToBroadphaseBox(endGeometry));
        }

        // Every rotated vertex stays inside a sphere around the entity pivot.
        // Sweeping the pivot segment expanded by the maximum local radius is a
        // conservative AABB envelope for the entire angular arc.
        float radius = 0f;
        for (int vertexIndex = 0; vertexIndex < block.Shape.Vertices.Count; vertexIndex++)
        {
            Vector3 localPoint = block.Shape.GetStructurePoint(block.Geometry, vertexIndex);
            radius = MathF.Max(radius, localPoint.Length());
        }

        Vector3 expansion = new(radius);
        Vector3 minimum = Vector3.Min(body.StartPosition, body.Transform.Position) - expansion;
        Vector3 maximum = Vector3.Max(body.StartPosition, body.Transform.Position) + expansion;
        return new WorldBounds(minimum, maximum, true);
    }

    private static Vector3 GetAngularDisplacement(Quaternion start, Quaternion end)
    {
        Quaternion delta = Quaternion.Normalize(
            Quaternion.Multiply(end, Quaternion.Inverse(start)));
        // Use the shortest equivalent arc. At the current 60 Hz and angular-speed cap,
        // a single fixed step cannot legitimately rotate by more than PI.
        if (delta.W < 0f)
            delta = new Quaternion(-delta.X, -delta.Y, -delta.Z, -delta.W);

        float scalar = Math.Clamp(delta.W, -1f, 1f);
        float angle = 2f * MathF.Acos(scalar);
        float sineHalf = MathF.Sqrt(MathF.Max(0f, 1f - scalar * scalar));
        if (!float.IsFinite(angle) || angle <= 1e-7f || sineHalf <= 1e-7f)
            return Vector3.Zero;

        Vector3 axis = new(delta.X / sineHalf, delta.Y / sineHalf, delta.Z / sineHalf);
        return axis * angle;
    }

    private void ResolveSweptContact(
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
        first.Transform.Rotation = ApplyAngularDisplacement(
            first.StartRotation, first.AngularDisplacement * timeOfImpact);
        second.Transform.Rotation = ApplyAngularDisplacement(
            second.StartRotation, second.AngularDisplacement * timeOfImpact);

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
        Vector3 normal = contact.Normal;
        Vector3 firstWorldCenterOfMass = GetWorldCenterOfMass(first);
        Vector3 secondWorldCenterOfMass = GetWorldCenterOfMass(second);
        float inverseFirstMass = 1f / first.Mass;
        float inverseSecondMass = 1f / second.Mass;
        float inverseMassSum = inverseFirstMass + inverseSecondMass;

        int pointCount = contact.Points.Length;
        var normalImpulses = new float[pointCount];
        var tangentImpulses = new Vector3[pointCount];
        var firstArms = new Vector3[pointCount];
        var secondArms = new Vector3[pointCount];
        var restitutionTargets = new float[pointCount];

        for (int index = 0; index < pointCount; index++)
        {
            Vector3 point = contact.Points[index];
            firstArms[index] = point - firstWorldCenterOfMass;
            secondArms[index] = point - secondWorldCenterOfMass;

            Vector3 initialRelativeVelocity =
                GetContactVelocity(first.Physics, firstArms[index])
                - GetContactVelocity(second.Physics, secondArms[index]);
            float initialNormalSpeed = Vector3.Dot(initialRelativeVelocity, normal);
            if (float.IsFinite(initialNormalSpeed) && initialNormalSpeed < -MinimumClosingSpeed)
                restitutionTargets[index] = -Restitution * initialNormalSpeed;
        }

        // Sequential impulses let every point contribute torque. Accumulated impulses
        // are clamped per point, avoiding repeated restitution/friction from each iteration.
        for (int iteration = 0; iteration < ManifoldSolverIterations; iteration++)
        {
            for (int index = 0; index < pointCount; index++)
            {
                Vector3 firstArm = firstArms[index];
                Vector3 secondArm = secondArms[index];
                Vector3 relativeVelocity =
                    GetContactVelocity(first.Physics, firstArm)
                    - GetContactVelocity(second.Physics, secondArm);
                float normalSpeed = Vector3.Dot(relativeVelocity, normal);

                float inverseNormalMass =
                    GetInverseEffectiveMass(first, firstArm, normal)
                    + GetInverseEffectiveMass(second, secondArm, normal);
                if (!float.IsFinite(inverseNormalMass) || inverseNormalMass <= 1e-8f)
                    inverseNormalMass = inverseMassSum;

                float impulseDelta = (
                    restitutionTargets[index] - normalSpeed) / inverseNormalMass;
                float previousNormalImpulse = normalImpulses[index];
                normalImpulses[index] = MathF.Max(0f, previousNormalImpulse + impulseDelta);
                impulseDelta = normalImpulses[index] - previousNormalImpulse;

                if (MathF.Abs(impulseDelta) > 1e-7f)
                {
                    Vector3 impulse = normal * impulseDelta;
                    ApplyImpulse(first, firstArm, impulse);
                    ApplyImpulse(second, secondArm, -impulse);
                }

                relativeVelocity =
                    GetContactVelocity(first.Physics, firstArm)
                    - GetContactVelocity(second.Physics, secondArm);
                Vector3 tangentVelocity =
                    relativeVelocity - normal * Vector3.Dot(relativeVelocity, normal);
                float tangentSpeed = tangentVelocity.Length();
                if (!float.IsFinite(tangentSpeed) || tangentSpeed <= 1e-4f
                    || normalImpulses[index] <= 0f)
                {
                    continue;
                }

                Vector3 tangent = tangentVelocity / tangentSpeed;
                float inverseTangentMass =
                    GetInverseEffectiveMass(first, firstArm, tangent)
                    + GetInverseEffectiveMass(second, secondArm, tangent);
                if (!float.IsFinite(inverseTangentMass) || inverseTangentMass <= 1e-8f)
                    continue;

                Vector3 previousTangentImpulse = tangentImpulses[index];
                Vector3 candidateTangentImpulse =
                    previousTangentImpulse - tangent * (tangentSpeed / inverseTangentMass);
                float maximumFrictionImpulse = Friction * normalImpulses[index];
                float candidateLength = candidateTangentImpulse.Length();
                if (candidateLength > maximumFrictionImpulse && candidateLength > 1e-8f)
                {
                    candidateTangentImpulse *= maximumFrictionImpulse / candidateLength;
                }

                Vector3 tangentImpulseDelta =
                    candidateTangentImpulse - previousTangentImpulse;
                tangentImpulses[index] = candidateTangentImpulse;
                if (tangentImpulseDelta.LengthSquared() <= 1e-14f)
                    continue;

                ApplyImpulse(first, firstArm, tangentImpulseDelta);
                ApplyImpulse(second, secondArm, -tangentImpulseDelta);
            }
        }

        LastNormalImpulse += normalImpulses.Sum();

        // Correct penetration once per manifold, not once per point, so a four-point
        // face contact does not multiply the positional correction by four.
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
        LastResolvedManifoldCount = 0;
        LastResolvedManifoldPointCount = 0;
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
            Quaternion startRotation,
            Vector3 angularDisplacement)
        {
            Entity = entity;
            Transform = transform;
            Physics = physics;
            Structure = structure;
            Mass = mass;
            Inertia = inertia;
            LocalBlocks = localBlocks;
            CanUseStepHistory = hasStepHistory;
            StartPosition = startPosition;
            StartRotation = startRotation;
            AngularDisplacement = angularDisplacement;
            SweptPathBounds = hasStepHistory
                ? BuildSweptPathBounds(localBlocks, startPosition, startRotation, transform.Position, angularDisplacement)
                : WorldBounds.Empty;
        }

        public Entity Entity { get; }
        public TransformComponent Transform { get; }
        public PhysicsComponent Physics { get; }
        public BlockStructure Structure { get; }
        public float Mass { get; }
        public StructureInertiaTensor Inertia { get; }
        public LocalBlockCollider[] LocalBlocks { get; }
        public bool CanUseStepHistory { get; private set; }
        public Vector3 StartPosition { get; }
        public Quaternion StartRotation { get; }
        public Vector3 AngularDisplacement { get; }
        public WorldBounds SweptPathBounds { get; }
        public BlockCollider[] Blocks { get; private set; } = [];
        public WorldBounds Bounds { get; private set; } = WorldBounds.Empty;
        public WorldBounds SweptBounds => CanUseStepHistory ? SweptPathBounds.Union(Bounds) : Bounds;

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

        private static WorldBounds BuildSweptPathBounds(
            LocalBlockCollider[] blocks,
            Vector3 startPosition,
            Quaternion startRotation,
            Vector3 endPosition,
            Vector3 angularDisplacement)
        {
            if (angularDisplacement.LengthSquared() <= 1e-10f)
            {
                WorldBounds bounds = WorldBounds.Empty;
                foreach (LocalBlockCollider block in blocks)
                {
                    BlockInstanceGeometry startGeometry = ToWorldGeometry(
                        startPosition, startRotation, block.Geometry);
                    BlockInstanceGeometry endGeometry = ToWorldGeometry(
                        endPosition, startRotation, block.Geometry);
                    bounds = bounds
                        .Include(ToBroadphaseBox(startGeometry))
                        .Include(ToBroadphaseBox(endGeometry));
                }

                return bounds;
            }

            float maximumRadius = 0f;
            foreach (LocalBlockCollider block in blocks)
            for (int vertexIndex = 0; vertexIndex < block.Shape.Vertices.Count; vertexIndex++)
            {
                Vector3 localPoint = block.Shape.GetStructurePoint(block.Geometry, vertexIndex);
                maximumRadius = MathF.Max(maximumRadius, localPoint.Length());
            }

            Vector3 expansion = new(maximumRadius);
            return new WorldBounds(
                Vector3.Min(startPosition, endPosition) - expansion,
                Vector3.Max(startPosition, endPosition) + expansion,
                true);
        }
    }

    private readonly record struct LocalBlockCollider(
        ConvexBlockShape Shape,
        BlockInstanceGeometry Geometry);

    private readonly record struct BlockCollider(
        ConvexBlockShape Shape,
        BlockInstanceGeometry Geometry,
        OrientedBox3 Broadphase);

    private readonly record struct BlockContactCandidate(
        Vector3 Normal,
        float Penetration,
        Vector3[] Points);

    private readonly record struct CollisionContact(
        Vector3[] Points,
        Vector3 Normal,
        float Penetration,
        bool IsSwept = false,
        float TimeOfImpact = 0f)
    {
        public Vector3 Point
        {
            get
            {
                if (Points.Length == 0)
                    return Vector3.Zero;

                Vector3 sum = Vector3.Zero;
                foreach (Vector3 point in Points)
                    sum += point;
                return sum / Points.Length;
            }
        }
    }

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
