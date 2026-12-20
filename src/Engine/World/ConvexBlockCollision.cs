using System.Numerics;

namespace Engine.World;

/// <summary>
/// Точные запросы между выпуклыми polyhedron shapes.
/// AABB/OBB используется только как быстрый broadphase; narrowphase работает по реальным граням и рёбрам.
/// </summary>
public static class ConvexBlockCollision
{
    private const float AxisEpsilon = 1e-8f;
    private const float ParallelAxisTolerance = 0.9995f;

    /// <summary>
    /// Below this rotational surface travel, the omitted arc is smaller than the static
    /// collision skin. Use the existing linear-only path instead of running rotational CCD.
    /// </summary>
    public const float MinimumRotationalSweepTravel = 0.001f;

    /// <summary>
    /// Проверяет объёмное пересечение двух выпуклых форм по SAT.
    /// Простое касание гранью, ребром или вершиной не считается пересечением объёмов.
    /// </summary>
    public static bool Overlaps(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        float tolerance = 1e-5f)
    {
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);
        if (!geometryA.IsValid || !geometryB.IsValid
            || !float.IsFinite(tolerance) || tolerance < 0f)
            return false;

        // Геометрии являются OBB-envelope соответствующих форм, поэтому это безопасный coarse rejection.
        if (!geometryA.Overlaps(geometryB))
            return false;

        var axes = new List<Vector3>(shapeA.Faces.Count + shapeB.Faces.Count + 64);
        AddFaceNormals(shapeA, geometryA, axes);
        AddFaceNormals(shapeB, geometryB, axes);

        var edgesA = CollectEdgeDirections(shapeA, geometryA);
        var edgesB = CollectEdgeDirections(shapeB, geometryB);
        foreach (Vector3 edgeA in edgesA)
        foreach (Vector3 edgeB in edgesB)
            AddUniqueAxis(Vector3.Cross(edgeA, edgeB), axes);

        foreach (Vector3 axis in axes)
        {
            float maxA = Vector3.Dot(shapeA.GetSupportPoint(geometryA, axis), axis);
            float minA = Vector3.Dot(shapeA.GetSupportPoint(geometryA, -axis), axis);
            float maxB = Vector3.Dot(shapeB.GetSupportPoint(geometryB, axis), axis);
            float minB = Vector3.Dot(shapeB.GetSupportPoint(geometryB, -axis), axis);

            if (maxA <= minB + tolerance || maxB <= minA + tolerance)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Возвращает минимальную глубину проникновения двух выпуклых форм.
    /// Normal направлена от B к A и задаёт направление перемещения A для разделения форм.
    /// </summary>
    public static bool TryGetOverlap(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        out Vector3 normal,
        out float penetration,
        float tolerance = 1e-5f)
    {
        normal = Vector3.Zero;
        penetration = 0f;
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);
        if (!geometryA.IsValid || !geometryB.IsValid
            || !float.IsFinite(tolerance) || tolerance < 0f
            || !geometryA.Overlaps(geometryB, tolerance))
            return false;

        List<Vector3> axes = BuildCollisionAxes(shapeA, geometryA, shapeB, geometryB);
        float minimumTranslation = float.PositiveInfinity;
        Vector3 minimumNormal = Vector3.Zero;

        foreach (Vector3 axis in axes)
        {
            GetProjectionRange(shapeA, geometryA, axis, out float minA, out float maxA);
            GetProjectionRange(shapeB, geometryB, axis, out float minB, out float maxB);

            float overlap = MathF.Min(maxA, maxB) - MathF.Max(minA, minB);
            if (!float.IsFinite(overlap) || overlap <= tolerance)
                return false;

            // Выбираем минимальный направленный перенос. Это важно при полном вложении A в B:
            // обычная длина пересечения в таком случае не равна расстоянию выхода из объёма.
            float moveNegative = maxA - minB;
            float movePositive = maxB - minA;
            float axisTranslation;
            Vector3 axisNormal;
            if (moveNegative < movePositive)
            {
                axisTranslation = moveNegative;
                axisNormal = -axis;
            }
            else
            {
                axisTranslation = movePositive;
                axisNormal = axis;
            }

            if (axisTranslation < minimumTranslation)
            {
                minimumTranslation = axisTranslation;
                minimumNormal = axisNormal;
            }
        }

        if (!float.IsFinite(minimumTranslation) || minimumNormal == Vector3.Zero)
            return false;

        normal = minimumNormal;
        penetration = minimumTranslation;
        return true;
    }

