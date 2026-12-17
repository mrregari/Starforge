using Engine.Prototypes;
using Engine.Structures;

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
}
