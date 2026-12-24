using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Physics;

namespace GameShared.Systems;

/// <summary>
/// Авторитетные столкновения динамических твёрдых тел в одном SectorRuntime.
/// Для кораблей используется один кэшируемый консервативный proxy всего корпуса;
/// generic dynamic entities могут предоставлять собственный набор convex-коллайдеров.
/// Реакция учитывает массу, COM и полный тензор инерции.
/// </summary>
public sealed class DynamicShipCollisionSystem(PhysicsStepContext? stepContext = null) : IEntitySystem
{
    private readonly PhysicsStepContext? _stepContext = stepContext;
    private readonly ConvexBlockCollision.Workspace _narrowphaseWorkspace = new();

    private const float Restitution = 0.08f;
    private const float Friction = 0.24f;
    private const float PositionSlop = 0.005f;
    private const float PositionCorrectionPercent = 0.65f;
    private const float MinimumClosingSpeed = 1e-3f;
    private const int ManifoldSolverIterations = 8;
    private const int MaximumManifoldPoints = 4;

    // Все рабочие коллекции принадлежат одному экземпляру системы одного сектора.
    // После прогрева они сохраняют Capacity и не создаются заново на каждом тике.
    private readonly List<Entity> _entityBuffer = [];
    private readonly List<CollisionBody> _bodyBuffer = [];
    private readonly List<CollisionBody> _bodyPool = [];
    private int _bodyCursor;

    private readonly List<BodyContact> _sweptContactBuffer = [];
    private readonly Dictionary<(long FirstId, long SecondId), CollisionContact> _initialDiscreteContactBuffer = [];
    private readonly HashSet<(long FirstId, long SecondId)> _resolvedSweptPairBuffer = [];
    private readonly HashSet<CollisionBody> _bodiesChangedByCcdBuffer = [];
    private readonly List<BodyContact> _discreteContactBuffer = [];

    private readonly List<BlockContactCandidate> _blockContactCandidateBuffer = [];
    private readonly List<Vector3> _mergedContactPointBuffer = [];
    private readonly Dictionary<CollisionBody, Vector3> _positionCorrectionBuffer = [];

    // Объекты ограничений тоже переиспользуются; _constraintCount отмечает активный префикс.
    private readonly List<ContactConstraintPoint> _constraintBuffer = [];
    private int _constraintCount;

    public int LastBodyCount { get; private set; }
    public int LastBroadphasePairCount { get; private set; }
    public int LastNarrowphaseTestCount { get; private set; }
    /// <summary>Количество пар, проверенных sweep-and-prune по оси X за последний шаг.</summary>
    public int LastBroadphaseCandidateCheckCount { get; private set; }
    public int LastCollisionShapeCount { get; private set; }
    public int LastResolvedContactCount { get; private set; }
    public int LastSweptContactCount { get; private set; }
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
        PrepareWorkspace();
        if (deltaSeconds <= 1e-6f)
            return;

        GatherBodies(entities);
        List<CollisionBody> bodies = _bodyBuffer;
        LastBodyCount = bodies.Count;
        for (int bodyIndex = 0; bodyIndex < bodies.Count; bodyIndex++)
            LastCollisionShapeCount += bodies[bodyIndex].LocalBlocks.Length;

        // Sweep-and-prune: bodies are ordered by the minimum X of their swept
        // bounds. Once the next body's minimum is beyond this body's maximum,
        // every following body is also outside the candidate interval.
        bodies.Sort(static (first, second) =>
        {
            int comparison = first.SweptBounds.Minimum.X.CompareTo(second.SweptBounds.Minimum.X);
            return comparison != 0 ? comparison : first.Entity.Id.CompareTo(second.Entity.Id);
        });

