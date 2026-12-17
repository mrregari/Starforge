using Engine.Prototypes;
using Engine.Structures;

namespace GameShared.Content;

/// <summary>Загруженный набор игрового контента, общий для клиента и сервера.</summary>
public sealed class GameContent(
    PrototypeManager prototypes,
    BlockRegistry blocks,
    string hash)
{
    public PrototypeManager Prototypes { get; } = prototypes;
    public BlockRegistry Blocks { get; } = blocks;
    public string Hash { get; } = hash;
}
