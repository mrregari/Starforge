using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Engine.Structures;
using GameShared.Networking;
using GameShared.Systems;

namespace Starforge.Server.Networking;

/// <summary>Авторитетный TCP-сервер: проверяет игровые команды и рассылает снимки корабля.</summary>
public sealed class TcpGameServer(
    IPAddress address,
    int port,
    string contentHash,
    BlockStructure world) : IAsyncDisposable
{
    private const float BuildReach = 20f;
    private const int MaxIncomingLineLength = 16_384;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TcpListener _listener = new(address, port);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _worldLock = new(1, 1);
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();
    private readonly ConcurrentDictionary<long, Task> _clientTasks = new();
    private long _nextClientId;
    private long _worldRevision;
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
                long clientId = Interlocked.Increment(ref _nextClientId);
                Task task = HandleClientAsync(client, clientId, cancellationToken);
                _clientTasks[clientId] = task;
                // Обработчик может завершиться до регистрации задачи, если клиент закрыл сокет сразу.
                if (task.IsCompleted)
                    _clientTasks.TryRemove(clientId, out _);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task HandleClientAsync(TcpClient client, long clientId, CancellationToken serverToken)
    {
        StreamReader? reader = null;
        StreamWriter? writer = null;
        ClientConnection? connection = null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            string? line = await reader.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line) || line.Length > MaxIncomingLineLength)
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
            if (!response.Accepted)
            {
                Console.WriteLine($"Отклонено подключение {remote}: {message}");
                return;
            }

            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            connection = new ClientConnection(client, reader, writer);

            // Снимок отправляется до регистрации клиента. Пока держим блокировку мира,
            // другой клиент не сможет изменить мир между снимком и регистрацией.
            await _worldLock.WaitAsync(serverToken);
            try
            {
                await connection.SendAsync(CreateWorldSnapshot(), serverToken);
                _clients[clientId] = connection;
            }
            finally
            {
                _worldLock.Release();
            }

            Console.WriteLine($"Клиент подключён: {remote} (id {clientId})");

            while (true)
            {
                line = await reader.ReadLineAsync(serverToken);
                if (line is null)
                    break;

                if (line.Length > MaxIncomingLineLength)
                {
                    Console.WriteLine($"Клиент {clientId} отключён: слишком длинная команда.");
                    break;
                }

                ClientCommand? command = JsonSerializer.Deserialize<ClientCommand>(line, JsonOptions);
                if (command is null)
                    break;

                await ProcessCommandAsync(connection, command, serverToken);
            }
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
        {
            Console.WriteLine("Подключение закрыто: превышено время ожидания handshake.");
        }
        catch (JsonException)
        {
            Console.WriteLine($"Клиент {clientId} отключён: некорректный JSON.");
        }
        catch (Exception exception) when (
            exception is IOException or SocketException or ObjectDisposedException)
        {
            // Разрыв TCP-соединения — штатная ситуация.
        }
        catch (OperationCanceledException) when (serverToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.WriteLine($"Ошибка клиента {clientId}: {exception}");
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            if (connection is not null)
                connection.Dispose();
            else
            {
                writer?.Dispose();
                reader?.Dispose();
                client.Dispose();
            }

            _clientTasks.TryRemove(clientId, out _);
            Console.WriteLine($"Клиент отключён: {clientId}");
        }
    }

    private async Task ProcessCommandAsync(
        ClientConnection sender,
        ClientCommand command,
        CancellationToken cancellationToken)
    {
        ServerMessage result;
        ServerMessage? snapshot = null;

        await _worldLock.WaitAsync(cancellationToken);
        try
        {
            bool accepted = TryExecuteCommand(command, out string message);
            if (accepted)
            {
                _worldRevision++;
                snapshot = CreateWorldSnapshot();
            }

            result = new ServerMessage(
                NetworkMessageTypes.CommandResult,
                command.RequestId,
                accepted,
                message,
                _worldRevision);
        }
        finally
        {
            _worldLock.Release();
        }

        try
        {
            await sender.SendAsync(result, cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or SocketException or ObjectDisposedException)
        {
            // Команда уже могла изменить мир. Отключение отправителя не должно отменять репликацию остальным.
        }

        if (snapshot is not null)
            await BroadcastSnapshotAsync(snapshot, cancellationToken);
    }

    private bool TryExecuteCommand(ClientCommand command, out string message)
    {
        message = "Неизвестный тип команды.";
        if (command.RequestId <= 0)
        {
            message = "Некорректный идентификатор команды.";
            return false;
        }

        var origin = new Vector3(command.OriginX, command.OriginY, command.OriginZ);
        var direction = new Vector3(command.DirectionX, command.DirectionY, command.DirectionZ);
        float directionLength = direction.LengthSquared();

        if (!IsFinite(origin)
            || !IsFinite(direction)
            || !float.IsFinite(directionLength)
            || origin.LengthSquared() > 100_000_000f
            || directionLength < 1e-8f
            || directionLength > 1_000_000f)
        {
            message = "Команда содержит некорректный луч.";
            return false;
        }

        if (command.Type == NetworkMessageTypes.PlaceBlock)
        {
            var definition = world.Registry.Find(command.BlockId);
            if (definition is null || !definition.Buildable)
            {
                message = "Сервер отклонил установку: этот тип блока нельзя строить.";
                return false;
            }

            if (!BlockConnectivitySystem.TryPlace(
                world, origin, direction, BuildReach, command.BlockId, out _))
            {
                message = "Сервер отклонил установку: нет подходящей свободной ячейки в пределах досягаемости или блок не соединён с ядром.";
                return false;
            }

            message = "Блок установлен сервером.";
            return true;
        }

        if (command.Type == NetworkMessageTypes.RemoveBlock)
        {
            if (!BlockConnectivitySystem.TryRemove(world, origin, direction, BuildReach, out _))
            {
                message = "Сервер отклонил удаление: под прицелом нет доступного блока.";
                return false;
            }

            message = "Блок удалён сервером.";
            return true;
        }

        return false;
    }

    private ServerMessage CreateWorldSnapshot()
    {
        var blocks = new List<BlockState>(world.Stats.BlockCount);
        for (int z = 0; z < world.Grid.SizeZ; z++)
        for (int y = 0; y < world.Grid.SizeY; y++)
        for (int x = 0; x < world.Grid.SizeX; x++)
        {
            var block = world.Grid.GetBlock(x, y, z);
            if (!block.IsAir)
                blocks.Add(new BlockState(x, y, z, block.Id, block.Health));
        }

        return new ServerMessage(
            NetworkMessageTypes.WorldSnapshot,
            Revision: _worldRevision,
            Blocks: blocks.ToArray());
    }

    private async Task BroadcastSnapshotAsync(ServerMessage snapshot, CancellationToken cancellationToken)
    {
        foreach (var pair in _clients.ToArray())
        {
            try
            {
                await pair.Value.SendAsync(snapshot, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or SocketException or ObjectDisposedException)
            {
                if (_clients.TryRemove(pair.Key, out var disconnected))
                    disconnected.Dispose();
            }
        }
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();

        foreach (var connection in _clients.Values)
            connection.Dispose();

        if (_acceptTask is not null)
        {
            try { await _acceptTask; }
            catch (OperationCanceledException) { }
        }

        while (!_clientTasks.IsEmpty)
        {
            var tasks = _clientTasks.Values.ToArray();
            if (tasks.Length == 0)
                break;

            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) { }
        }

        _worldLock.Dispose();
        _shutdown.Dispose();
    }

    private sealed class ClientConnection(
        TcpClient client,
        StreamReader reader,
        StreamWriter writer) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public async Task SendAsync(ServerMessage message, CancellationToken cancellationToken)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(JsonSerializer.Serialize(message, JsonOptions));
                await writer.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            writer.Dispose();
            reader.Dispose();
            client.Dispose();
        }
    }
}