    /// <summary>
    /// Строит небольшой контактный manifold для пересекающихся выпуклых форм.
    /// При face-face контакте инцидентная грань обрезается боковыми плоскостями
    /// опорной грани; edge-edge и вырожденные случаи возвращают одну опорную точку.
    /// Normal направлена от B к A, то есть в сторону раздвижения A.
    /// </summary>
    public static bool TryGetContactManifold(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        out Vector3 normal,
        out float penetration,
        out Vector3[] contactPoints,
        int maximumContactPoints = 4,
        float tolerance = 1e-4f)
    {
        normal = Vector3.Zero;
        penetration = 0f;
        contactPoints = [];
        if (maximumContactPoints is < 1 or > 8
            || !float.IsFinite(tolerance) || tolerance < 0f
            || !TryGetOverlap(
                shapeA, geometryA, shapeB, geometryB,
                out normal, out penetration))
        {
            return false;
        }

        ConvexShapeFace? referenceFaceA = null;
        ConvexShapeFace? referenceFaceB = null;
        float alignmentA = float.NegativeInfinity;
        float alignmentB = float.NegativeInfinity;

        foreach (ConvexShapeFace face in shapeA.Faces)
        {
            float alignment = Vector3.Dot(
                shapeA.GetStructureNormal(geometryA, face), -normal);
            if (alignment <= alignmentA)
                continue;
            alignmentA = alignment;
            referenceFaceA = face;
        }

        foreach (ConvexShapeFace face in shapeB.Faces)
        {
            float alignment = Vector3.Dot(
                shapeB.GetStructureNormal(geometryB, face), normal);
            if (alignment <= alignmentB)
                continue;
            alignmentB = alignment;
            referenceFaceB = face;
        }

        // If SAT found an edge-edge axis, neither polygon is a useful reference face.
        // Keep a stable one-point manifold instead of fabricating a face contact.
        if (referenceFaceA is null || referenceFaceB is null
            || MathF.Max(alignmentA, alignmentB) < 0.94f)
        {
            contactPoints =
            [
                (shapeA.GetSupportPoint(geometryA, -normal)
                    + shapeB.GetSupportPoint(geometryB, normal)) * 0.5f
            ];
            return true;
        }

        bool useAAsReference = alignmentA >= alignmentB;
        ConvexBlockShape referenceShape = useAAsReference ? shapeA : shapeB;
        BlockInstanceGeometry referenceGeometry = useAAsReference ? geometryA : geometryB;
        ConvexShapeFace referenceFace = (useAAsReference ? referenceFaceA : referenceFaceB)!;
        ConvexBlockShape incidentShape = useAAsReference ? shapeB : shapeA;
        BlockInstanceGeometry incidentGeometry = useAAsReference ? geometryB : geometryA;
        Vector3 referenceNormal = referenceShape.GetStructureNormal(
            referenceGeometry, referenceFace);

        ConvexShapeFace? incidentFace = null;
        float incidentAlignment = float.NegativeInfinity;
        foreach (ConvexShapeFace face in incidentShape.Faces)
        {
            float alignment = Vector3.Dot(
                incidentShape.GetStructureNormal(incidentGeometry, face),
                -referenceNormal);
            if (alignment <= incidentAlignment)
                continue;
            incidentAlignment = alignment;
            incidentFace = face;
        }

        if (incidentFace is null || incidentAlignment < 0.5f)
        {
            contactPoints =
            [
                (shapeA.GetSupportPoint(geometryA, -normal)
                    + shapeB.GetSupportPoint(geometryB, normal)) * 0.5f
            ];
            return true;
        }

        (Vector3 axisU, Vector3 axisV) = BuildPlaneBasis(referenceNormal);
        List<Vector2> referencePolygon = ProjectFace(
            referenceShape, referenceGeometry, referenceFace, axisU, axisV);
        List<Vector2> incidentPolygon = ProjectFace(
            incidentShape, incidentGeometry, incidentFace, axisU, axisV);
        EnsureCounterClockwise(referencePolygon);
        EnsureCounterClockwise(incidentPolygon);

        List<Vector2> clipped = ClipConvexPolygon(
            incidentPolygon, referencePolygon, tolerance);
        if (clipped.Count == 0)
        {
            contactPoints =
            [
                (shapeA.GetSupportPoint(geometryA, -normal)
                    + shapeB.GetSupportPoint(geometryB, normal)) * 0.5f
            ];
            return true;
        }

        Vector3 referencePoint = referenceShape.GetStructurePoint(
            referenceGeometry, referenceFace.VertexIndices[0]);
        float planeDistance = Vector3.Dot(referencePoint, referenceNormal);
        List<int> selectedIndices = SelectManifoldVertexIndices(
            clipped, maximumContactPoints);

        contactPoints = selectedIndices
            .Select(index => axisU * clipped[index].X
                + axisV * clipped[index].Y
                + referenceNormal * planeDistance)
            .ToArray();
        return contactPoints.Length > 0;
    }