        // Gather both CCD candidates and already-known discrete manifolds before
        // changing any body. The latter can be reused unless a CCD response moves
        // one of their members later in this step.
        List<BodyContact> sweptContacts = _sweptContactBuffer;
        Dictionary<(long FirstId, long SecondId), CollisionContact> initialDiscreteContacts =
            _initialDiscreteContactBuffer;
        HashSet<(long FirstId, long SecondId)> resolvedSweptPairs = _resolvedSweptPairBuffer;
        HashSet<CollisionBody> bodiesChangedByCcd = _bodiesChangedByCcdBuffer;
        for (int firstIndex = 0; firstIndex < bodies.Count; firstIndex++)
        {
            CollisionBody first = bodies[firstIndex];
            WorldBounds firstSweptBounds = first.SweptBounds;
            for (int secondIndex = firstIndex + 1; secondIndex < bodies.Count; secondIndex++)
            {
                CollisionBody second = bodies[secondIndex];
                LastBroadphaseCandidateCheckCount++;
                WorldBounds secondSweptBounds = second.SweptBounds;
                if (secondSweptBounds.Minimum.X > firstSweptBounds.Maximum.X)
                    break;
                if (!firstSweptBounds.Overlaps(secondSweptBounds))
                    continue;

                LastBroadphasePairCount++;
                if (!TryFindContact(first, second, out CollisionContact contact))
                    continue;

                var pairKey = CreatePairKey(first.Entity.Id, second.Entity.Id);
                if (contact.IsSwept)
                    sweptContacts.Add(new BodyContact(first, second, contact));
                else
                    initialDiscreteContacts[pairKey] = contact;
            }
        }

        // CCD contacts are advanced to their time of impact in chronological order.
        // A body whose path has already been changed by an earlier impact cannot
        // safely reuse its original sweep history for another pair.
        sweptContacts.Sort(static (first, second) =>
        {
            int comparison = first.Contact.TimeOfImpact.CompareTo(second.Contact.TimeOfImpact);
            if (comparison != 0) return comparison;
            comparison = first.First.Transform.Position.X.CompareTo(second.First.Transform.Position.X);
            return comparison != 0
                ? comparison
                : first.Second.Transform.Position.X.CompareTo(second.Second.Transform.Position.X);
        });
        foreach (BodyContact pair in sweptContacts)
        {
            if (!pair.First.CanUseStepHistory || !pair.Second.CanUseStepHistory)
                continue;

            if (!TryFindSweptContact(pair.First, pair.Second, out CollisionContact refreshedContact))
                continue;

            ResolveSweptContact(pair.First, pair.Second, refreshedContact, deltaSeconds);
            pair.First.InvalidateMotionHistory();
            pair.Second.InvalidateMotionHistory();
            pair.First.Refresh();
            pair.Second.Refresh();
            bodiesChangedByCcd.Add(pair.First);
            bodiesChangedByCcd.Add(pair.Second);

            LastSweptContactCount++;
            resolvedSweptPairs.Add(CreatePairKey(pair.First.Entity.Id, pair.Second.Entity.Id));
            RecordResolvedContact(pair.First, pair.Second, refreshedContact);
        }

        // Rebuild every discrete manifold after CCD has finished changing poses.
        // The resulting constraints are solved as one island instead of resolving
        // each ship pair immediately during broadphase traversal.
        // CCD can move a body outside its original ordering, so sort again using
        // the refreshed end-of-step bounds before finding discrete contacts.
        bodies.Sort(static (first, second) =>
        {
            int comparison = first.Bounds.Minimum.X.CompareTo(second.Bounds.Minimum.X);
            return comparison != 0 ? comparison : first.Entity.Id.CompareTo(second.Entity.Id);
        });

        List<BodyContact> discreteContacts = _discreteContactBuffer;
        for (int firstIndex = 0; firstIndex < bodies.Count; firstIndex++)
        {
            CollisionBody first = bodies[firstIndex];
            WorldBounds firstBounds = first.Bounds;
            for (int secondIndex = firstIndex + 1; secondIndex < bodies.Count; secondIndex++)
            {
                CollisionBody second = bodies[secondIndex];
                LastBroadphaseCandidateCheckCount++;
                WorldBounds secondBounds = second.Bounds;
                if (secondBounds.Minimum.X > firstBounds.Maximum.X)
                    break;
                if (resolvedSweptPairs.Contains(CreatePairKey(first.Entity.Id, second.Entity.Id))
                    || !firstBounds.Overlaps(secondBounds))
                {
                    continue;
                }

                var pairKey = CreatePairKey(first.Entity.Id, second.Entity.Id);
                if (!bodiesChangedByCcd.Contains(first)
                    && !bodiesChangedByCcd.Contains(second)
                    && initialDiscreteContacts.TryGetValue(pairKey, out CollisionContact cachedContact))
                {
                    // Neither body moved after this manifold was built, so a second
                    // convex narrowphase pass would compute the same result.
                    discreteContacts.Add(new BodyContact(first, second, cachedContact));
                    continue;
                }

                if (!TryFindDiscreteContact(first, second, out CollisionContact contact))
                    continue;

                discreteContacts.Add(new BodyContact(first, second, contact));
            }
        }

