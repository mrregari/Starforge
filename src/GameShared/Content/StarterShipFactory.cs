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

        // Корпус 3x1x7 вдоль оси Z; нос корабля направлен в сторону -Z.
        // В нескольких ячейках сразу ставим маневровые двигатели вместо корпуса:
        // это сохраняет прежний внешний габарит и не создаёт выступающих коллайдеров.
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            bool replacedByThruster = Math.Abs(x - cx) == 1
                && (z == cz - 3 || z == cz || z == cz + 1);
            if ((x, cy, z) != ship.Core && !replacedByThruster)
                ship.PlaceBlockAt(x, cy, z, "block_hull");
        }

        // Крылья. Крайние ячейки будут заняты боковыми маневровыми соплами.
        for (int z = cz; z <= cz + 1; z++)
        {
            ship.PlaceBlockAt(cx - 2, cy, z, "block_hull");
            ship.PlaceBlockAt(cx + 2, cy, z, "block_hull");
        }

        // Реактор над мостиком, двигатели в корме, орудия в носу.
        ship.PlaceBlockAt(cx, cy + 1, cz + 1, "block_reactor");
        for (int x = cx - 1; x <= cx + 1; x++)
            ship.PlaceBlockAt(x, cy, cz + 4, "block_engine");
        ship.PlaceBlockAt(cx - 1, cy, cz - 4, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz - 4, "block_weapon");

        // Стартовый корабль должен уметь перемещаться по всем трём осям.
        // Парные сопла расположены симметрично, чтобы тяга не создавала лишний момент.
        ushort thrusterId = ship.Registry.Get("block_maneuvering_thruster").Id;
        SpatialBlockPlacement[] maneuveringThrusters =
        [
            // S — реверс (+Z), сопла встроены в переднюю часть корпуса за орудиями.
            CreateThruster(cx - 1, cy, cz - 3, Vector3.UnitY, MathF.PI),
            CreateThruster(cx + 1, cy, cz - 3, Vector3.UnitY, MathF.PI),

            // D/A — боковая тяга (+X/-X), по два сопла на каждом крыле.
            CreateThruster(cx - 3, cy, cz, Vector3.UnitY, -MathF.PI / 2f),
            CreateThruster(cx - 3, cy, cz + 1, Vector3.UnitY, -MathF.PI / 2f),
            CreateThruster(cx + 3, cy, cz, Vector3.UnitY, MathF.PI / 2f),
            CreateThruster(cx + 3, cy, cz + 1, Vector3.UnitY, MathF.PI / 2f),

            // Space/Ctrl — вертикальная тяга (+Y/-Y), тоже сбалансированная пара.
            CreateThruster(cx - 1, cy, cz, Vector3.UnitX, MathF.PI / 2f),
            CreateThruster(cx + 1, cy, cz, Vector3.UnitX, MathF.PI / 2f),
            CreateThruster(cx - 1, cy, cz + 1, Vector3.UnitX, -MathF.PI / 2f),
            CreateThruster(cx + 1, cy, cz + 1, Vector3.UnitX, -MathF.PI / 2f)
        ];

        if (!ship.TryPlaceSpatialBlocks(maneuveringThrusters, out _))
        {
            throw new InvalidOperationException(
                "Не удалось установить штатные маневровые двигатели стартового корабля.");
        }

        SpatialBlockPlacement CreateThruster(
            int x,
            int y,
            int z,
            Vector3 rotationAxis,
            float rotationRadians)
        {
            Quaternion orientation = Quaternion.CreateFromAxisAngle(rotationAxis, rotationRadians);
            return new SpatialBlockPlacement(
                BlockId: thrusterId,
                Geometry: new BlockInstanceGeometry(
                    ship.CellToLocal(x, y, z),
                    BlockDimensions.Unit,
                    orientation));
        }
    }
}