    private static List<int> SelectManifoldVertexIndices(
        IReadOnlyList<Vector2> polygon,
        int maximumContactPoints)
    {
        if (polygon.Count <= maximumContactPoints)
            return Enumerable.Range(0, polygon.Count).ToList();

        var selected = new List<int>(maximumContactPoints);
        AddExtreme(static p => p.X);
        AddExtreme(static p => -p.X);
        AddExtreme(static p => p.Y);
        AddExtreme(static p => -p.Y);

        while (selected.Count < maximumContactPoints)
        {
            int bestIndex = -1;
            float bestDistance = float.NegativeInfinity;
            for (int candidate = 0; candidate < polygon.Count; candidate++)
            {
                if (selected.Contains(candidate))
                    continue;

                float nearestDistance = float.PositiveInfinity;
                foreach (int existing in selected)
                {
                    nearestDistance = MathF.Min(
                        nearestDistance,
                        Vector2.DistanceSquared(polygon[candidate], polygon[existing]));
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

        return selected;

        void AddExtreme(Func<Vector2, float> projection)
        {
            if (selected.Count >= maximumContactPoints)
                return;

            int bestIndex = 0;
            float bestValue = projection(polygon[0]);
            for (int index = 1; index < polygon.Count; index++)
            {
                float value = projection(polygon[index]);
                if (value <= bestValue)
                    continue;
                bestValue = value;
                bestIndex = index;
            }

            if (!selected.Contains(bestIndex))
                selected.Add(bestIndex);
        }
    }

    /// <summary>
    /// Непрерывная проверка выпуклых форм при линейном перемещении A.
    /// Ориентации обоих экземпляров считаются постоянными в течение sweep.
    /// </summary>
    public static bool TrySweep(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        Vector3 displacement,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        out float timeOfImpact,
        out Vector3 normal,
        float tolerance = 1e-5f)
    {
        timeOfImpact = 0f;
        normal = Vector3.Zero;
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);
        float displacementLength = displacement.LengthSquared();
        if (!geometryA.IsValid || !geometryB.IsValid
            || !IsFinite(displacement) || !float.IsFinite(displacementLength)
            || displacementLength <= 1e-12f
            || !float.IsFinite(tolerance) || tolerance < 0f)
            return false;

        if (TryGetOverlap(shapeA, geometryA, shapeB, geometryB,
                out normal, out _, tolerance))
            return true;

        List<Vector3> axes = BuildCollisionAxes(shapeA, geometryA, shapeB, geometryB);
        float globalEntry = float.NegativeInfinity;
        float globalExit = float.PositiveInfinity;
        Vector3 entryNormal = Vector3.Zero;

        foreach (Vector3 axis in axes)
        {
            GetProjectionRange(shapeA, geometryA, axis, out float minA, out float maxA);
            GetProjectionRange(shapeB, geometryB, axis, out float minB, out float maxB);
            float velocity = Vector3.Dot(displacement, axis);

            if (MathF.Abs(velocity) <= 1e-8f)
            {
                if (maxA < minB - tolerance || minA > maxB + tolerance)
                    return false;
                continue;
            }

            float firstTime = (minB - maxA) / velocity;
            float secondTime = (maxB - minA) / velocity;
            float axisEntry = MathF.Min(firstTime, secondTime);
            float axisExit = MathF.Max(firstTime, secondTime);

            if (axisEntry > globalEntry)
            {
                globalEntry = axisEntry;
                float centerDeltaAtEntry = (minA + maxA - minB - maxB) * 0.5f
                    + velocity * axisEntry;
                if (MathF.Abs(centerDeltaAtEntry) <= tolerance)
                    entryNormal = velocity > 0f ? -axis : axis;
                else
                    entryNormal = centerDeltaAtEntry > 0f ? axis : -axis;
            }

            globalExit = MathF.Min(globalExit, axisExit);
            if (globalEntry > globalExit + tolerance)
                return false;
        }

        if (!float.IsFinite(globalEntry)
            || globalEntry < -tolerance
            || globalEntry > 1f + tolerance
            || globalExit < 0f
            || entryNormal == Vector3.Zero)
            return false;

        timeOfImpact = Math.Clamp(globalEntry, 0f, 1f);
        normal = entryNormal;
        return true;
    }

    /// <summary>
    /// Continuous collision detection while A both translates and rotates around a world-space pivot.
    /// Uses conservative advancement with per-vertex normal-projection velocity and a sinusoidal
    /// angular-acceleration envelope to bound when the active separating plane can close.
    /// If the iteration budget is exhausted, the method reports an early conservative hit
    /// rather than allowing a fast rotating hull to tunnel through an obstacle.
    /// </summary>
    public static bool TrySweepRotational(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        Vector3 rotationPivot,
        Vector3 linearDisplacement,
        Vector3 angularDisplacement,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        out float timeOfImpact,
        out Vector3 normal,
        float tolerance = 1e-4f,
        int maximumIterations = 128)
    {
        timeOfImpact = 0f;
        normal = Vector3.Zero;
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);

        float linearSpeed = linearDisplacement.Length();
        float angularSpeed = angularDisplacement.Length();
        if (!geometryA.IsValid || !geometryB.IsValid
            || !IsFinite(rotationPivot)
            || !IsFinite(linearDisplacement) || !float.IsFinite(linearSpeed)
            || !IsFinite(angularDisplacement) || !float.IsFinite(angularSpeed)
            || !float.IsFinite(tolerance) || tolerance < 0f
            || maximumIterations is < 1 or > 512)
            return false;

        // Preserve the established linear-only fast path. TrySweep performs its own initial
        // overlap test, so checking it here as well would run SAT twice for zero rotation.
        if (angularSpeed <= 1e-8f)
            return TrySweep(
                shapeA, geometryA, linearDisplacement, shapeB, geometryB,
                out timeOfImpact, out normal, tolerance);

        float radius = GetMaximumRadius(shapeA, geometryA, rotationPivot);
        float rotationalTravelBound = angularSpeed * radius;
        if (!float.IsFinite(radius) || !float.IsFinite(rotationalTravelBound))
            return false;

        // A sub-millimetre angular arc is below the collision skin. Preserve the existing
        // linear sweep fast path until rotation can move any vertex by a meaningful amount.
        if (rotationalTravelBound <= MinimumRotationalSweepTravel)
            return TrySweep(
                shapeA, geometryA, linearDisplacement, shapeB, geometryB,
                out timeOfImpact, out normal, tolerance);

        if (TryGetOverlap(shapeA, geometryA, shapeB, geometryB,
                out normal, out _, tolerance: 0f))
            return true;

        // Reject values whose combined surface-speed bound would overflow. The actual
        // advancement below uses the tighter normal-projection bound for each vertex.
        if (!float.IsFinite(linearSpeed + rotationalTravelBound))
            return false;

        float time = 0f;
        Vector3 currentNormal = Vector3.Zero;

        for (int iteration = 0; iteration < maximumIterations; iteration++)
        {
            BlockInstanceGeometry currentGeometry = RotateGeometryAroundPivot(
                geometryA, rotationPivot, linearDisplacement, angularDisplacement, time);

            if (TryGetOverlap(shapeA, currentGeometry, shapeB, geometryB,
                    out normal, out _, tolerance: 0f))
            {
                timeOfImpact = time;
                return true;
            }

            GetMaximumSeparatingGap(
                shapeA, currentGeometry, shapeB, geometryB,
                out float separation, out currentNormal);

            float remaining = 1f - time;
            if (remaining <= 1e-7f)
                return false;

            float obstaclePlane = Vector3.Dot(
                shapeB.GetSupportPoint(geometryB, currentNormal),
                currentNormal);
            float safeAdvance = GetSafeSeparationAdvance(
                shapeA,
                currentGeometry,
                rotationPivot,
                linearDisplacement,
                angularDisplacement,
                currentNormal,
                obstaclePlane,
                tolerance);

            // The current separating plane cannot close during the remaining interval, so
            // the convex shapes cannot touch. This also handles rotation parallel to a floor:
            // a global angular-speed bound would otherwise advance very slowly despite a
            // constant vertical gap.
            if (!float.IsFinite(safeAdvance) || safeAdvance > remaining)
                return false;

            if (safeAdvance <= 1e-6f)
            {
                normal = currentNormal;
                timeOfImpact = time;
                return true;
            }

            // Each vertex gets its own normal-projection motion bound; the minimum root across
            // vertices is a conservative lower bound on when this separating plane can close.
            time += safeAdvance * 0.8f;
        }

        // Fail closed on pathological angular velocities / very thin obstacles.
        // A small false-positive is safer than an undetected high-speed rotational tunnel.
        normal = currentNormal;
        timeOfImpact = Math.Clamp(time, 0f, 1f);
        return currentNormal != Vector3.Zero;
    }

    /// <summary>
    /// Continuous collision detection for two convex bodies that both translate and rotate
    /// around their own world-space pivots during the same fixed step. Conservative
    /// advancement uses a relative separating-plane bound for every vertex pair.
    /// </summary>
    public static bool TrySweepRotationalPair(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        Vector3 rotationPivotA,
        Vector3 linearDisplacementA,
        Vector3 angularDisplacementA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        Vector3 rotationPivotB,
        Vector3 linearDisplacementB,
        Vector3 angularDisplacementB,
        out float timeOfImpact,
        out Vector3 normal,
        out BlockInstanceGeometry impactGeometryA,
        out BlockInstanceGeometry impactGeometryB,
        float tolerance = 1e-4f,
        int maximumIterations = 128)
    {
        timeOfImpact = 0f;
        normal = Vector3.Zero;
        impactGeometryA = geometryA;
        impactGeometryB = geometryB;
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);

        float linearSpeedA = linearDisplacementA.Length();
        float linearSpeedB = linearDisplacementB.Length();
        float angularSpeedA = angularDisplacementA.Length();
        float angularSpeedB = angularDisplacementB.Length();
        if (!geometryA.IsValid || !geometryB.IsValid
            || !IsFinite(rotationPivotA) || !IsFinite(rotationPivotB)
            || !IsFinite(linearDisplacementA) || !float.IsFinite(linearSpeedA)
            || !IsFinite(linearDisplacementB) || !float.IsFinite(linearSpeedB)
            || !IsFinite(angularDisplacementA) || !float.IsFinite(angularSpeedA)
            || !IsFinite(angularDisplacementB) || !float.IsFinite(angularSpeedB)
            || !float.IsFinite(tolerance) || tolerance < 0f
            || maximumIterations is < 1 or > 512)
        {
            return false;
        }

        // Initial overlap belongs to the discrete contact solver. Do not report it as a
        // new swept impact when two bodies are already separating at the start of the step.
        if (TryGetOverlap(
                shapeA, geometryA, shapeB, geometryB,
                out _, out _, tolerance: 0f))
        {
            return false;
        }

        Vector3 relativeDisplacement = linearDisplacementA - linearDisplacementB;
        if (angularSpeedA <= 1e-8f && angularSpeedB <= 1e-8f)
        {
            bool linearHit = TrySweep(
                shapeA, geometryA, relativeDisplacement, shapeB, geometryB,
                out timeOfImpact, out normal, tolerance);
            if (linearHit)
            {
                impactGeometryA = TranslateGeometry(
                    geometryA, linearDisplacementA * timeOfImpact);
                impactGeometryB = TranslateGeometry(
                    geometryB, linearDisplacementB * timeOfImpact);
            }

            return linearHit;
        }

        float radiusA = GetMaximumRadius(shapeA, geometryA, rotationPivotA);
        float radiusB = GetMaximumRadius(shapeB, geometryB, rotationPivotB);
        float rotationalTravelBoundA = angularSpeedA * radiusA;
        float rotationalTravelBoundB = angularSpeedB * radiusB;
        float totalMotionBound = linearSpeedA + linearSpeedB
            + rotationalTravelBoundA + rotationalTravelBoundB;
        if (!float.IsFinite(radiusA) || !float.IsFinite(radiusB)
            || !float.IsFinite(totalMotionBound))
        {
            return false;
        }

        float time = 0f;
        Vector3 currentNormal = Vector3.Zero;
        BlockInstanceGeometry currentGeometryA = geometryA;
        BlockInstanceGeometry currentGeometryB = geometryB;

        for (int iteration = 0; iteration < maximumIterations; iteration++)
        {
            currentGeometryA = RotateGeometryAroundPivot(
                geometryA, rotationPivotA,
                linearDisplacementA, angularDisplacementA, time);
            currentGeometryB = RotateGeometryAroundPivot(
                geometryB, rotationPivotB,
                linearDisplacementB, angularDisplacementB, time);

            if (TryGetOverlap(
                    shapeA, currentGeometryA, shapeB, currentGeometryB,
                    out normal, out _, tolerance: 0f))
            {
                timeOfImpact = time;
                impactGeometryA = currentGeometryA;
                impactGeometryB = currentGeometryB;
                return true;
            }

            GetMaximumSeparatingGap(
                shapeA, currentGeometryA, shapeB, currentGeometryB,
                out _, out currentNormal);

            float remaining = 1f - time;
            if (remaining <= 1e-7f)
                return false;

            float safeAdvance = GetSafePairSeparationAdvance(
                shapeA,
                currentGeometryA,
                rotationPivotA + linearDisplacementA * time,
                linearDisplacementA,
                angularDisplacementA,
                shapeB,
                currentGeometryB,
                rotationPivotB + linearDisplacementB * time,
                linearDisplacementB,
                angularDisplacementB,
                currentNormal,
                tolerance);

            // The currently separating plane is guaranteed to remain open for the safe
            // interval. If it cannot close before the end of the step, no contact is possible.
            if (!float.IsFinite(safeAdvance) || safeAdvance > remaining)
                return false;

            if (safeAdvance <= 1e-6f)
            {
                timeOfImpact = time;
                normal = currentNormal;
                impactGeometryA = currentGeometryA;
                impactGeometryB = currentGeometryB;
                return true;
            }

            time += safeAdvance * 0.8f;
        }

        // Fail closed on pathological motion or a very thin obstacle.
        timeOfImpact = Math.Clamp(time, 0f, 1f);
        normal = currentNormal;
        impactGeometryA = RotateGeometryAroundPivot(
            geometryA, rotationPivotA, linearDisplacementA, angularDisplacementA, timeOfImpact);
        impactGeometryB = RotateGeometryAroundPivot(
            geometryB, rotationPivotB, linearDisplacementB, angularDisplacementB, timeOfImpact);
        return currentNormal != Vector3.Zero;
    }

