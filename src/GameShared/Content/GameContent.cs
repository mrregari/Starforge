using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using GameShared.Systems;
using GameShared.Physics;

namespace GameShared.Content;

/// <summary>Загруженный набор игрового контента, общий для клиента и сервера.</summary>
public sealed class GameContent(
    PrototypeManager prototypes,
    BlockRegistry blocks,
    ComponentFactoryRegistry componentFactories,
    string hash)
{
    public PrototypeManager Prototypes { get; } = prototypes;
    public BlockRegistry Blocks { get; } = blocks;
    public EntityFactory Entities { get; } = new(prototypes, componentFactories);
    public string Hash { get; } = hash;

    /// <summary>Создаёт независимый менеджер сущностей для отдельного игрового мира.</summary>
    public EntityManager CreateEntityManager() => new(Entities);

    /// <summary>Создаёт набор базовых систем симуляции в правильном порядке.</summary>
    public EntitySystemRunner CreateSystemRunner(bool enableDebugArenaCollision = false)
    {
        var runner = new EntitySystemRunner();
        var physicsStep = new PhysicsStepContext();
        runner.Add(new ShipControlSystem());
        runner.Add(new KinematicMovementSystem(physicsStep));
        if (enableDebugArenaCollision)
            runner.Add(new StaticBoxCollisionSystem());

        // Динамические корабельные контакты работают во всех игровых секторах,
        // а статический тестовый полигон остаётся особенностью Home Sector.
        runner.Add(new DynamicShipCollisionSystem(physicsStep));
        return runner;
    }
}
