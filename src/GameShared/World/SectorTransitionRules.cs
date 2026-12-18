namespace GameShared.World;

/// <summary>Правила гиперпрыжка между логическими позициями на карте галактики.</summary>
public static class SectorTransitionRules
{
    /// <summary>
    /// Текущий прототип гиперпрыжка ограничен одной соседней позицией карты.
    /// Дальность измеряется на карте галактики, а не мировыми единицами внутри сектора.
    /// </summary>
    public const int DefaultHyperjumpRange = 1;

    public static bool CanHyperjump(
        SectorCoordinates currentSector,
        SectorCoordinates targetSector,
        int maximumRange = DefaultHyperjumpRange)
    {
        if (maximumRange <= 0 || currentSector == targetSector)
            return false;

        return currentSector.ManhattanDistanceTo(targetSector) <= maximumRange;
    }
}