    private static float GetSafeSeparationAdvance(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        Vector3 rotationPivot,
        Vector3 linearDisplacement,
        Vector3 angularDisplacement,
        Vector3 separatingNormal,
        float obstaclePlane,
        float tolerance)
    {
        float angularSpeedSquared = angularDisplacement.LengthSquared();
        float angularSpeed = MathF.Sqrt(angularSpeedSquared);
        Vector3 angularAxis = angularSpeed > 1e-8f
            ? angularDisplacement / angularSpeed
            : Vector3.Zero;

        float earliestAdvance = float.PositiveInfinity;
        for (int index = 0; index < shape.Vertices.Count; index++)
        {
            Vector3 point = shape.GetStructurePoint(geometry, index);
            float gap = Vector3.Dot(point, separatingNormal) - obstaclePlane;
            float clearance = gap - tolerance;
            Vector3 offset = point - rotationPivot;

            Vector3 velocity = linearDisplacement
                + Vector3.Cross(angularDisplacement, offset);
            float normalVelocity = Vector3.Dot(velocity, separatingNormal);

            float normalAccelerationBound = 0f;
            if (angularSpeedSquared > 1e-12f)
            {
                // For a fixed world-space normal, the rotating vertex projection is a sinusoid.
                // Its amplitude is the projection of the vertex's offset perpendicular to the
                // rotation axis; omega^2 * amplitude bounds its second derivative for all t.
                Vector3 perpendicular = offset
                    - angularAxis * Vector3.Dot(offset, angularAxis);
                Vector3 tangent = Vector3.Cross(angularAxis, perpendicular);
                float cosineProjection = Vector3.Dot(perpendicular, separatingNormal);
                float sineProjection = Vector3.Dot(tangent, separatingNormal);
                float projectionAmplitude = MathF.Sqrt(
                    cosineProjection * cosineProjection + sineProjection * sineProjection);
                normalAccelerationBound = angularSpeedSquared * projectionAmplitude;
            }

            float candidateAdvance;
            if (normalAccelerationBound <= 1e-12f)
            {
                // No angular acceleration can close this plane. A non-negative normal velocity
                // means this vertex cannot become the first point of contact on this axis.
                if (normalVelocity >= -1e-8f)
                    continue;

                candidateAdvance = clearance <= 0f
                    ? 0f
                    : clearance / -normalVelocity;
            }
            else
            {
                if (clearance <= 0f && normalVelocity < -1e-8f)
                {
                    candidateAdvance = 0f;
                }
                else
                {
                    float discriminant = normalVelocity * normalVelocity
                        + 2f * normalAccelerationBound * clearance;
                    if (!float.IsFinite(discriminant) || discriminant < 0f)
                        continue;

                    candidateAdvance = (
                        normalVelocity + MathF.Sqrt(discriminant))
                        / normalAccelerationBound;
                    if (candidateAdvance < 0f || !float.IsFinite(candidateAdvance))
                        continue;
                }
            }

            earliestAdvance = MathF.Min(earliestAdvance, candidateAdvance);
        }

        return earliestAdvance;
    }

