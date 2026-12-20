using System.Numerics;

namespace GameShared.Physics;

/// <summary>
/// Временная история начала текущего fixed step. Не является ECS-компонентом
/// и не попадает в snapshots: используется только collision systems внутри одного tick.
/// </summary>
public sealed class PhysicsStepContext
{
    private readonly Dictionary<long, PhysicsStepPose> _startPoses = new();

    public void BeginStep() => _startPoses.Clear();

    public void CaptureStartPose(long entityId, Vector3 position, Quaternion rotation)
    {
        if (entityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(entityId));
        if (!IsFinite(position) || !IsFinite(rotation) || rotation.LengthSquared() <= 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(position));

        _startPoses[entityId] = new PhysicsStepPose(position, Quaternion.Normalize(rotation));
    }

    public bool TryGetStartPose(long entityId, out PhysicsStepPose pose) =>
        _startPoses.TryGetValue(entityId, out pose);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}

/// <summary>Положение и ориентация сущности в начале текущего fixed step.</summary>
public readonly record struct PhysicsStepPose(Vector3 Position, Quaternion Rotation);
