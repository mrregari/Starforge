using System.Numerics;
using Engine.Structures;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class StarterShipFlightTests
{
    [Fact]
    public void StarterShip_AllBlockCentresAreOnTheGridAndUseUnitCells()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);

        Assert.True(structure.SpatialBlocks.Count > 1);
        ushort miningLaserId = content.Blocks.Get("block_mining_laser").Id;
        int miningLaserCount = 0;
        for (int z = 0; z < structure.Grid.SizeZ; z++)
        for (int y = 0; y < structure.Grid.SizeY; y++)
        for (int x = 0; x < structure.Grid.SizeX; x++)
        {
            if (structure.Grid.GetBlock(x, y, z).Id == miningLaserId)
                miningLaserCount++;
        }
        Assert.Equal(2, miningLaserCount);
        Assert.Contains(content.Blocks.Buildable, block => block.Id == miningLaserId);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
        Assert.All(structure.EnumerateSpatialBlocks(), block =>
        {
            Assert.Equal(Vector3.One, block.Geometry.Dimensions.Value);
            Assert.InRange(MathF.Abs(block.Geometry.Center.X - MathF.Round(block.Geometry.Center.X)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(block.Geometry.Center.Y - MathF.Round(block.Geometry.Center.Y)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(block.Geometry.Center.Z - MathF.Round(block.Geometry.Center.Z)), 0f, 1e-5f);
        });

        Assert.InRange(MathF.Abs(structure.Stats.CenterOfMass.X), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(structure.Stats.CenterOfMass.Y), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(structure.Stats.CenterOfMass.Z), 0f, 1e-5f);
    }

    [Fact]
    public void StarterShip_TranslatesInAllSixDirectionsThroughGameplaySystems()
    {
        GameContent content = ContentLoader.Load();
        (string Name, ShipControlState Input, Vector3 Direction)[] commands =
        [
            ("W / forward", new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f), -Vector3.UnitZ),
            ("S / reverse", new ShipControlState(Throttle: -1f, Pitch: 0f, Yaw: 0f, Roll: 0f), Vector3.UnitZ),
            ("D / right", new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1f), Vector3.UnitX),
            ("A / left", new ShipControlState(0f, 0f, 0f, 0f, Strafe: -1f), -Vector3.UnitX),
            ("Space / up", new ShipControlState(0f, 0f, 0f, 0f, Vertical: 1f), Vector3.UnitY),
            ("Ctrl / down", new ShipControlState(0f, 0f, 0f, 0f, Vertical: -1f), -Vector3.UnitY)
        ];

        foreach ((string name, ShipControlState input, Vector3 expectedDirection) in commands)
        {
            EntityManager entities = content.CreateEntityManager();
            Entity ship = entities.Spawn("ship_scout");
            ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));

            TransformComponent transform = ship.GetComponent<TransformComponent>();
            Vector3 startPosition = new(0f, 100f, 0f);
            transform.Position = startPosition;
            ship.GetComponent<ShipControlComponent>().SetInput(input);

            var systems = content.CreateSystemRunner();
            for (int tick = 0; tick < 120; tick++)
                systems.Update(entities, 1f / 60f);

            Vector3 displacement = transform.Position - startPosition;
            float distance = displacement.Length();
            Assert.True(
                distance > 0.1f,
                $"{name} produced insufficient movement: displacement={displacement}, " +
                $"velocity={ship.GetComponent<PhysicsComponent>().LinearVelocity}.");

            float alignment = Vector3.Dot(Vector3.Normalize(displacement), expectedDirection);
            Assert.True(
                alignment > 0.95f,
                $"{name} moved in the wrong direction: displacement={displacement}, " +
                $"expected={expectedDirection}, alignment={alignment:F3}.");
        }
    }

    [Fact]
    public void StarterShip_AutomaticallyStopsAfterTranslationInputIsReleased()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = new Vector3(3f, -2f, -8f);
        ship.GetComponent<ShipControlComponent>().SetInput(ShipControlState.Neutral);

        var systems = content.CreateSystemRunner();
        for (int tick = 0; tick < 600; tick++)
            systems.Update(entities, 1f / 60f);

        Assert.True(
            physics.LinearVelocity.Length() < 0.05f,
            $"Starter ship did not automatically stop: velocity={physics.LinearVelocity}, " +
            $"speed={physics.LinearVelocity.Length():F3}.");
    }

    [Fact]
    public void StarterShip_TranslationCommandsDoNotCauseNoticeableUnwantedRotation()
    {
        GameContent content = ContentLoader.Load();
        (string Name, ShipControlState Input)[] commands =
        [
            ("W / forward", new ShipControlState(1f, 0f, 0f, 0f)),
            ("S / reverse", new ShipControlState(-1f, 0f, 0f, 0f)),
            ("D / right", new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1f)),
            ("A / left", new ShipControlState(0f, 0f, 0f, 0f, Strafe: -1f)),
            ("Space / up", new ShipControlState(0f, 0f, 0f, 0f, Vertical: 1f)),
            ("Ctrl / down", new ShipControlState(0f, 0f, 0f, 0f, Vertical: -1f))
        ];

        var failures = new List<string>();
        foreach ((string name, ShipControlState input) in commands)
        {
            EntityManager entities = content.CreateEntityManager();
            Entity ship = entities.Spawn("ship_scout");
            ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
            TransformComponent transform = ship.GetComponent<TransformComponent>();
            transform.Position = new Vector3(0f, 100f, 0f);
            ship.GetComponent<ShipControlComponent>().SetInput(input);

            var systems = content.CreateSystemRunner();
            for (int tick = 0; tick < 120; tick++)
                systems.Update(entities, 1f / 60f);

            PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
            float angularSpeed = physics.AngularVelocity.Length();
            float rotationAngle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(transform.Rotation.W), 0f, 1f));

            if (angularSpeed >= 0.05f || rotationAngle >= 0.1f)
            {
                failures.Add(
                    $"{name}: angularSpeed={angularSpeed:F3} rad/s, " +
                    $"rotationAngle={rotationAngle:F3} rad, angularVelocity={physics.AngularVelocity}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

}
