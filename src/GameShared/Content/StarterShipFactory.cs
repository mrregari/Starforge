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

        // Центральный корпус занимает целые ячейки; боковые RCS и вертикальные
        // сопла устанавливаются в заранее освобождённые сеточные позиции.
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            bool replacedByPropulsion = Math.Abs(x - cx) == 1
                && (Math.Abs(z - cz) == 1 || Math.Abs(z - cz) == 2);
            if ((x, cy, z) != ship.Core && !replacedByPropulsion)
                ship.PlaceBlockAt(x, cy, z, "block_hull");
        }

        // Симметричные реакторы удерживают центр масс в центре ядра.
        ship.PlaceBlockAt(cx, cy + 1, cz, "block_reactor");
        ship.PlaceBlockAt(cx, cy - 1, cz, "block_reactor");

        // Боковые балки соединяют внешние RCS-сопла с реакторами и ядром.
        foreach (int yOffset in new[] { -1, 1 })
        foreach (int side in new[] { -1, 1 })
        {
            ship.PlaceBlockAt(cx + side, cy + yOffset, cz, "block_hull");
            ship.PlaceBlockAt(cx + side * 2, cy + yOffset, cz, "block_hull");
        }

        // Оружие вынесено на одинаковое расстояние к носу и корме.
        ship.PlaceBlockAt(cx - 1, cy, cz - 5, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz - 5, "block_weapon");
        ship.PlaceBlockAt(cx - 1, cy, cz + 5, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz + 5, "block_weapon");

        // Четыре промышленных лазера образуют симметричные носовую и кормовую пары.
        // Это сохраняет центр масс корабля и не создаёт лишний момент при вертикальной тяге.
        ship.PlaceBlockAt(cx - 1, cy, cz - 6, "block_mining_laser");
        ship.PlaceBlockAt(cx + 1, cy, cz - 6, "block_mining_laser");
        ship.PlaceBlockAt(cx - 1, cy, cz + 6, "block_mining_laser");
        ship.PlaceBlockAt(cx + 1, cy, cz + 6, "block_mining_laser");

        ushort engineId = ship.Registry.Get("block_engine").Id;
        ushort thrusterId = ship.Registry.Get("block_maneuvering_thruster").Id;
        var placements = new List<SpatialBlockPlacement>(18);

        // Основные двигатели на корме и реверсные двигатели на носу — симметричная пара.
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            placements.Add(CreatePlacement(engineId, x, cy, cz + 4, Vector3.UnitY, 0f));
            placements.Add(CreatePlacement(engineId, x, cy, cz - 4, Vector3.UnitY, MathF.PI));
        }

        // На каждом борту два сопла на разной высоте: суммарная линия тяги проходит
        // через центр масс и не создаёт лишний момент рыскания.
        foreach (int yOffset in new[] { -1, 1 })
        {
            placements.Add(CreatePlacement(
                thrusterId, cx - 3, cy + yOffset, cz, Vector3.UnitY, -MathF.PI / 2f));
            placements.Add(CreatePlacement(
                thrusterId, cx + 3, cy + yOffset, cz, Vector3.UnitY, MathF.PI / 2f));
        }

        // По четыре вертикальных сопла на направление: симметрия по X и Z
        // сохраняет центр тяги на линии центра масс.
        foreach (int xOffset in new[] { -1, 1 })
        {
            foreach (int zOffset in new[] { -1, 1 })
                placements.Add(CreatePlacement(
                    thrusterId, cx + xOffset, cy, cz + zOffset, Vector3.UnitX, MathF.PI / 2f));

            foreach (int zOffset in new[] { -2, 2 })
                placements.Add(CreatePlacement(
                    thrusterId, cx + xOffset, cy, cz + zOffset, Vector3.UnitX, -MathF.PI / 2f));
        }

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
