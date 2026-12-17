namespace GameShared.Networking;

/// <summary>Версия формата сетевого протокола. Меняется при несовместимых изменениях сообщений.</summary>
public static class NetworkProtocol
{
    public const int Version = 1;
}

/// <summary>Первое сообщение клиента после TCP-подключения.</summary>
public sealed record ClientHandshake(int ProtocolVersion, string ContentHash);

/// <summary>Ответ сервера на согласование версии протокола и игрового контента.</summary>
public sealed record ServerHandshakeResponse(
    bool Accepted,
    int ProtocolVersion,
    string ContentHash,
    string Message);
