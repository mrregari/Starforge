using System.Numerics;

namespace GameShared.World;

/// <summary>Правила безопасного перехода корабля между соседними секторами.</summary>
public static class SectorTransitionRules
{
    /// <summary>
    /// Разрешает переход только в сектор, соседний по одной оси.
    /// Локальное положение корабля внутри сектора сохраняется.
    /// </summary>
    public static bool TryCalculateDestination(
        Vector3 currentPosition,
        SectorCoordinates currentSector,
        SectorCoordinates targetSector,
        out Vector3 destination)
    {
        destination = default;

        if (!IsFinite(currentPosition)
            || SectorCoordinates.FromWorldPosition(currentPosition) != currentSector)
        {
            return false;
        }

        long dx = Math.Abs((long)targetSector.X - currentSector.X);
        long dy = Math.Abs((long)targetSector.Y - currentSector.Y);
        long dz = Math.Abs((long)targetSector.Z - currentSector.Z);

        // Пока переходы разрешены только в один из шести непосредственно соседних секторов.
        if (dx + dy + dz != 1)
            return false;

        double localX = currentPosition.X - (double)currentSector.X * SectorCoordinates.SectorSize;
        double localY = currentPosition.Y - (double)currentSector.Y * SectorCoordinates.SectorSize;
        double localZ = currentPosition.Z - (double)currentSector.Z * SectorCoordinates.SectorSize;

        destination = new Vector3(
            (float)(targetSector.X * (double)SectorCoordinates.SectorSize + localX),
            (float)(targetSector.Y * (double)SectorCoordinates.SectorSize + localY),
            (float)(targetSector.Z * (double)SectorCoordinates.SectorSize + localZ));

        if (!IsFinite(destination))
            return false;

        try
        {
            return SectorCoordinates.FromWorldPosition(destination) == targetSector;
        }
        catch (ArgumentOutOfRangeException)
        {
            // Не позволяем координатам за пределами поддерживаемого мира ломать сетевой обработчик.
            destination = default;
            return false;
        }
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X)
        && float.IsFinite(value.Y)
        && float.IsFinite(value.Z);
}
