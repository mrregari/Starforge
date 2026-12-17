namespace GameShared.Networking;

/// <summary>Версия формата сетевого протокола. Меняется при несовместимых изменениях сообщений.</summary>
public static class NetworkProtocol
{
    public const int Version = 5;
}

public static class NetworkMessageTypes
{
    public const string PlaceBlock = "placeBlock";
    public const string RemoveBlock = "removeBlock";
    public const string WorldSnapshot = "worldSnapshot";
    public const string WorldDelta = "worldDelta";
    public const string CommandResult = "commandResult";
    public const string ConnectionClosed = "connectionClosed";
    public const string EntitySnapshot = "entitySnapshot";
    public const string EntityDelta = "entityDelta";
    public const string ShipInput = "shipInput";
}

/// <summary>Первое сообщение клиента после TCP-подключения.</summary>
public sealed record ClientHandshake(int ProtocolVersion, string ContentHash);

/// <summary>Ответ сервера на согласование версии протокола и игрового контента.</summary>
public sealed record ServerHandshakeResponse(
    bool Accepted,
    int ProtocolVersion,
    string ContentHash,
    string Message);

/// <summary>Команда изменения мира. Сервер самостоятельно проверяет луч и применяет правила стройки.</summary>
public sealed record ClientCommand(
    string Type,
    long RequestId,
    float OriginX,
    float OriginY,
    float OriginZ,
    float DirectionX,
    float DirectionY,
    float DirectionZ,
    ushort BlockId);

/// <summary>Состояние одной занятой ячейки в снимке авторитетного мира.</summary>
public readonly record struct BlockState(int X, int Y, int Z, ushort BlockId, ushort Health);

/// <summary>Сообщение сервера. Снимки имеют возрастающий Revision, чтобы клиент игнорировал устаревшие данные.</summary>
public sealed record ServerMessage(
    string Type,
    long RequestId = 0,
    bool Accepted = true,
    string Message = "",
    long Revision = 0,
    BlockState[]? Blocks = null,
    long EntityRevision = 0,
    EntityTransformState[]? Entities = null,
    long[]? RemovedEntityIds = null);
