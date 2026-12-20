using System.Numerics;
using Engine.Structures;
using Engine.World;

namespace GameShared.Content;

/// <summary>Создаёт одинаковую стартовую конструкцию для клиента и авторитетного сервера.</summary>
public static class StarterShipFactory
{
    public const int SizeX = 21;
    public const int SizeY = 13;
    public const int SizeZ = 31;

    public static BlockStructure Create(BlockRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var ship = new BlockStructure("Корабль", SizeX, SizeY, SizeZ, registry);
        Build(ship);
        return ship;
    }

    public static void Build(BlockStructure ship)
    {
        ArgumentNullException.ThrowIfNull(ship);

        int cx = ship.Core.X, cy = ship.Core.Y, cz = ship.Core.Z;

        // Все блоки занимают целые ячейки. Двигатели ориентируются поворотом блока,
        // а не смещением центра на дробную координату центра масс.
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            bool replacedByPropulsion = Math.Abs(x - cx) == 1
                && (z == cz - 3 || z == cz || z == cz + 1 || z == cz + 2);
            if ((x, cy, z) != ship.Core && !replacedByPropulsion)
                ship.PlaceBlockAt(x, cy, z, "block_hull");
        }

        // Реакторы симметричны относительно горизонтальной плоскости корпуса.
        ship.PlaceBlockAt(cx, cy + 1, cz, "block_reactor");
        ship.PlaceBlockAt(cx, cy - 1, cz, "block_reactor");
        ship.PlaceBlockAt(cx - 1, cy, cz - 4, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz - 4, "block_weapon");

        ushort engineId = ship.Registry.Get("block_engine").Id;
        ushort thrusterId = ship.Registry.Get("block_maneuvering_thruster").Id;
        var placements = new List<SpatialBlockPlacement>(11);

        // Основные двигатели направлены назад и стоят в ряд на кормовой грани корпуса.
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            placements.Add(CreatePlacement(
                engineId, x, cy, cz + 4, Vector3.UnitY, 0f));
        }

        // Реверсная пара на кормовой стороне.
        placements.Add(CreatePlacement(thrusterId, cx - 1, cy, cz - 3, Vector3.UnitY, MathF.PI));
        placements.Add(CreatePlacement(thrusterId, cx + 1, cy, cz - 3, Vector3.UnitY, MathF.PI));

        // Боковая тяга: сопла стоят в пустых ячейках по обе стороны от центрального корпуса.
        placements.Add(CreatePlacement(thrusterId, cx - 1, cy, cz, Vector3.UnitY, -MathF.PI / 2f));
        placements.Add(CreatePlacement(thrusterId, cx + 1, cy, cz, Vector3.UnitY, MathF.PI / 2f));

        // Вертикальная тяга: верхняя и нижняя пары расположены в соседних целых ячейках.
        placements.Add(CreatePlacement(thrusterId, cx - 1, cy, cz + 1, Vector3.UnitX, MathF.PI / 2f));
        placements.Add(CreatePlacement(thrusterId, cx + 1, cy, cz + 1, Vector3.UnitX, MathF.PI / 2f));
        placements.Add(CreatePlacement(thrusterId, cx - 1, cy, cz + 2, Vector3.UnitX, -MathF.PI / 2f));
        placements.Add(CreatePlacement(thrusterId, cx + 1, cy, cz + 2, Vector3.UnitX, -MathF.PI / 2f));

        if (!ship.TryPlaceSpatialBlocks(placements, out _))
            throw new InvalidOperationException("Не удалось установить сеточные двигатели стартового корабля.");

        ship.Refresh();

        SpatialBlockPlacement CreatePlacement(
            ushort blockId,
            int x,
            int y,
            int z,
            Vector3 rotationAxis,
            float rotationRadians)
        {
            Vector3 center = ship.CellToLocal(x, y, z);
            Quaternion orientation = Quaternion.CreateFromAxisAngle(rotationAxis, rotationRadians);
            return new SpatialBlockPlacement(
                BlockId: blockId,
                Geometry: new BlockInstanceGeometry(center, BlockDimensions.Unit, orientation));
        }
    }
}
