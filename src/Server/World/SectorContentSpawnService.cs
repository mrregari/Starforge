using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Центральная точка bootstrap содержимого секторов.
/// Вызывается до публикации нового runtime; восстановленный snapshot остаётся источником истины.
/// </summary>
public static class SectorContentSpawnService
{
    public const int MaximumAsteroidsPerSector = AsteroidFieldService.AsteroidsPerSector;
    public const int MaximumAsteroidPlacementAttempts = AsteroidFieldService.MaximumPlacementAttemptsPerAsteroid;
    public const int MaximumMiningOutpostsPerSector = 1;

    /// <summary>
    /// Создаёт детерминированное начальное содержимое нового сектора или legacy snapshot.
    /// Домашний сектор намеренно остаётся свободной тестовой площадкой.
    /// </summary>
    public static int InitializeDefaultContent(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        int spawnedAsteroids = AsteroidFieldService.Initialize(runtime);
        if (spawnedAsteroids > MaximumAsteroidsPerSector)
        {
            throw new InvalidOperationException(
                $"Генератор сектора {runtime.Id} превысил лимит астероидов: {spawnedAsteroids}/{MaximumAsteroidsPerSector}.");
        }

        return spawnedAsteroids;
    }

    /// <summary>
    /// Создаёт не более одной добывающей станции в секторе.
    /// Home Sector исключён по умолчанию и требует отдельного явного разрешения.
    /// </summary>
    public static bool EnsureMiningOutpost(SectorRuntime runtime, bool allowHomeSector = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        if (runtime.Id == GalaxyRegistry.HomeSectorId && !allowHomeSector)
            return false;

        int existingCount = CountMiningOutposts(runtime);
        if (existingCount > MaximumMiningOutpostsPerSector)
        {
            throw new InvalidDataException(
                $"Сектор {runtime.Id} содержит {existingCount} добывающих станций при лимите {MaximumMiningOutpostsPerSector}.");
        }

        if (existingCount == MaximumMiningOutpostsPerSector)
            return false;

        SectorEntityLifecycleService.Spawn(runtime, "station_mining_outpost", station =>
        {
            station.Name = "Mining Outpost";
            TransformComponent transform = station.GetComponent<TransformComponent>();
            transform.Position = runtime.Id == GalaxyRegistry.HomeSectorId
                ? new Vector3(0f, 2f, -16f)
                : Vector3.Zero;
            transform.Scale = new Vector3(8f, 4f, 8f);
        });

        return true;
    }

    /// <summary>Явное создание станции Home Sector; для прочих секторов использование запрещено.</summary>
    public static bool EnsureHomeOutpost(SectorRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (runtime.Id != GalaxyRegistry.HomeSectorId)
        {
            throw new ArgumentException(
                "Home Outpost можно создавать только в домашнем секторе.",
                nameof(runtime));
        }

        return EnsureMiningOutpost(runtime, allowHomeSector: true);
    }

    private static int CountMiningOutposts(SectorRuntime runtime)
    {
        int count = 0;
        foreach (Entity entity in runtime.Entities.All)
        {
            if (string.Equals(entity.PrototypeId, "station_mining_outpost", StringComparison.Ordinal))
                count++;
        }

        return count;
    }
}