    private static float GetSafePairSeparationAdvance(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        Vector3 rotationPivotA,
        Vector3 linearDisplacementA,
        Vector3 angularDisplacementA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        Vector3 rotationPivotB,
        Vector3 linearDisplacementB,
        Vector3 angularDisplacementB,
        Vector3 separatingNormal,
        float tolerance)
    {
        float angularSpeedA = angularDisplacementA.Length();
        float angularSpeedB = angularDisplacementB.Length();
        float angularSpeedSquaredA = angularSpeedA * angularSpeedA;
        float angularSpeedSquaredB = angularSpeedB * angularSpeedB;
        Vector3 angularAxisA = angularSpeedA > 1e-8f
            ? angularDisplacementA / angularSpeedA
            : Vector3.Zero;
        Vector3 angularAxisB = angularSpeedB > 1e-8f
            ? angularDisplacementB / angularSpeedB
            : Vector3.Zero;

        float earliestAdvance = float.PositiveInfinity;
        for (int indexA = 0; indexA < shapeA.Vertices.Count; indexA++)
        {
            Vector3 pointA = shapeA.GetStructurePoint(geometryA, indexA);
            Vector3 offsetA = pointA - rotationPivotA;
            Vector3 velocityA = linearDisplacementA
                + Vector3.Cross(angularDisplacementA, offsetA);
            float accelerationBoundA = 0f;
            if (angularSpeedSquaredA > 1e-12f)
            {
                Vector3 perpendicularA = offsetA
                    - angularAxisA * Vector3.Dot(offsetA, angularAxisA);
                Vector3 tangentA = Vector3.Cross(angularAxisA, perpendicularA);
                float cosineA = Vector3.Dot(perpendicularA, separatingNormal);
                float sineA = Vector3.Dot(tangentA, separatingNormal);
                float projectedAmplitudeA = MathF.Sqrt(cosineA * cosineA + sineA * sineA);
                accelerationBoundA = angularSpeedSquaredA * projectedAmplitudeA;
            }

            for (int indexB = 0; indexB < shapeB.Vertices.Count; indexB++)
            {
                Vector3 pointB = shapeB.GetStructurePoint(geometryB, indexB);
                Vector3 offsetB = pointB - rotationPivotB;
                Vector3 velocityB = linearDisplacementB
                    + Vector3.Cross(angularDisplacementB, offsetB);
                float accelerationBoundB = 0f;
                if (angularSpeedSquaredB > 1e-12f)
                {
                    Vector3 perpendicularB = offsetB
                        - angularAxisB * Vector3.Dot(offsetB, angularAxisB);
                    Vector3 tangentB = Vector3.Cross(angularAxisB, perpendicularB);
                    float cosineB = Vector3.Dot(perpendicularB, separatingNormal);
                    float sineB = Vector3.Dot(tangentB, separatingNormal);
                    float projectedAmplitudeB = MathF.Sqrt(cosineB * cosineB + sineB * sineB);
                    accelerationBoundB = angularSpeedSquaredB * projectedAmplitudeB;
                }

                float clearance = Vector3.Dot(pointA - pointB, separatingNormal) - tolerance;
                if (clearance <= 0f)
                    return 0f;

                float normalVelocity = Vector3.Dot(velocityA - velocityB, separatingNormal);
                float normalAccelerationBound = accelerationBoundA + accelerationBoundB;
                float candidateAdvance;

                if (normalAccelerationBound <= 1e-12f)
                {
                    // With no curvature, this vertex pair closes the separating plane only
                    // when its relative normal velocity is negative.
                    if (normalVelocity >= -1e-8f)
                        continue;

                    candidateAdvance = clearance / -normalVelocity;
                }
                else
                {
                    // Bound the worst possible negative second derivative of the relative
                    // vertex-pair gap. The earliest root is a conservative lower bound.
                    float discriminant = normalVelocity * normalVelocity
                        + 2f * normalAccelerationBound * clearance;
                    if (!float.IsFinite(discriminant) || discriminant < 0f)
                        continue;

                    candidateAdvance = (
                        normalVelocity + MathF.Sqrt(discriminant))
                        / normalAccelerationBound;
                    if (!float.IsFinite(candidateAdvance) || candidateAdvance < 0f)
                        continue;
                }

                earliestAdvance = MathF.Min(earliestAdvance, candidateAdvance);
            }
        }

        return earliestAdvance;
    }

