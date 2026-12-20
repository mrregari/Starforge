using System.Numerics;
using Engine.Structures;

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
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            if ((x, cy, z) != ship.Core)
                ship.PlaceBlockAt(x, cy, z, "block_hull");
        }

        // Крылья.
        for (int z = cz; z <= cz + 1; z++)
        for (int dx = 2; dx <= 3; dx++)
        {
            ship.PlaceBlockAt(cx - dx, cy, z, "block_hull");
            ship.PlaceBlockAt(cx + dx, cy, z, "block_hull");
        }

        // Реактор над мостиком, двигатели в корме, орудия в носу.
        ship.PlaceBlockAt(cx, cy + 1, cz + 1, "block_reactor");
        for (int x = cx - 1; x <= cx + 1; x++)
            ship.PlaceBlockAt(x, cy, cz + 4, "block_engine");
        ship.PlaceBlockAt(cx - 1, cy, cz - 4, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz - 4, "block_weapon");

        // Стартовый корабль должен уметь не только разгоняться вперёд:
        // S, A/D и Space/Ctrl тоже требуют физических сопел нужного направления.
        // Ставим по одному маневровому соплу на каждую дополнительную ось.
        ushort thrusterId = ship.Registry.Get("block_maneuvering_thruster").Id;
        SpatialBlockPlacement[] maneuveringThrusters =
        [
            // S — реверс (+Z), сопло находится в носу.
            CreateThruster(cx, cy, cz - 4, Vector3.UnitY, MathF.PI),
            // D/A — боковая тяга (+X/-X), сопла стоят с противоположных сторон корпуса.
            CreateThruster(cx - 4, cy, cz, Vector3.UnitY, -MathF.PI / 2f),
            CreateThruster(cx + 4, cy, cz, Vector3.UnitY, MathF.PI / 2f),
            // Space/Ctrl — вертикальная тяга (+Y/-Y), сопла стоят под корпусом и над ним.
            CreateThruster(cx, cy - 1, cz, Vector3.UnitX, MathF.PI / 2f),
            CreateThruster(cx, cy + 1, cz, Vector3.UnitX, -MathF.PI / 2f)
        ];

        for (int i = 0; i < maneuveringThrusters.Length; i++)
            maneuveringThrusters[i] = maneuveringThrusters[i] with { BlockId = thrusterId };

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
