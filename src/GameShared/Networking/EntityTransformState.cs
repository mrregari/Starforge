using System.Numerics;

namespace GameShared.Networking;

/// <summary>Сериализуемый вектор для сообщений сетевой репликации.</summary>
public readonly record struct Vector3State(float X, float Y, float Z)
{
    public bool IsFinite => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);

    public Vector3 ToVector3() => new(X, Y, Z);

    public static Vector3State From(Vector3 value) => new(value.X, value.Y, value.Z);

    public static Vector3State Lerp(Vector3State from, Vector3State to, float amount) =>
        From(Vector3.Lerp(from.ToVector3(), to.ToVector3(), amount));
}

/// <summary>Сериализуемый кватернион для сообщений сетевой репликации.</summary>
public readonly record struct QuaternionState(float X, float Y, float Z, float W)
{
    public bool IsFinite =>
        float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z) && float.IsFinite(W);

    public Quaternion ToQuaternion()
    {
        var value = new Quaternion(X, Y, Z, W);
        return value.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(value);
    }

    public static QuaternionState From(Quaternion value)
    {
        value = value.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(value);
        return new QuaternionState(value.X, value.Y, value.Z, value.W);
    }

    public static QuaternionState Slerp(QuaternionState from, QuaternionState to, float amount) =>
        From(Quaternion.Slerp(from.ToQuaternion(), to.ToQuaternion(), amount));
}

/// <summary>Авторитетное сетевое состояние Transform одной сущности.</summary>
public readonly record struct EntityTransformState(
    long EntityId,
    string PrototypeId,
    Vector3State Position,
    QuaternionState Rotation,
    Vector3State Scale)
{
    public bool IsValid
    {
        get
        {
            float rotationLengthSquared =
                Rotation.X * Rotation.X + Rotation.Y * Rotation.Y
                + Rotation.Z * Rotation.Z + Rotation.W * Rotation.W;

            return EntityId > 0
                && !string.IsNullOrWhiteSpace(PrototypeId)
                && Position.IsFinite
                && Rotation.IsFinite
                && float.IsFinite(rotationLengthSquared)
                && rotationLengthSquared >= 1e-8f
                && Scale.IsFinite;
        }
    }

    public static EntityTransformState Interpolate(
        EntityTransformState from,
        EntityTransformState to,
        float amount)
    {
        if (from.EntityId != to.EntityId
            || !string.Equals(from.PrototypeId, to.PrototypeId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Нельзя интерполировать состояния разных сущностей.", nameof(to));
        }

        amount = Math.Clamp(amount, 0f, 1f);
        return new EntityTransformState(
            to.EntityId,
            to.PrototypeId,
            Vector3State.Lerp(from.Position, to.Position, amount),
            QuaternionState.Slerp(from.Rotation, to.Rotation, amount),
            Vector3State.Lerp(from.Scale, to.Scale, amount));
    }
}

/// <summary>
/// Буфер интерполяции двух последовательных авторитетных состояний.
/// Используется клиентом для сглаживания сетевых обновлений между пакетами.
/// </summary>
public sealed class EntityTransformInterpolator
{
    private readonly float _sampleIntervalSeconds;
    private EntityTransformState _previous;
    private EntityTransformState _current;
    private float _elapsedSeconds;

    public EntityTransformInterpolator(
        EntityTransformState initialState,
        float sampleIntervalSeconds = 1f / 20f)
    {
        if (!initialState.IsValid)
            throw new ArgumentException("Начальное состояние сущности некорректно.", nameof(initialState));
        if (!float.IsFinite(sampleIntervalSeconds) || sampleIntervalSeconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(sampleIntervalSeconds));

        _previous = initialState;
        _current = initialState;
        _sampleIntervalSeconds = sampleIntervalSeconds;
    }

    public EntityTransformState Current =>
        EntityTransformState.Interpolate(
            _previous,
            _current,
            Math.Clamp(_elapsedSeconds / _sampleIntervalSeconds, 0f, 1f));

    public void Push(EntityTransformState state)
    {
        if (!state.IsValid)
            throw new ArgumentException("Сетевое состояние сущности некорректно.", nameof(state));
        if (state.EntityId != _current.EntityId
            || !string.Equals(state.PrototypeId, _current.PrototypeId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Получено состояние другой сущности.", nameof(state));
        }

        _previous = Current;
        _current = state;
        _elapsedSeconds = 0f;
    }

    public void Advance(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        _elapsedSeconds = Math.Min(_sampleIntervalSeconds, _elapsedSeconds + deltaSeconds);
    }
}
