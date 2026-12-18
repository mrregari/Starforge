namespace GameShared.World;

/// <summary>
/// Целочисленные координаты сектора на карте галактики.
/// Это идентификатор/позиция на карте, а не координаты или границы игрового пространства.
/// Размер игрового пространства сектора не задаётся этим типом.
/// </summary>
public readonly record struct SectorCoordinates(int X, int Y, int Z)
{
    /// <summary>Манхэттенское расстояние между позициями на карте галактики.</summary>
    public long ManhattanDistanceTo(SectorCoordinates other) =>
        Math.Abs((long)X - other.X)
        + Math.Abs((long)Y - other.Y)
        + Math.Abs((long)Z - other.Z);
}
