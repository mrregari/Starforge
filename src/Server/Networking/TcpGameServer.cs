using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GameShared.Networking;

namespace Starforge.Server.Networking;

/// <summary>
/// Первый TCP-слой сервера: принимает подключения и согласует версии протокола и контента.
/// Игровые команды и репликация будут добавлены отдельными этапами.
/// </summary>
public sealed class TcpGameServer(IPAddress address, int port, string contentHash) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TcpListener _listener = new(address, port);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _acceptTask;

    public void Start()
    {
        if (_acceptTask is not null)
            throw new InvalidOperationException("TCP-сервер уже запущен.");

        _listener.Start();
        _acceptTask = AcceptLoopAsync(_shutdown.Token);
        Console.WriteLine($"TCP сервер слушает {_listener.LocalEndpoint}");
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken);
                _ = HandleClientAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                client.NoDelay = true;
                await using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };

                string? line = await reader.ReadLineAsync(timeout.Token);
                if (string.IsNullOrWhiteSpace(line))
                    return;

                ClientHandshake? request = JsonSerializer.Deserialize<ClientHandshake>(line, JsonOptions);
                bool protocolMatches = request?.ProtocolVersion == NetworkProtocol.Version;
                bool contentMatches = string.Equals(request?.ContentHash, contentHash, StringComparison.Ordinal);

                string message = !protocolMatches
                    ? "Несовместимая версия сетевого протокола."
                    : !contentMatches
                        ? "Игровой контент клиента отличается от контента сервера."
                        : "Соединение установлено.";

                var response = new ServerHandshakeResponse(
                    protocolMatches && contentMatches,
                    NetworkProtocol.Version,
                    contentHash,
                    message);

                await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));

                string remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
                if (response.Accepted)
                    Console.WriteLine($"Клиент подключён: {remote}");
                else
                    Console.WriteLine($"Отклонено подключение {remote}: {message}");

                if (!response.Accepted)
                    return;

                // После handshake держим TCP-соединение открытым для следующих этапов протокола.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                while (await reader.ReadLineAsync(serverToken) is not null) { }
            }
            catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
            {
                Console.WriteLine("Подключение закрыто: превышено время ожидания handshake.");
            }
            catch (JsonException)
            {
                Console.WriteLine("Подключение закрыто: некорректное сообщение handshake.");
            }
            catch (IOException) { }
            catch (SocketException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();

        if (_acceptTask is not null)
        {
            try { await _acceptTask; }
            catch (OperationCanceledException) { }
        }

        _shutdown.Dispose();
    }
}
