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
        // В ячейках для силовых модулей корпус не размещается.
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            bool replacedByPropulsion = Math.Abs(x - cx) == 1
                && (z == cz - 3 || z == cz || z == cz + 1);
            if ((x, cy, z) != ship.Core && !replacedByPropulsion)
                ship.PlaceBlockAt(x, cy, z, "block_hull");
        }

        // Внутренние секции крыльев соединяют боковые маневровые двигатели с корпусом.
        // Внешние ячейки остаются под RCS.
        // Внутренние секции крыльев соединяют боковые маневровые двигатели с корпусом.
        for (int z = cz; z <= cz + 1; z++)
        {
            ship.PlaceBlockAt(cx - 2, cy, z, "block_hull");
            ship.PlaceBlockAt(cx + 2, cy, z, "block_hull");
        }

        ship.PlaceBlockAt(cx, cy + 1, cz + 1, "block_reactor");
        ship.PlaceBlockAt(cx - 1, cy, cz - 4, "block_weapon");
        ship.PlaceBlockAt(cx + 1, cy, cz - 4, "block_weapon");

        // Сначала вычисляем центр масс базового корпуса. Продольные двигатели
        // размещаются на его высоте, иначе тяга ниже реактора заметно клюёт носом.
        ship.Refresh();
        Vector3 initialCenterOfMass = ship.Stats.CenterOfMass;
        ushort engineId = ship.Registry.Get("block_engine").Id;
        ushort thrusterId = ship.Registry.Get("block_maneuvering_thruster").Id;

        var axialThrusters = new List<SpatialBlockPlacement>(5);
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            axialThrusters.Add(CreatePlacement(
                engineId, x, cz + 4, initialCenterOfMass.Y,
                ship.CellToLocal(x, cy, cz + 4).Z,
                Vector3.UnitY, 0f));
        }

        // Реверсная пара также проходит через центр масс и не создаёт тангаж.
        axialThrusters.Add(CreatePlacement(
            thrusterId, cx - 1, cz - 3, initialCenterOfMass.Y,
            ship.CellToLocal(cx - 1, cy, cz - 3).Z,
            Vector3.UnitY, MathF.PI));
        axialThrusters.Add(CreatePlacement(
            thrusterId, cx + 1, cz - 3, initialCenterOfMass.Y,
            ship.CellToLocal(cx + 1, cy, cz - 3).Z,
            Vector3.UnitY, MathF.PI));

        if (!ship.TryPlaceSpatialBlocks(axialThrusters, out _))
        {
            throw new InvalidOperationException(
                "Не удалось установить продольные двигатели стартового корабля.");
        }

        // Продольные двигатели изменили Z-центр масс, но не Y: все они добавлены
        // на исходной высоте центра масс. Остальные сопла выставляем уже по новому COM.
        ship.Refresh();
        Vector3 centerOfMass = ship.Stats.CenterOfMass;

        SpatialBlockPlacement[] transverseThrusters =
        [
            // D / A: по два кубических сопла на борт. Они стоят выше и ниже COM
            // на одинаковом расстоянии, поэтому боковая тяга не создаёт рыскание.
            CreatePlacement(thrusterId, cx - 3, cz, centerOfMass.Y - 0.5f,
                centerOfMass.Z, Vector3.UnitY, -MathF.PI / 2f),
            CreatePlacement(thrusterId, cx - 3, cz, centerOfMass.Y + 0.5f,
                centerOfMass.Z, Vector3.UnitY, -MathF.PI / 2f),
            CreatePlacement(thrusterId, cx + 3, cz, centerOfMass.Y - 0.5f,
                centerOfMass.Z, Vector3.UnitY, MathF.PI / 2f),
            CreatePlacement(thrusterId, cx + 3, cz, centerOfMass.Y + 0.5f,
                centerOfMass.Z, Vector3.UnitY, MathF.PI / 2f),

            // Space / Ctrl: парные сопла стоят симметрично по X и в плоскости COM по Z.
            CreatePlacement(thrusterId, cx - 1, cz, centerOfMass.Y,
                centerOfMass.Z, Vector3.UnitX, MathF.PI / 2f),
            CreatePlacement(thrusterId, cx + 1, cz, centerOfMass.Y,
                centerOfMass.Z, Vector3.UnitX, MathF.PI / 2f),
            CreatePlacement(thrusterId, cx - 2, cz, centerOfMass.Y,
                centerOfMass.Z, Vector3.UnitX, -MathF.PI / 2f),
            CreatePlacement(thrusterId, cx + 2, cz, centerOfMass.Y,
                centerOfMass.Z, Vector3.UnitX, -MathF.PI / 2f)
        ];

        if (!ship.TryPlaceSpatialBlocks(transverseThrusters, out _))
        {
            throw new InvalidOperationException(
                "Не удалось установить маневровые двигатели стартового корабля.");
        }

        SpatialBlockPlacement CreatePlacement(
            ushort blockId,
            int x,
            int z,
            float centerY,
            float centerZ,
            Vector3 rotationAxis,
            float rotationRadians)
        {
            Vector3 center = ship.CellToLocal(x, cy, z);
            center.Y = centerY;
            center.Z = centerZ;
            Quaternion orientation = Quaternion.CreateFromAxisAngle(rotationAxis, rotationRadians);
            return new SpatialBlockPlacement(
                BlockId: blockId,
                Geometry: new BlockInstanceGeometry(center, BlockDimensions.Unit, orientation));
        }
    }
}