    private static BlockInstanceGeometry TranslateGeometry(
        BlockInstanceGeometry geometry,
        Vector3 displacement) =>
        new(geometry.Center + displacement, geometry.Dimensions, geometry.Orientation);

    private static BlockInstanceGeometry RotateGeometryAroundPivot(
        BlockInstanceGeometry geometry,
        Vector3 pivot,
        Vector3 linearDisplacement,
        Vector3 angularDisplacement,
        float time)
    {
        float angle = angularDisplacement.Length();
        Quaternion rotationDelta = angle > 1e-8f
            ? Quaternion.CreateFromAxisAngle(angularDisplacement / angle, angle * time)
            : Quaternion.Identity;

        Vector3 center = pivot
            + linearDisplacement * time
            + Vector3.Transform(geometry.Center - pivot, rotationDelta);
        Quaternion orientation = Quaternion.Normalize(
            Quaternion.Concatenate(geometry.Orientation, rotationDelta));
        return new BlockInstanceGeometry(center, geometry.Dimensions, orientation);
    }

    private static float GetMaximumRadius(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        Vector3 pivot)
    {
        float maximumRadiusSquared = 0f;
        for (int index = 0; index < shape.Vertices.Count; index++)
        {
            Vector3 offset = shape.GetStructurePoint(geometry, index) - pivot;
            maximumRadiusSquared = MathF.Max(maximumRadiusSquared, offset.LengthSquared());
        }

        return MathF.Sqrt(maximumRadiusSquared);
    }

