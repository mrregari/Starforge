using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Создаёт начальное поле астероидов для нового сектора.
/// Поле генерируется один раз: после первого сохранения его состав определяется snapshot,
/// поэтому истощённые или удалённые астероиды не появляются заново при каждой загрузке.
/// </summary>
public static class AsteroidFieldService
{
    public const int AsteroidsPerSector = 12;
    private const float MinimumRadius = 85f;
    private const float RadiusRange = 135f;
    private const float MinimumSeparation = 24f;
    public const int MaximumPlacementAttemptsPerAsteroid = 64;

    public static int Initialize(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        // Домашняя система пока служит тестовой площадкой, а не зоной добычи.
        if (runtime.Id == GalaxyRegistry.HomeSectorId)
            return 0;

        if (runtime.Entities.All.Any(entity =>
            string.Equals(entity.PrototypeId, "asteroid_small", StringComparison.Ordinal)))
        {
            return 0;
        }

        var random = new DeterministicRandom(CreateSeed(runtime.Descriptor));
        var positions = new List<Vector3>(AsteroidsPerSector);
        int spawned = 0;

        for (int index = 0; index < AsteroidsPerSector; index++)
        {
            Vector3 position = FindPosition(ref random, positions);
            positions.Add(position);

            SectorEntityLifecycleService.Spawn(runtime, "asteroid_small", asteroid =>
            {
                asteroid.Name = $"Астероид {index + 1:00}";
                asteroid.SetComponent(new AsteroidComponent(
                    AsteroidComponent.DefaultResourceId,
                    AsteroidComponent.DefaultMaximumReserve,
                    AsteroidComponent.DefaultMaximumReserve));

                TransformComponent transform = asteroid.GetComponent<TransformComponent>();
                transform.Position = position;
                transform.Rotation = Quaternion.CreateFromYawPitchRoll(
                    random.NextFloat() * MathF.Tau,
                    random.NextFloat() * MathF.Tau,
                    random.NextFloat() * MathF.Tau);
                float scale = 0.8f + random.NextFloat() * 0.7f;
                transform.Scale = new Vector3(scale);

                PhysicsComponent physics = asteroid.GetComponent<PhysicsComponent>();
                physics.LinearVelocity = new Vector3(
                    (random.NextFloat() - 0.5f) * 0.18f,
                    (random.NextFloat() - 0.5f) * 0.18f,
                    (random.NextFloat() - 0.5f) * 0.18f);
                physics.AngularVelocity = new Vector3(
                    (random.NextFloat() - 0.5f) * 0.08f,
                    (random.NextFloat() - 0.5f) * 0.08f,
                    (random.NextFloat() - 0.5f) * 0.08f);
            });
            spawned++;
        }

        return spawned;
    }

    private static ulong CreateSeed(SectorDescriptor descriptor)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong seed = unchecked((ulong)descriptor.Seed) ^ offset;
        foreach (byte value in descriptor.Id.Value.ToByteArray())
        {
            seed ^= value;
            seed = unchecked(seed * prime);
        }

        return seed;
    }

    private static Vector3 FindPosition(ref DeterministicRandom random, IReadOnlyList<Vector3> existing)
    {
        for (int attempt = 0; attempt < MaximumPlacementAttemptsPerAsteroid; attempt++)
        {
            float z = random.NextFloat() * 2f - 1f;
            float angle = random.NextFloat() * MathF.Tau;
            float horizontal = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float radius = MinimumRadius + random.NextFloat() * RadiusRange;
            var candidate = new Vector3(
                MathF.Cos(angle) * horizontal * radius,
                z * radius,
                MathF.Sin(angle) * horizontal * radius);

            bool separated = true;
            for (int i = 0; i < existing.Count; i++)
            {
                if (Vector3.DistanceSquared(candidate, existing[i]) < MinimumSeparation * MinimumSeparation)
                {
                    separated = false;
                    break;
                }
            }

            if (separated)
                return candidate;
        }

        throw new InvalidOperationException("Не удалось разместить астероиды без пересечения в пределах лимита попыток.");
    }

    /// <summary>Компактный PRNG с фиксированным алгоритмом, независимый от реализации System.Random.</summary>
    private struct DeterministicRandom(ulong seed)
    {
        private ulong _state = seed;

        public float NextFloat()
        {
            ulong value = NextUInt64() >> 40;
            return value / 16_777_216f;
        }

        private ulong NextUInt64()
        {
            ulong value = unchecked(_state += 0x9E3779B97F4A7C15UL);
            value = unchecked((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL);
            value = unchecked((value ^ (value >> 27)) * 0x94D049BB133111EBUL);
            return value ^ (value >> 31);
        }
    }
}
