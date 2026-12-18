using System.Numerics;

namespace GameShared.World;

/// <summary>Целочисленные координаты сектора в трёхмерной сетке игрового мира.</summary>
public readonly record struct SectorCoordinates(int X, int Y, int Z)
{
    /// <summary>Размер стороны сектора в мировых единицах. Позже значение можно вынести в конфигурацию.</summary>
    public const float SectorSize = 1024f;

    /// <summary>Преобразует мировую позицию в сектор; отрицательные координаты округляются вниз.</summary>
    public static SectorCoordinates FromWorldPosition(Vector3 position)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentOutOfRangeException(nameof(position), "Позиция должна содержать конечные координаты.");

        return new SectorCoordinates(
            ToSectorCoordinate(position.X),
            ToSectorCoordinate(position.Y),
            ToSectorCoordinate(position.Z));
    }

    private static int ToSectorCoordinate(float coordinate)
    {
        double sector = Math.Floor(coordinate / (double)SectorSize);
        if (sector < int.MinValue || sector > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(coordinate), "Позиция находится за пределами координатной сетки секторов.");

        return (int)sector;
    }
}