    private static void GetMaximumSeparatingGap(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        out float maximumGap,
        out Vector3 normal)
    {
        List<Vector3> axes = BuildCollisionAxes(shapeA, geometryA, shapeB, geometryB);
        maximumGap = float.NegativeInfinity;
        normal = Vector3.Zero;

        foreach (Vector3 axis in axes)
        {
            GetProjectionRange(shapeA, geometryA, axis, out float minA, out float maxA);
            GetProjectionRange(shapeB, geometryB, axis, out float minB, out float maxB);

            float gapAtoB = minB - maxA;
            if (gapAtoB > maximumGap)
            {
                maximumGap = gapAtoB;
                normal = -axis;
            }

            float gapBtoA = minA - maxB;
            if (gapBtoA > maximumGap)
            {
                maximumGap = gapBtoA;
                normal = axis;
            }
        }

        if (!float.IsFinite(maximumGap))
            maximumGap = 0f;
        if (normal == Vector3.Zero)
        {
            Vector3 centerDelta = geometryA.Center - geometryB.Center;
            normal = centerDelta.LengthSquared() > 1e-12f
                ? Vector3.Normalize(centerDelta)
                : Vector3.UnitY;
        }
    }

    private static List<Vector3> BuildCollisionAxes(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB)
    {
        var axes = new List<Vector3>(shapeA.Faces.Count + shapeB.Faces.Count + 64);
        AddFaceNormals(shapeA, geometryA, axes);
        AddFaceNormals(shapeB, geometryB, axes);

        List<Vector3> edgesA = CollectEdgeDirections(shapeA, geometryA);
        List<Vector3> edgesB = CollectEdgeDirections(shapeB, geometryB);
        foreach (Vector3 edgeA in edgesA)
        foreach (Vector3 edgeB in edgesB)
            AddUniqueAxis(Vector3.Cross(edgeA, edgeB), axes);

        return axes;
    }

    private static void GetProjectionRange(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        Vector3 axis,
        out float minimum,
        out float maximum)
    {
        maximum = Vector3.Dot(shape.GetSupportPoint(geometry, axis), axis);
        minimum = Vector3.Dot(shape.GetSupportPoint(geometry, -axis), axis);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    /// <summary>
    /// Проверяет реальный контакт противоположных плоских граней с положительной площадью пересечения.
    /// Касание рёбрами/вершинами не создаёт физическую связь с кораблём.
    /// </summary>
    public static bool TouchesFace(
        ConvexBlockShape shapeA,
        BlockInstanceGeometry geometryA,
        ConvexBlockShape shapeB,
        BlockInstanceGeometry geometryB,
        float tolerance = 1e-4f)
    {
        ArgumentNullException.ThrowIfNull(shapeA);
        ArgumentNullException.ThrowIfNull(shapeB);
        if (!geometryA.IsValid || !geometryB.IsValid
            || !float.IsFinite(tolerance) || tolerance < 0f)
            return false;

        foreach (ConvexShapeFace faceA in shapeA.Faces)
        {
            Vector3 normalA = shapeA.GetStructureNormal(geometryA, faceA);
            Vector3 pointA = shapeA.GetStructurePoint(geometryA, faceA.VertexIndices[0]);
            (Vector3 axisU, Vector3 axisV) = BuildPlaneBasis(normalA);

            List<Vector2> polygonA = ProjectFace(shapeA, geometryA, faceA, axisU, axisV);
            EnsureCounterClockwise(polygonA);
            if (polygonA.Count < 3)
                continue;

            foreach (ConvexShapeFace faceB in shapeB.Faces)
            {
                Vector3 normalB = shapeB.GetStructureNormal(geometryB, faceB);
                if (Vector3.Dot(normalA, normalB) > -ParallelAxisTolerance)
                    continue;

                Vector3 pointB = shapeB.GetStructurePoint(geometryB, faceB.VertexIndices[0]);
                if (MathF.Abs(Vector3.Dot(normalA, pointB - pointA)) > tolerance)
                    continue;

                List<Vector2> polygonB = ProjectFace(shapeB, geometryB, faceB, axisU, axisV);
                EnsureCounterClockwise(polygonB);
                if (polygonB.Count < 3)
                    continue;

                List<Vector2> intersection = ClipConvexPolygon(polygonA, polygonB, tolerance);
                if (MathF.Abs(SignedArea(intersection)) > tolerance * tolerance)
                    return true;
            }
        }

        return false;
    }

    private static void AddFaceNormals(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        List<Vector3> axes)
    {
        foreach (ConvexShapeFace face in shape.Faces)
            AddUniqueAxis(shape.GetStructureNormal(geometry, face), axes);
    }

    private static List<Vector3> CollectEdgeDirections(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry)
    {
        var result = new List<Vector3>();
        Vector3 dimensions = geometry.Dimensions.Value;
        foreach (ConvexShapeFace face in shape.Faces)
        {
            for (int i = 0; i < face.VertexIndices.Count; i++)
            {
                Vector3 first = shape.Vertices[face.VertexIndices[i]];
                Vector3 second = shape.Vertices[face.VertexIndices[(i + 1) % face.VertexIndices.Count]];
                Vector3 localEdge = (second - first) * dimensions;
                Vector3 structureEdge = Vector3.Transform(localEdge, geometry.Orientation);
                AddUniqueAxis(structureEdge, result);
            }
        }
        return result;
    }

    private static void AddUniqueAxis(Vector3 candidate, List<Vector3> axes)
    {
        float lengthSquared = candidate.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < AxisEpsilon)
            return;

        Vector3 normalized = candidate / MathF.Sqrt(lengthSquared);
        foreach (Vector3 existing in axes)
            if (MathF.Abs(Vector3.Dot(existing, normalized)) > ParallelAxisTolerance)
                return;
        axes.Add(normalized);
    }

