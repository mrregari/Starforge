using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GameShared.Networking;

namespace Starforge.Client.Networking;

/// <summary>TCP-подключение клиента и согласование версии протокола и игрового контента.</summary>
public sealed class TcpGameClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TcpClient _client;

    private TcpGameClient(TcpClient client) => _client = client;

    public static async Task<TcpGameClient> ConnectAsync(string host, int port, string contentHash)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(host, port, timeout.Token);

            NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            var request = new ClientHandshake(NetworkProtocol.Version, contentHash);
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

            string? line = await reader.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("Сервер закрыл соединение до ответа handshake.");

            var response = JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                ?? throw new IOException("Сервер прислал пустой ответ handshake.");

            if (!response.Accepted)
                throw new InvalidOperationException($"Сервер отклонил подключение: {response.Message}");

            Console.WriteLine($"Подключено к серверу {host}:{port}: {response.Message}");
            return new TcpGameClient(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();
}
