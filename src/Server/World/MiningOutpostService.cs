using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>Создаёт одну публичную добывающую станцию в каждом секторе.</summary>
public static class MiningOutpostService
{
    public static bool EnsureInitialized(SectorRuntime runtime, bool allowHomeSector = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        // SectorRuntimeManager сохраняет домашний сектор тестовой площадкой по умолчанию.
        // Dedicated/gameplay-сервер явно включает точку доставки для первой альфы.
        if (runtime.Id == GalaxyRegistry.HomeSectorId && !allowHomeSector)
            return false;

        if (runtime.Entities.All.Any(entity =>
            string.Equals(entity.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)))
        {
            return false;
        }

        Entity station = runtime.Entities.Spawn("station_mining_outpost");
        station.Name = "Mining Outpost";

        TransformComponent transform = station.GetComponent<TransformComponent>();
        transform.Position = runtime.Id == GalaxyRegistry.HomeSectorId
            ? new Vector3(0f, 2f, -16f)
            : Vector3.Zero;
        transform.Scale = new Vector3(8f, 4f, 8f);

        station.SetComponent(new SectorComponent(runtime.Id));
        runtime.Sectors.Register(station, runtime.Id);
        return true;
    }
}