    private static (Vector3 U, Vector3 V) BuildPlaneBasis(Vector3 normal)
    {
        Vector3 reference = MathF.Abs(Vector3.Dot(normal, Vector3.UnitX)) < 0.8f
            ? Vector3.UnitX
            : Vector3.UnitY;
        Vector3 u = Vector3.Normalize(Vector3.Cross(reference, normal));
        Vector3 v = Vector3.Cross(normal, u);
        return (u, v);
    }

    private static List<Vector2> ProjectFace(
        ConvexBlockShape shape,
        BlockInstanceGeometry geometry,
        ConvexShapeFace face,
        Vector3 axisU,
        Vector3 axisV)
    {
        var projected = new List<Vector2>(face.VertexIndices.Count);
        foreach (int index in face.VertexIndices)
        {
            Vector3 point = shape.GetStructurePoint(geometry, index);
            projected.Add(new Vector2(Vector3.Dot(point, axisU), Vector3.Dot(point, axisV)));
        }
        return projected;
    }

    private static void EnsureCounterClockwise(List<Vector2> polygon)
    {
        if (SignedArea(polygon) < 0f)
            polygon.Reverse();
    }

    private static List<Vector2> ClipConvexPolygon(
        IReadOnlyList<Vector2> subject,
        IReadOnlyList<Vector2> clipper,
        float tolerance)
    {
        var output = subject.ToList();
        for (int edgeIndex = 0; edgeIndex < clipper.Count && output.Count > 0; edgeIndex++)
        {
            Vector2 edgeStart = clipper[edgeIndex];
            Vector2 edgeEnd = clipper[(edgeIndex + 1) % clipper.Count];
            Vector2 edge = edgeEnd - edgeStart;
            List<Vector2> input = output;
            output = [];

            Vector2 previous = input[^1];
            float previousDistance = Cross(edge, previous - edgeStart);
            bool previousInside = previousDistance >= -tolerance;
            foreach (Vector2 current in input)
            {
                float currentDistance = Cross(edge, current - edgeStart);
                bool currentInside = currentDistance >= -tolerance;

                if (currentInside)
                {
                    if (!previousInside)
                        output.Add(IntersectEdge(previous, current, previousDistance, currentDistance));
                    output.Add(current);
                }
                else if (previousInside)
                {
                    output.Add(IntersectEdge(previous, current, previousDistance, currentDistance));
                }

                previous = current;
                previousDistance = currentDistance;
                previousInside = currentInside;
            }
        }

        return output;
    }

    private static Vector2 IntersectEdge(
        Vector2 start,
        Vector2 end,
        float startDistance,
        float endDistance)
    {
        float denominator = startDistance - endDistance;
        if (MathF.Abs(denominator) < AxisEpsilon)
            return start;
        float amount = Math.Clamp(startDistance / denominator, 0f, 1f);
        return start + (end - start) * amount;
    }

    private static float SignedArea(IReadOnlyList<Vector2> polygon)
    {
        if (polygon.Count < 3)
            return 0f;

        float twiceArea = 0f;
        for (int i = 0; i < polygon.Count; i++)
        {
            Vector2 current = polygon[i];
            Vector2 next = polygon[(i + 1) % polygon.Count];
            twiceArea += current.X * next.Y - next.X * current.Y;
        }
        return twiceArea * 0.5f;
    }

    private static float Cross(Vector2 left, Vector2 right) =>
        left.X * right.Y - left.Y * right.X;
}