        SolveContactBatch(discreteContacts);
        ReleaseFrameReferences();
    }

    private void SolveContactBatch(List<BodyContact> contacts)
    {
        if (contacts.Count == 0)
            return;

        _constraintCount = 0;
        for (int contactIndex = 0; contactIndex < contacts.Count; contactIndex++)
        {
            BodyContact pair = contacts[contactIndex];
            Vector3 firstCenterOfMass = GetWorldCenterOfMass(pair.First);
            Vector3 secondCenterOfMass = GetWorldCenterOfMass(pair.Second);
            Vector3 normal = pair.Contact.Normal;

            for (int pointIndex = 0; pointIndex < pair.Contact.Points.Count; pointIndex++)
            {
                Vector3 point = pair.Contact.Points[pointIndex];
                Vector3 firstArm = point - firstCenterOfMass;
                Vector3 secondArm = point - secondCenterOfMass;
                Vector3 relativeVelocity =
                    GetContactVelocity(pair.First.Physics, firstArm)
                    - GetContactVelocity(pair.Second.Physics, secondArm);
                float normalSpeed = Vector3.Dot(relativeVelocity, normal);
                float restitutionTarget = float.IsFinite(normalSpeed)
                    && normalSpeed < -MinimumClosingSpeed
                    ? -Restitution * normalSpeed
                    : 0f;

                GetOrCreateConstraint(
                    pair.First, pair.Second, normal, firstArm, secondArm, restitutionTarget);
            }
        }

        // This is one global sequential-impulse pass: every iteration visits every
        // contact point in the island, and impulses from one pair are visible to
        // constraints involving the same ship later in the same iteration.
        for (int iteration = 0; iteration < ManifoldSolverIterations; iteration++)
        {
            for (int constraintIndex = 0; constraintIndex < _constraintCount; constraintIndex++)
            {
                ContactConstraintPoint point = _constraintBuffer[constraintIndex];
                Vector3 relativeVelocity =
                    GetContactVelocity(point.First.Physics, point.FirstArm)
                    - GetContactVelocity(point.Second.Physics, point.SecondArm);
                float normalSpeed = Vector3.Dot(relativeVelocity, point.Normal);

                float inverseNormalMass =
                    GetInverseEffectiveMass(point.First, point.FirstArm, point.Normal)
                    + GetInverseEffectiveMass(point.Second, point.SecondArm, point.Normal);
                if (!float.IsFinite(inverseNormalMass) || inverseNormalMass <= 1e-8f)
                {
                    inverseNormalMass = 1f / point.First.Mass + 1f / point.Second.Mass;
                }

                float impulseDelta = (
                    point.RestitutionTarget - normalSpeed) / inverseNormalMass;
                float previousNormalImpulse = point.AccumulatedNormalImpulse;
                point.AccumulatedNormalImpulse = MathF.Max(0f, previousNormalImpulse + impulseDelta);
                impulseDelta = point.AccumulatedNormalImpulse - previousNormalImpulse;

                if (MathF.Abs(impulseDelta) > 1e-7f)
                {
                    Vector3 impulse = point.Normal * impulseDelta;
                    ApplyImpulse(point.First, point.FirstArm, impulse);
                    ApplyImpulse(point.Second, point.SecondArm, -impulse);
                }

                relativeVelocity =
                    GetContactVelocity(point.First.Physics, point.FirstArm)
                    - GetContactVelocity(point.Second.Physics, point.SecondArm);
                Vector3 tangentVelocity =
                    relativeVelocity - point.Normal * Vector3.Dot(relativeVelocity, point.Normal);
                float tangentSpeed = tangentVelocity.Length();
                if (!float.IsFinite(tangentSpeed) || tangentSpeed <= 1e-4f
                    || point.AccumulatedNormalImpulse <= 0f)
                {
                    continue;
                }

                Vector3 tangent = tangentVelocity / tangentSpeed;
                float inverseTangentMass =
                    GetInverseEffectiveMass(point.First, point.FirstArm, tangent)
                    + GetInverseEffectiveMass(point.Second, point.SecondArm, tangent);
                if (!float.IsFinite(inverseTangentMass) || inverseTangentMass <= 1e-8f)
                    continue;

                Vector3 previousTangentImpulse = point.AccumulatedTangentImpulse;
                Vector3 candidateTangentImpulse =
                    previousTangentImpulse - tangent * (tangentSpeed / inverseTangentMass);
                float maximumFrictionImpulse = Friction * point.AccumulatedNormalImpulse;
                float candidateLength = candidateTangentImpulse.Length();
                if (candidateLength > maximumFrictionImpulse && candidateLength > 1e-8f)
                {
                    candidateTangentImpulse *= maximumFrictionImpulse / candidateLength;
                }

                Vector3 tangentImpulseDelta =
                    candidateTangentImpulse - previousTangentImpulse;
                point.AccumulatedTangentImpulse = candidateTangentImpulse;
                if (tangentImpulseDelta.LengthSquared() <= 1e-14f)
                    continue;

                ApplyImpulse(point.First, point.FirstArm, tangentImpulseDelta);
                ApplyImpulse(point.Second, point.SecondArm, -tangentImpulseDelta);
            }
        }

        for (int constraintIndex = 0; constraintIndex < _constraintCount; constraintIndex++)
            LastNormalImpulse += _constraintBuffer[constraintIndex].AccumulatedNormalImpulse;

        // Accumulate positional correction per body and apply it once. This avoids
        // moving a middle ship repeatedly as each pair is visited.
        Dictionary<CollisionBody, Vector3> positionCorrections = _positionCorrectionBuffer;
        positionCorrections.Clear();
        foreach (BodyContact pair in contacts)
        {
            float correctionDepth = MathF.Max(pair.Contact.Penetration - PositionSlop, 0f);
            float inverseFirstMass = 1f / pair.First.Mass;
            float inverseSecondMass = 1f / pair.Second.Mass;
            float inverseMassSum = inverseFirstMass + inverseSecondMass;
            if (correctionDepth <= 0f || inverseMassSum <= 1e-8f)
                continue;

            float correctionMagnitude =
                correctionDepth * PositionCorrectionPercent / inverseMassSum;
            AccumulatePositionCorrection(
                positionCorrections,
                pair.First,
                pair.Contact.Normal * (correctionMagnitude * inverseFirstMass));
            AccumulatePositionCorrection(
                positionCorrections,
                pair.Second,
                -pair.Contact.Normal * (correctionMagnitude * inverseSecondMass));
        }

        foreach ((CollisionBody body, Vector3 correction) in positionCorrections)
        {
            body.Transform.Position += correction;
            body.InvalidateMotionHistory();
            body.Refresh();
        }

        for (int contactIndex = 0; contactIndex < contacts.Count; contactIndex++)
        {
            BodyContact pair = contacts[contactIndex];
            RecordResolvedContact(pair.First, pair.Second, pair.Contact);
        }

    }

    private static void AccumulatePositionCorrection(
        Dictionary<CollisionBody, Vector3> corrections,
        CollisionBody body,
        Vector3 correction)
    {
        corrections.TryGetValue(body, out Vector3 current);
        corrections[body] = current + correction;
    }

    private ContactConstraintPoint GetOrCreateConstraint(
        CollisionBody first,
        CollisionBody second,
        Vector3 normal,
        Vector3 firstArm,
        Vector3 secondArm,
        float restitutionTarget)
    {
        ContactConstraintPoint constraint;
        if (_constraintCount == _constraintBuffer.Count)
        {
            constraint = new ContactConstraintPoint();
            _constraintBuffer.Add(constraint);
        }
        else
        {
            constraint = _constraintBuffer[_constraintCount];
        }

        constraint.Reset(first, second, normal, firstArm, secondArm, restitutionTarget);
        _constraintCount++;
        return constraint;
    }

    private CollisionBody GetNextBody()
    {
        if (_bodyCursor == _bodyPool.Count)
            _bodyPool.Add(new CollisionBody());

        return _bodyPool[_bodyCursor++];
    }

    private void PrepareWorkspace() => ReleaseFrameReferences();

    private void ReleaseFrameReferences()
    {
        _entityBuffer.Clear();
        _bodyBuffer.Clear();

        // Очищаем только использованный префикс пула: после уменьшения числа
        // тел/контактов стоимость очистки не должна зависеть от исторического пика.
        for (int index = 0; index < _bodyCursor; index++)
            _bodyPool[index].Deactivate();
        _bodyCursor = 0;

        _sweptContactBuffer.Clear();
        _initialDiscreteContactBuffer.Clear();
        _resolvedSweptPairBuffer.Clear();
        _bodiesChangedByCcdBuffer.Clear();
        _discreteContactBuffer.Clear();

        _blockContactCandidateBuffer.Clear();
        _mergedContactPointBuffer.Clear();
        _positionCorrectionBuffer.Clear();
        for (int index = 0; index < _constraintCount; index++)
            _constraintBuffer[index].ClearReferences();
        _constraintCount = 0;
    }

    private void RecordResolvedContact(
        CollisionBody first,
        CollisionBody second,
        CollisionContact contact)
    {
        LastResolvedContactCount++;
        LastFirstEntityId = first.Entity.Id;
        LastSecondEntityId = second.Entity.Id;
        LastContactPoint = contact.Point;
        LastContactNormal = contact.Normal;
        LastResolvedManifoldPointCount = contact.Points.Count;
        LastPenetration = contact.Penetration;
    }

    private void GatherBodies(EntityManager entities)
    {
        // EntityManager заполняет переиспользуемый список напрямую: без yield-enumerator
        // и без промежуточного LINQ/ToArray для динамических коллайдеров.
        entities.Query<TransformComponent, PhysicsComponent>(_entityBuffer);
        for (int entityIndex = 0; entityIndex < _entityBuffer.Count; entityIndex++)
        {
            Entity entity = _entityBuffer[entityIndex];
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();

            float mass;
            Vector3 centerOfMass;
            StructureInertiaTensor inertia;
            LocalBlockCollider singleCollider = default;
            IReadOnlyList<DynamicColliderShape>? dynamicColliders = null;
            int localColliderCount;

            if (entity.TryGetComponent<ShipStructureComponent>(
                    out ShipStructureComponent? ship) && ship is not null)
            {
                BlockStructure structure = ship.Structure;
                if (structure.IsDestroyed || structure.SpatialBlockCount == 0)
                    continue;

                StructureStats stats = structure.Stats;
                mass = stats.TotalMass;
                centerOfMass = stats.CenterOfMass;
                inertia = stats.InertiaTensor;

                if (!ship.TryGetCollisionProxy(out BlockInstanceGeometry proxyGeometry))
                    continue;

                // One cached whole-ship envelope replaces the per-block collision set.
                singleCollider = new LocalBlockCollider(
                    ConvexBlockShapeLibrary.Get(BlockShapeKind.Box),
                    proxyGeometry);
                localColliderCount = 1;
            }
            else if (entity.TryGetComponent<DynamicColliderComponent>(
                         out DynamicColliderComponent? dynamicCollider)
                     && dynamicCollider is not null)
            {
                mass = dynamicCollider.Mass;
                centerOfMass = dynamicCollider.CenterOfMass;
                inertia = dynamicCollider.Inertia;
                dynamicColliders = dynamicCollider.Colliders;
                localColliderCount = dynamicColliders.Count;
            }
            else
            {
                // Dynamic entities without collision geometry are movement-only bodies.
                continue;
            }

            if (!float.IsFinite(mass) || mass <= 1e-3f || localColliderCount == 0)
                continue;

            physics.SetMass(mass);
            PhysicsStepPose startPose = default;
            bool hasStepHistory = _stepContext is not null
                && _stepContext.TryGetStartPose(entity.Id, out startPose);
            Vector3 startPosition = hasStepHistory ? startPose.Position : transform.Position;
            Quaternion startRotation = hasStepHistory ? startPose.Rotation : transform.Rotation;
            Vector3 angularDisplacement = hasStepHistory
                ? GetAngularDisplacement(startRotation, transform.Rotation)
                : Vector3.Zero;

            CollisionBody body = GetNextBody();
            if (dynamicColliders is null)
                body.SetSingleLocalBlock(singleCollider);
            else
                body.SetLocalBlocks(dynamicColliders);

            body.Initialize(
                entity,
                transform,
                physics,
                mass,
                centerOfMass,
                inertia,
                hasStepHistory,
                startPosition,
                startRotation,
                angularDisplacement);
            body.Refresh();
            _bodyBuffer.Add(body);
        }
    }

    private bool TryFindContact(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact contact)
    {
        if (TryFindDiscreteContact(first, second, out contact))
            return true;

        return TryFindSweptContact(first, second, out contact);
    }

    private bool TryFindDiscreteContact(
        CollisionBody first,
        CollisionBody second,
        out CollisionContact contact)
    {
        contact = default;
        List<BlockContactCandidate> candidates = _blockContactCandidateBuffer;
        candidates.Clear();
        Span<Vector3> manifoldBuffer = stackalloc Vector3[MaximumManifoldPoints];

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
                    _narrowphaseWorkspace,
                    manifoldBuffer,
                    out Vector3 normal,
                    out float penetration,
                    out int pointCount))
            {
                continue;
            }

            candidates.Add(new BlockContactCandidate(
                normal, penetration, ContactPointSet.From(manifoldBuffer[..pointCount])));
        }

        if (candidates.Count == 0)
            return false;

        // A single ship-to-ship manifold must describe one dominant contact plane.
        // Keep block-pair candidates with compatible normals and merge their points.
        int deepestIndex = 0;
        for (int candidateIndex = 1; candidateIndex < candidates.Count; candidateIndex++)
        {
            if (candidates[candidateIndex].Penetration > candidates[deepestIndex].Penetration)
                deepestIndex = candidateIndex;
        }

        BlockContactCandidate deepest = candidates[deepestIndex];
        List<Vector3> mergedPoints = _mergedContactPointBuffer;
        mergedPoints.Clear();
        float maximumPenetration = deepest.Penetration;
        foreach (BlockContactCandidate candidate in candidates)
        {
            if (Vector3.Dot(candidate.Normal, deepest.Normal) < 0.94f)
                continue;

            maximumPenetration = MathF.Max(maximumPenetration, candidate.Penetration);
            for (int pointIndex = 0; pointIndex < candidate.Points.Count; pointIndex++)
            {
                Vector3 point = candidate.Points[pointIndex];
                bool isDuplicate = false;
                for (int existingIndex = 0; existingIndex < mergedPoints.Count; existingIndex++)
                {
                    if (Vector3.DistanceSquared(mergedPoints[existingIndex], point) <= 1e-4f)
                    {
                        isDuplicate = true;
                        break;
                    }
                }

                if (!isDuplicate)
                    mergedPoints.Add(point);
            }
        }

        ContactPointSet contactPoints = SelectContactPoints(
            mergedPoints, deepest.Normal, MaximumManifoldPoints);
        if (contactPoints.Count == 0)
            return false;

        contact = new CollisionContact(
            contactPoints,
            deepest.Normal,
            maximumPenetration);
        return true;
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
                    _narrowphaseWorkspace,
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
                ContactPointSet.Single((firstSurface + secondSurface) * 0.5f),
                normal,
                0f,
                IsSwept: true,
                TimeOfImpact: timeOfImpact);
            found = true;
        }

        return found;
    }

    private static ContactPointSet SelectContactPoints(
        IReadOnlyList<Vector3> points,
        Vector3 normal,
        int maximumPoints)
    {
        Span<int> selected = stackalloc int[MaximumManifoldPoints];
        int selectedCount = 0;
        if (points.Count <= maximumPoints)
        {
            for (int index = 0; index < points.Count; index++)
                selected[selectedCount++] = index;
        }
        else
        {
            (Vector3 axisU, Vector3 axisV) = BuildContactPlaneBasis(normal);
            AddExtreme(points, axisU, 1f, selected, ref selectedCount);
            AddExtreme(points, axisU, -1f, selected, ref selectedCount);
            AddExtreme(points, axisV, 1f, selected, ref selectedCount);
            AddExtreme(points, axisV, -1f, selected, ref selectedCount);

            while (selectedCount < maximumPoints)
            {
                int bestIndex = -1;
                float bestDistance = float.NegativeInfinity;
                for (int candidate = 0; candidate < points.Count; candidate++)
                {
                    if (ContainsIndex(selected, selectedCount, candidate))
                        continue;
                    float nearestDistance = float.PositiveInfinity;
                    for (int selectedIndex = 0; selectedIndex < selectedCount; selectedIndex++)
                    {
                        nearestDistance = MathF.Min(nearestDistance,
                            Vector3.DistanceSquared(points[candidate], points[selected[selectedIndex]]));
                    }
                    if (nearestDistance > bestDistance)
                    {
                        bestDistance = nearestDistance;
                        bestIndex = candidate;
                    }
                }
                if (bestIndex < 0)
                    break;
                selected[selectedCount++] = bestIndex;
            }
        }

        Span<Vector3> result = stackalloc Vector3[MaximumManifoldPoints];
        for (int index = 0; index < selectedCount; index++)
            result[index] = points[selected[index]];
        return ContactPointSet.From(result[..selectedCount]);
    }

    private static void AddExtreme(
        IReadOnlyList<Vector3> points,
        Vector3 axis,
        float direction,
        Span<int> selected,
        ref int selectedCount)
    {
        if (selectedCount >= selected.Length)
            return;

        int bestIndex = 0;
        float bestValue = Vector3.Dot(points[0], axis) * direction;
        for (int index = 1; index < points.Count; index++)
        {
            float value = Vector3.Dot(points[index], axis) * direction;
            if (value <= bestValue)
                continue;
            bestValue = value;
            bestIndex = index;
        }

        if (!ContainsIndex(selected, selectedCount, bestIndex))
            selected[selectedCount++] = bestIndex;
    }

    private static bool ContainsIndex(ReadOnlySpan<int> values, int count, int value)
    {
        for (int index = 0; index < count; index++)
        {
            if (values[index] == value)
                return true;
        }

        return false;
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

        int pointCount = contact.Points.Count;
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
        + Vector3.Transform(body.LocalCenterOfMass, body.Transform.Rotation);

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

    private static (long FirstId, long SecondId) CreatePairKey(long firstId, long secondId) =>
        firstId <= secondId ? (firstId, secondId) : (secondId, firstId);

    private void ResetDiagnostics()
    {
        LastBodyCount = 0;
        LastBroadphasePairCount = 0;
        LastNarrowphaseTestCount = 0;
        LastBroadphaseCandidateCheckCount = 0;
        LastCollisionShapeCount = 0;
        LastResolvedContactCount = 0;
        LastSweptContactCount = 0;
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
        private LocalBlockCollider[] _localBlocks = Array.Empty<LocalBlockCollider>();
        private BlockCollider[] _worldBlocks = Array.Empty<BlockCollider>();
        private int _localBlockCount;

        public Entity Entity { get; private set; } = null!;
        public TransformComponent Transform { get; private set; } = null!;
        public PhysicsComponent Physics { get; private set; } = null!;
        public float Mass { get; private set; }
        public Vector3 LocalCenterOfMass { get; private set; }
        public StructureInertiaTensor Inertia { get; private set; }
        public ReadOnlySpan<LocalBlockCollider> LocalBlocks =>
            _localBlocks.AsSpan(0, _localBlockCount);
        public ReadOnlySpan<BlockCollider> Blocks =>
            _worldBlocks.AsSpan(0, _localBlockCount);
        public bool CanUseStepHistory { get; private set; }
        public Vector3 StartPosition { get; private set; }
        public Quaternion StartRotation { get; private set; }
        public Vector3 AngularDisplacement { get; private set; }
        public WorldBounds SweptPathBounds { get; private set; } = WorldBounds.Empty;
        public WorldBounds Bounds { get; private set; } = WorldBounds.Empty;
        public WorldBounds SweptBounds =>
            CanUseStepHistory ? SweptPathBounds.Union(Bounds) : Bounds;

        public void SetSingleLocalBlock(LocalBlockCollider collider)
        {
            EnsureLocalCapacity(1);
            _localBlocks[0] = collider;
            _localBlockCount = 1;
        }

        public void SetLocalBlocks(IReadOnlyList<DynamicColliderShape> colliders)
        {
            EnsureLocalCapacity(colliders.Count);
            for (int index = 0; index < colliders.Count; index++)
            {
                DynamicColliderShape collider = colliders[index];
                _localBlocks[index] = new LocalBlockCollider(collider.Shape, collider.Geometry);
            }

            _localBlockCount = colliders.Count;
        }

        public void Initialize(
            Entity entity,
            TransformComponent transform,
            PhysicsComponent physics,
            float mass,
            Vector3 localCenterOfMass,
            StructureInertiaTensor inertia,
            bool hasStepHistory,
            Vector3 startPosition,
            Quaternion startRotation,
            Vector3 angularDisplacement)
        {
            Entity = entity;
            Transform = transform;
            Physics = physics;
            Mass = mass;
            LocalCenterOfMass = localCenterOfMass;
            Inertia = inertia;
            CanUseStepHistory = hasStepHistory;
            StartPosition = startPosition;
            StartRotation = startRotation;
            AngularDisplacement = angularDisplacement;
            SweptPathBounds = hasStepHistory
                ? BuildSweptPathBounds(
                    LocalBlocks, startPosition, startRotation, transform.Position, angularDisplacement)
                : WorldBounds.Empty;
        }

        public void InvalidateMotionHistory() => CanUseStepHistory = false;

        public void Refresh()
        {
            EnsureWorldCapacity(_localBlockCount);
            WorldBounds bounds = WorldBounds.Empty;
            for (int index = 0; index < _localBlockCount; index++)
            {
                LocalBlockCollider local = _localBlocks[index];
                BlockInstanceGeometry worldGeometry = ToWorldGeometry(Transform, local.Geometry);
                OrientedBox3 broadphase = ToBroadphaseBox(worldGeometry);
                _worldBlocks[index] = new BlockCollider(
                    local.Shape, worldGeometry, broadphase);
                bounds = bounds.Include(broadphase);
            }

            Bounds = bounds;
        }

        public void Deactivate()
        {
            Entity = null!;
            Transform = null!;
            Physics = null!;
            Mass = 0f;
            LocalCenterOfMass = Vector3.Zero;
            Inertia = default;
            _localBlockCount = 0;
            CanUseStepHistory = false;
            StartPosition = Vector3.Zero;
            StartRotation = Quaternion.Identity;
            AngularDisplacement = Vector3.Zero;
            SweptPathBounds = WorldBounds.Empty;
            Bounds = WorldBounds.Empty;
        }

        private void EnsureLocalCapacity(int required)
        {
            if (_localBlocks.Length >= required)
                return;

            int capacity = Math.Max(required, Math.Max(1, _localBlocks.Length * 2));
            Array.Resize(ref _localBlocks, capacity);
        }

        private void EnsureWorldCapacity(int required)
        {
            if (_worldBlocks.Length >= required)
                return;

            int capacity = Math.Max(required, Math.Max(1, _worldBlocks.Length * 2));
            Array.Resize(ref _worldBlocks, capacity);
        }

        private static WorldBounds BuildSweptPathBounds(
            ReadOnlySpan<LocalBlockCollider> blocks,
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

    private readonly record struct BodyContact(
        CollisionBody First,
        CollisionBody Second,
        CollisionContact Contact);

    private sealed class ContactConstraintPoint
    {
        public CollisionBody First { get; private set; } = null!;
        public CollisionBody Second { get; private set; } = null!;
        public Vector3 Normal { get; private set; }
        public Vector3 FirstArm { get; private set; }
        public Vector3 SecondArm { get; private set; }
        public float RestitutionTarget { get; private set; }
        public float AccumulatedNormalImpulse { get; set; }
        public Vector3 AccumulatedTangentImpulse { get; set; }

        public void Reset(
            CollisionBody first,
            CollisionBody second,
            Vector3 normal,
            Vector3 firstArm,
            Vector3 secondArm,
            float restitutionTarget)
        {
            First = first;
            Second = second;
            Normal = normal;
            FirstArm = firstArm;
            SecondArm = secondArm;
            RestitutionTarget = restitutionTarget;
            AccumulatedNormalImpulse = 0f;
            AccumulatedTangentImpulse = Vector3.Zero;
        }

        public void ClearReferences()
        {
            First = null!;
            Second = null!;
            AccumulatedNormalImpulse = 0f;
            AccumulatedTangentImpulse = Vector3.Zero;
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
        ContactPointSet Points);

    private readonly record struct CollisionContact(
        ContactPointSet Points,
        Vector3 Normal,
        float Penetration,
        bool IsSwept = false,
        float TimeOfImpact = 0f)
    {
        public Vector3 Point
        {
            get
            {
                if (Points.Count == 0)
                    return Vector3.Zero;
                Vector3 sum = Vector3.Zero;
                for (int index = 0; index < Points.Count; index++)
                    sum += Points[index];
                return sum / Points.Count;
            }
        }
    }

    /// <summary>До четырёх контактных точек хранятся inline, без отдельного массива.</summary>
    private readonly struct ContactPointSet
    {
        private readonly Vector3 _point0;
        private readonly Vector3 _point1;
        private readonly Vector3 _point2;
        private readonly Vector3 _point3;

        private ContactPointSet(int count, Vector3 point0, Vector3 point1, Vector3 point2, Vector3 point3)
        {
            Count = count;
            _point0 = point0;
            _point1 = point1;
            _point2 = point2;
            _point3 = point3;
        }

        public int Count { get; }

        public Vector3 this[int index] => index switch
        {
            0 when Count > 0 => _point0,
            1 when Count > 1 => _point1,
            2 when Count > 2 => _point2,
            3 when Count > 3 => _point3,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public static ContactPointSet Single(Vector3 point) =>
            new(1, point, Vector3.Zero, Vector3.Zero, Vector3.Zero);

        public static ContactPointSet From(ReadOnlySpan<Vector3> points)
        {
            if (points.Length > MaximumManifoldPoints)
                throw new ArgumentOutOfRangeException(nameof(points));
            return new ContactPointSet(
                points.Length,
                points.Length > 0 ? points[0] : Vector3.Zero,
                points.Length > 1 ? points[1] : Vector3.Zero,
                points.Length > 2 ? points[2] : Vector3.Zero,
                points.Length > 3 ? points[3] : Vector3.Zero);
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
