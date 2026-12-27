using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Networking;
using GameShared.Security;

namespace Starforge.Client.Networking;

/// <summary>TCP-клиент: handshake, очередь исходящих команд и приём авторитетных сообщений сервера.</summary>
public sealed class TcpGameClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TcpClient _client;
    private readonly Stream _transport;
    private readonly BoundedLineReader _reader;
    private readonly StreamWriter _writer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Channel<object> _outgoing = Channel.CreateBounded<object>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly Channel<ServerMessage> _incoming = Channel.CreateBounded<ServerMessage>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    private readonly Task _sendTask;
    private readonly Task _receiveTask;
    private long _nextRequestId;
    private long _nextShipInputSequence;
    private int _disconnectReported;
    private int _disposed;

    private TcpGameClient(TcpClient client, Stream transport, BoundedLineReader reader, StreamWriter writer, Guid playerId)
    {
        _client = client;
        _transport = transport;
        _reader = reader;
        _writer = writer;
        PlayerId = playerId == Guid.Empty
            ? throw new ArgumentException("PlayerId не может быть пустым.", nameof(playerId))
            : playerId;
        var token = _shutdown.Token;
        _sendTask = SendLoopAsync(token);
        _receiveTask = ReceiveLoopAsync(token);
    }

    public Guid PlayerId { get; }

    public static async Task<TcpGameClient> ConnectAsync(
        string host,
        int port,
        string contentHash,
        string? serverCertificateSha256 = null,
        string? playerKeyPath = null,
        string? userName = null,
        string? password = null,
        bool registerAccount = false,
        string? serverAccessPassword = null)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new ArgumentException("Для подключения требуется имя учётной записи.", nameof(userName));
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Для подключения требуется пароль учётной записи.", nameof(password));

        var client = new TcpClient { NoDelay = true };
        BoundedLineReader? reader = null;
        StreamWriter? writer = null;
        SslStream? tlsStream = null;
        Stream? activeTransport = null;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(host, port, timeout.Token);

            bool useServerAccessPassword = !string.IsNullOrEmpty(serverAccessPassword);
            tlsStream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                (_, certificate, _, errors) =>
                {
                    if (certificate is null)
                        return false;

                    // Private servers authenticate independently with OPAQUE.
                    if (useServerAccessPassword)
                        return true;

                    // Public servers must use a normal CA-trusted certificate.
                    if (!string.IsNullOrWhiteSpace(serverCertificateSha256))
                        return CertificatePin.Validate(certificate, serverCertificateSha256, errors);

                    return errors == SslPolicyErrors.None;
                });
            await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            }, timeout.Token);

            Stream stream = tlsStream;

            if (useServerAccessPassword)
            {
                // OPAQUE authenticates both peers without a console fingerprint.
                using var accessReader = new BoundedLineReader(tlsStream);
                using var accessWriter = new StreamWriter(tlsStream, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };

                ServerAccessClientLoginState loginState =
                    ServerAccessPasswordProtocol.StartClientLogin(serverAccessPassword!);
                await accessWriter.WriteLineAsync(JsonSerializer.Serialize(
                    new ClientServerAccessLoginRequest(
                        ServerAccessMessageTypes.LoginRequest,
                        loginState.LoginRequest),
                    JsonOptions));

                string? accessLine = await accessReader.ReadLineAsync(32_768, timeout.Token);
                if (string.IsNullOrWhiteSpace(accessLine))
                    throw new AuthenticationException("Сервер закрыл соединение при проверке пароля доступа.");

                var accessResponse = JsonSerializer.Deserialize<ServerServerAccessLoginResponse>(accessLine, JsonOptions);
                if (accessResponse is null
                    || accessResponse.Type != ServerAccessMessageTypes.LoginResponse
                    || string.IsNullOrWhiteSpace(accessResponse.LoginResponse))
                {
                    var rejected = JsonSerializer.Deserialize<ServerServerAccessLoginResult>(accessLine, JsonOptions);
                    throw new AuthenticationException(
                        rejected?.Message ?? "Сервер не подтвердил режим закрытого доступа.");
                }

                if (!ServerAccessPasswordProtocol.TryFinishClientLogin(
                        loginState,
                        accessResponse.LoginResponse,
                        serverAccessPassword!,
                        out string finishLoginRequest,
                        out byte[] transportKey))
                    throw new AuthenticationException("Неверный пароль доступа к серверу.");

                try
                {
                    await accessWriter.WriteLineAsync(JsonSerializer.Serialize(
                        new ClientServerAccessLoginProof(
                            ServerAccessMessageTypes.LoginProof,
                            finishLoginRequest),
                        JsonOptions));

                    // From this point onward no application message is sent or received
                    // outside the PAKE-derived authenticated transport.
                    activeTransport = new AesGcmRecordStream(
                        tlsStream,
                        transportKey,
                        isServer: false,
                        leaveOpen: false);
                    stream = activeTransport;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(transportKey);
                }
            }
            else
            {
                activeTransport = tlsStream;
            }

            reader = new BoundedLineReader(stream);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            if (useServerAccessPassword)
            {
                string? accessResultLine = await reader.ReadLineAsync(4096, timeout.Token);
                if (string.IsNullOrWhiteSpace(accessResultLine))
                    throw new AuthenticationException("Сервер не завершил проверку пароля доступа.");

                var accessResult = JsonSerializer.Deserialize<ServerServerAccessLoginResult>(
                    accessResultLine,
                    JsonOptions);
                if (accessResult is null
                    || accessResult.Type != ServerAccessMessageTypes.LoginResult
                    || !accessResult.Accepted)
                    throw new AuthenticationException(
                        accessResult?.Message ?? "Сервер отклонил пароль доступа.");
            }

            // Профильный путь загружает только уже существующий ключ: потерянная личность не заменяется автоматически.
            using ECDsa playerKey = string.IsNullOrWhiteSpace(playerKeyPath)
                ? PlayerKeyPairStore.LoadOrCreate()
                : PlayerKeyPairStore.LoadExisting(playerKeyPath);
            byte[] publicKey = playerKey.ExportSubjectPublicKeyInfo();
            var request = new ClientHandshake(
                NetworkProtocol.Version,
                contentHash,
                Convert.ToBase64String(publicKey),
                userName,
                password,
                registerAccount);
            CryptographicOperations.ZeroMemory(publicKey);
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

            string? line = await reader.ReadLineAsync(131_072, timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("Сервер закрыл соединение до challenge аутентификации.");

            using (JsonDocument firstResponse = JsonDocument.Parse(line))
            {
                if (!firstResponse.RootElement.TryGetProperty("type"u8, out JsonElement messageType)
                    || messageType.GetString() != NetworkMessageTypes.AuthenticationChallenge)
                {
                    var rejected = JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                        ?? throw new IOException("Сервер прислал некорректный ответ handshake.");
                    throw new InvalidOperationException($"Сервер отклонил подключение: {rejected.Message}");
                }
            }

            var challenge = JsonSerializer.Deserialize<ServerAuthenticationChallenge>(line, JsonOptions)
                ?? throw new IOException("Сервер прислал некорректный challenge.");
            if (challenge.Type != NetworkMessageTypes.AuthenticationChallenge
                || challenge.ChallengeId == Guid.Empty)
                throw new IOException("Сервер прислал некорректный challenge.");

            byte[] payload = PlayerAuthenticationProtocol.BuildSignedPayload(challenge.ChallengeId, challenge.Nonce);
            byte[] signature;
            try
            {
                signature = playerKey.SignData(
                    payload,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }

            try
            {
                var proof = new ClientAuthenticationProof(
                    NetworkMessageTypes.AuthenticationProof,
                    challenge.ChallengeId,
                    Convert.ToBase64String(signature));
                await writer.WriteLineAsync(JsonSerializer.Serialize(proof, JsonOptions));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(signature);
            }

            line = await reader.ReadLineAsync(4096, timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("Сервер закрыл соединение до завершения аутентификации.");

            var response = JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                ?? throw new IOException("Сервер прислал пустой ответ handshake.");

            if (!response.Accepted)
                throw new InvalidOperationException($"Сервер отклонил подключение: {response.Message}");
            if (response.PlayerId == Guid.Empty)
                throw new IOException("Сервер принял соединение без подтверждённого PlayerId.");

            Console.WriteLine($"Подключено к серверу {host}:{port}: {response.Message} PlayerId={response.PlayerId}");
            return new TcpGameClient(client, activeTransport ?? tlsStream, reader, writer, response.PlayerId);
        }
        catch
        {
            writer?.Dispose();
            reader?.Dispose();
            if (activeTransport is not null && !ReferenceEquals(activeTransport, tlsStream))
                activeTransport.Dispose();
            else
                tlsStream?.Dispose();
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Подключение только к loopback-серверу одиночного сохранения.
    /// Намеренно не выполняет TLS, Steam или парольную авторизацию: этот режим
    /// безопасен только потому, что сервер принимает его исключительно на loopback.
    /// </summary>
    public static async Task<TcpGameClient> ConnectLocalOfflineAsync(
        string host,
        int port,
        string contentHash,
        string playerName)
    {
        if (!IPAddress.TryParse(host, out IPAddress? address) || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Локальный offline-режим разрешён только для loopback IP-адреса.", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(playerName)
            || playerName.Trim().Length is < 2 or > 24
            || playerName.Any(char.IsControl))
            throw new ArgumentException("Имя локального пилота должно содержать 2–24 символа.", nameof(playerName));

        var client = new TcpClient { NoDelay = true };
        BoundedLineReader? reader = null;
        StreamWriter? writer = null;
        NetworkStream? stream = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(address, port, timeout.Token);
            stream = client.GetStream();
            reader = new BoundedLineReader(stream);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            var request = new ClientHandshake(
                NetworkProtocol.Version,
                contentHash,
                PublicKey: string.Empty,
                UserName: string.Empty,
                Password: string.Empty,
                RegisterAccount: false,
                LocalOffline: true,
                DisplayName: playerName.Trim());
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

            string? line = await reader.ReadLineAsync(131_072, timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("Локальный сервер закрыл соединение до ответа handshake.");

            ServerHandshakeResponse response = JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                ?? throw new IOException("Локальный сервер прислал некорректный ответ handshake.");
            if (!response.Accepted)
                throw new InvalidOperationException($"Локальный сервер отклонил подключение: {response.Message}");
            if (response.ProtocolVersion != NetworkProtocol.Version
                || !string.Equals(response.ContentHash, contentHash, StringComparison.Ordinal))
                throw new InvalidOperationException("Версия протокола или игровой контент локального сервера не совпадает.");
            if (response.PlayerId == Guid.Empty)
                throw new IOException("Локальный сервер не назначил внутренний идентификатор сохранения.");

            Console.WriteLine($"Загружено локальное сохранение: {host}:{port}, пилот={playerName.Trim()}.");
            return new TcpGameClient(client, stream, reader, writer, response.PlayerId);
        }
        catch
        {
            writer?.Dispose();
            reader?.Dispose();
            stream?.Dispose();
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Подключение гостя к локальному TCP-туннелю (например, Porthole).
    /// Клиент подключается только к loopback-порту, который туннель открыл на этом устройстве.
    /// Сервер отдельно должен быть запущен хостом с разрешением приглашённых игроков.
    /// </summary>
    public static async Task<TcpGameClient> ConnectLocalGuestAsync(
        string host,
        int port,
        string contentHash,
        string playerName)
    {
        if (!IPAddress.TryParse(host, out IPAddress? address) || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Porthole должен предоставить локальный loopback-адрес.", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(playerName)
            || playerName.Trim().Length is < 2 or > 24
            || playerName.Any(char.IsControl))
            throw new ArgumentException("Имя приглашённого пилота должно содержать 2–24 символа.", nameof(playerName));

        var client = new TcpClient { NoDelay = true };
        BoundedLineReader? reader = null;
        StreamWriter? writer = null;
        NetworkStream? stream = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(address, port, timeout.Token);
            stream = client.GetStream();
            reader = new BoundedLineReader(stream);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            var request = new ClientHandshake(
                NetworkProtocol.Version,
                contentHash,
                PublicKey: string.Empty,
                UserName: string.Empty,
                Password: string.Empty,
                RegisterAccount: false,
                DisplayName: playerName.Trim(),
                LocalGuest: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

            string? line = await reader.ReadLineAsync(131_072, timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("Сервер закрыл Porthole-подключение до ответа handshake.");

            ServerHandshakeResponse response = JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                ?? throw new IOException("Удалённый локальный сервер прислал некорректный ответ handshake.");
            if (!response.Accepted)
                throw new InvalidOperationException($"Хост отклонил приглашение: {response.Message}");
            if (response.ProtocolVersion != NetworkProtocol.Version
                || !string.Equals(response.ContentHash, contentHash, StringComparison.Ordinal))
                throw new InvalidOperationException("Версия протокола или игровой контент хоста не совпадает.");
            if (response.PlayerId == Guid.Empty)
                throw new IOException("Хост не назначил временный идентификатор гостя.");

            Console.WriteLine($"Подключено к приглашённой игре через локальный туннель {host}:{port}, пилот={playerName.Trim()}.");
            return new TcpGameClient(client, stream, reader, writer, response.PlayerId);
        }
        catch
        {
            writer?.Dispose();
            reader?.Dispose();
            stream?.Dispose();
            client.Dispose();
            throw;
        }
    }

    public bool SendPlace(Vector3 origin, Vector3 direction, ushort blockId) =>
        TrySend(NetworkMessageTypes.PlaceBlock, origin, direction, blockId);

    public bool SendRemove(Vector3 origin, Vector3 direction) =>
        TrySend(NetworkMessageTypes.RemoveBlock, origin, direction, 0);

    /// <summary>Отправляет серверу атомарное изменение нескольких ячеек.</summary>
    public bool SendBatchEdits(IReadOnlyList<BlockEdit> edits) =>
        SendBatchEdits(edits, out _);

    public bool SendBatchEdits(IReadOnlyList<BlockEdit> edits, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested
            || edits is null
            || edits.Count == 0
            || edits.Count > 256)
            return false;

        bool remove = edits[0].BlockId == 0;
        if (edits.Any(edit => (edit.BlockId == 0) != remove))
            return false;

        long candidateRequestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            candidateRequestId,
            edits.ToArray());
        if (!message.IsValid || !_outgoing.Writer.TryWrite(message))
            return false;

        requestId = candidateRequestId;
        return true;
    }

    /// <summary>Отправляет серверу атомарную замену типа смешанной группы блоков.</summary>
    public bool SendReplaceBlockTypes(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        ushort replacementBlockId,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested
            || legacyCells is null
            || spatialInstanceIds is null
            || legacyCells.Count + spatialInstanceIds.Count is < 1 or > BlockStructure.MaximumBatchPlacementCount)
            return false;

        long candidateRequestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes,
            candidateRequestId,
            legacyCells.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            spatialInstanceIds.ToArray(),
            replacementBlockId);
        if (!command.IsValid || !_outgoing.Writer.TryWrite(command))
            return false;

        requestId = candidateRequestId;
        return true;
    }

    /// <summary>Отправляет серверу зеркало смешанной legacy/OBB-группы в ship-local плоскости.</summary>
    public bool SendMirrorBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        Vector3 planeNormal,
        float planeOffset,
        out long requestId)
    {
        requestId = 0;
        float normalLengthSquared = planeNormal.LengthSquared();
        if (_shutdown.IsCancellationRequested
            || legacyCells is null
            || spatialInstanceIds is null
            || legacyCells.Count + spatialInstanceIds.Count is < 1 or > BlockStructure.MaximumBatchPlacementCount
            || !float.IsFinite(planeNormal.X)
            || !float.IsFinite(planeNormal.Y)
            || !float.IsFinite(planeNormal.Z)
            || !float.IsFinite(normalLengthSquared)
            || normalLengthSquared < 1e-12f
            || !float.IsFinite(planeOffset)
            || MathF.Abs(planeOffset) > 1_000_000f)
            return false;

        long candidateRequestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            candidateRequestId,
            legacyCells.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            spatialInstanceIds.ToArray(),
            planeNormal.X,
            planeNormal.Y,
            planeNormal.Z,
            planeOffset);
        if (!command.IsValid || !_outgoing.Writer.TryWrite(command))
            return false;

        requestId = candidateRequestId;
        return true;
    }

    /// <summary>Запрашивает атомарный перенос группы и возвращает ID запроса для локальной синхронизации.</summary>
    public bool SendMoveBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        int deltaX,
        int deltaY,
        int deltaZ,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || sources is null || sources.Count == 0 || sources.Count > 256)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBlockMoveCommand(
            NetworkMessageTypes.MoveBlocks,
            requestId,
            sources.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            deltaX, deltaY, deltaZ);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    public bool SendMoveBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        int deltaX,
        int deltaY,
        int deltaZ) =>
        SendMoveBlocks(sources, deltaX, deltaY, deltaZ, out _);

    /// <summary>Отправляет одну серверную транзакцию для смешанной legacy/OBB-группы.</summary>
    public bool SendMoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        int deltaX,
        int deltaY,
        int deltaZ)
    {
        if (_shutdown.IsCancellationRequested || legacySources is null || spatialInstanceIds is null
            || legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        long requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientMixedBlockMoveCommand(
            NetworkMessageTypes.MoveMixedBlocks,
            requestId,
            legacySources.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            spatialInstanceIds.ToArray(),
            deltaX,
            deltaY,
            deltaZ);
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>Отправляет одну серверную транзакцию quarter-turn поворота смешанной группы.</summary>
    public bool SendRotateMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacySources,
        IReadOnlyList<long> spatialInstanceIds,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns)
    {
        if (_shutdown.IsCancellationRequested || legacySources is null || spatialInstanceIds is null
            || legacySources.Count == 0 || spatialInstanceIds.Count == 0
            || legacySources.Count + spatialInstanceIds.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        long requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientMixedBlockRotateCommand(
            NetworkMessageTypes.RotateMixedBlocks,
            requestId,
            legacySources.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            spatialInstanceIds.ToArray(),
            new BlockCell(pivot.X, pivot.Y, pivot.Z),
            axis,
            quarterTurns);
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>Отправляет атомарный поворот группы и возвращает ID для локальной синхронизации.</summary>
    public bool SendRotateBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || sources is null || sources.Count == 0 || sources.Count > 256)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBlockRotateCommand(
            NetworkMessageTypes.RotateBlocks,
            requestId,
            sources.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            new BlockCell(pivot.X, pivot.Y, pivot.Z),
            axis,
            quarterTurns);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    public bool SendRotateBlocks(
        IReadOnlyList<(int X, int Y, int Z)> sources,
        (int X, int Y, int Z) pivot,
        BlockRotationAxis axis,
        int quarterTurns) =>
        SendRotateBlocks(sources, pivot, axis, quarterTurns, out _);

    /// <summary>Назначает выбранные установленные модули оружия в одну группу 1–9.</summary>
    public bool SendSetWeaponGroup(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        int group,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested
            || legacyCells is null
            || spatialInstanceIds is null
            || legacyCells.Count + spatialInstanceIds.Count is < 1 or > BlockStructure.MaximumBatchPlacementCount
            || group is < 1 or > 9)
        {
            return false;
        }

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientWeaponGroupAssignmentCommand(
            NetworkMessageTypes.SetWeaponGroup,
            requestId,
            legacyCells.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).Distinct().ToArray(),
            spatialInstanceIds.Distinct().ToArray(),
            group);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }


    /// <summary>Запрашивает атомарное размещение freeform-блоков в личной верфи.</summary>
    public bool SendPlaceSpatialBlocks(IReadOnlyList<SpatialBlockPlacement> placements)
    {
        if (_shutdown.IsCancellationRequested
            || placements is null
            || placements.Count == 0
            || placements.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        var command = new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            Interlocked.Increment(ref _nextRequestId),
            placements.Select(SpatialBlockPlacementData.From).ToArray());
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>Отправляет одну серверную транзакцию вставки смешанной legacy/OBB-группы.</summary>
    public bool SendPlaceMixedBlocks(
        IReadOnlyList<BlockEdit> legacyEdits,
        IReadOnlyList<SpatialBlockPlacement> spatialPlacements)
    {
        if (_shutdown.IsCancellationRequested || legacyEdits is null || spatialPlacements is null
            || legacyEdits.Count == 0 || spatialPlacements.Count == 0
            || legacyEdits.Count + spatialPlacements.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        var command = new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            Interlocked.Increment(ref _nextRequestId),
            legacyEdits.ToArray(),
            spatialPlacements.Select(SpatialBlockPlacementData.From).ToArray());
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>Отправляет запрос на изменение размера одного свободного экземпляра.</summary>
    public bool SendResizeSpatialBlock(
        long instanceId,
        Vector3 dimensions,
        SpatialBlockFace face)
    {
        if (_shutdown.IsCancellationRequested || !Enum.IsDefined(face))
            return false;

        var command = new ClientSpatialBlockResizeCommand(
            NetworkMessageTypes.ResizeSpatialBlock,
            Interlocked.Increment(ref _nextRequestId),
            instanceId,
            face,
            dimensions.X,
            dimensions.Y,
            dimensions.Z);
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>Отправляет атомарное удаление выделенных свободных spatial-блоков.</summary>
    public bool SendRemoveSpatialBlocks(IReadOnlyList<long> instanceIds) =>
        SendRemoveSpatialBlocks(instanceIds, out _);

    public bool SendRemoveSpatialBlocks(IReadOnlyList<long> instanceIds, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || instanceIds is null || instanceIds.Count == 0
            || instanceIds.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        long candidateRequestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientSpatialBlockRemoveCommand(
            NetworkMessageTypes.RemoveSpatialBlocks,
            candidateRequestId,
            instanceIds.ToArray());
        if (!command.IsValid || !_outgoing.Writer.TryWrite(command))
            return false;

        requestId = candidateRequestId;
        return true;
    }

    /// <summary>Отправляет атомарное удаление смешанной группы legacy-ячеек и OBB-блоков.</summary>
    public bool SendRemoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds) =>
        SendRemoveMixedBlocks(legacyCells, spatialInstanceIds, out _);

    public bool SendRemoveMixedBlocks(
        IReadOnlyList<(int X, int Y, int Z)> legacyCells,
        IReadOnlyList<long> spatialInstanceIds,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || legacyCells is null || spatialInstanceIds is null
            || legacyCells.Count + spatialInstanceIds.Count is <= 0 or > BlockStructure.MaximumBatchPlacementCount)
            return false;

        long candidateRequestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientMixedBlockRemoveCommand(
            NetworkMessageTypes.RemoveMixedBlocks,
            candidateRequestId,
            legacyCells.Select(cell => new BlockCell(cell.X, cell.Y, cell.Z)).ToArray(),
            spatialInstanceIds.ToArray());
        if (!command.IsValid || !_outgoing.Writer.TryWrite(command))
            return false;

        requestId = candidateRequestId;
        return true;
    }

    /// <summary>Отправляет серверу перенос выбранной группы свободных OBB-блоков.</summary>
    public bool SendMoveSpatialBlocks(IReadOnlyList<long> instanceIds, Vector3 offset) =>
        SendSpatialTransform(
            instanceIds, SpatialBlockTransformKind.Move, offset, BlockRotationAxis.Z, 1);

    /// <summary>Отправляет серверу поворот выбранной группы свободных OBB-блоков.</summary>
    public bool SendRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, int quarterTurns) =>
        SendSpatialTransform(instanceIds, SpatialBlockTransformKind.Rotate, pivot, axis, quarterTurns);

    /// <summary>Отправляет серверу произвольный угол поворота OBB-группы в радианах.</summary>
    public bool SendRotateSpatialBlocks(
        IReadOnlyList<long> instanceIds, Vector3 pivot, BlockRotationAxis axis, float angleRadians) =>
        SendSpatialTransform(instanceIds, SpatialBlockTransformKind.Rotate, pivot, axis, 0, angleRadians);

    private bool SendSpatialTransform(
        IReadOnlyList<long> instanceIds,
        SpatialBlockTransformKind operation,
        Vector3 vector,
        BlockRotationAxis axis,
        int quarterTurns,
        float angleRadians = 0f)
    {
        if (_shutdown.IsCancellationRequested || instanceIds is null
            || instanceIds.Count == 0
            || instanceIds.Count > BlockStructure.MaximumBatchPlacementCount)
            return false;

        var command = new ClientSpatialBlockTransformCommand(
            NetworkMessageTypes.TransformSpatialBlocks,
            Interlocked.Increment(ref _nextRequestId),
            instanceIds.ToArray(),
            operation,
            vector.X,
            vector.Y,
            vector.Z,
            axis,
            quarterTurns,
            angleRadians);
        return command.IsValid && _outgoing.Writer.TryWrite(command);
    }

    /// <summary>
    /// Начинает передачу blueprint порциями. RequestId известен сразу, а Task завершается после
    /// помещения всех сообщений в упорядоченную исходящую очередь.
    /// </summary>
    public (long RequestId, Task<bool> SendTask) QueueBlueprintImportPreview(
        ShipBlueprintDocument document,
        long expectedRevision)
    {
        if (_shutdown.IsCancellationRequested || expectedRevision < 0 || document is null)
            return (0, Task.FromResult(false));

        byte[] payload;
        try
        {
            payload = ShipBlueprintService.Serialize(document);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
        {
            return (0, Task.FromResult(false));
        }

        if (payload.Length is <= 0 or > ShipBlueprintService.MaximumDocumentBytes)
            return (0, Task.FromResult(false));

        long requestId = Interlocked.Increment(ref _nextRequestId);
        int chunkCount = (payload.Length + ClientBlueprintImportBegin.ChunkBytes - 1)
            / ClientBlueprintImportBegin.ChunkBytes;
        var begin = new ClientBlueprintImportBegin(
            NetworkMessageTypes.BlueprintImportBegin,
            requestId,
            expectedRevision,
            payload.Length,
            chunkCount,
            Convert.ToHexString(SHA256.HashData(payload)));
        if (!begin.IsValid)
            return (0, Task.FromResult(false));

        return (requestId, SendBlueprintImportPayloadAsync(begin, payload, _shutdown.Token));
    }

    private async Task<bool> SendBlueprintImportPayloadAsync(
        ClientBlueprintImportBegin begin,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await _outgoing.Writer.WriteAsync(begin, cancellationToken);
            for (int index = 0; index < begin.ChunkCount; index++)
            {
                int offset = index * ClientBlueprintImportBegin.ChunkBytes;
                int length = Math.Min(ClientBlueprintImportBegin.ChunkBytes, payload.Length - offset);
                byte[] chunkData = payload.AsSpan(offset, length).ToArray();
                var chunk = new ClientBlueprintImportChunk(
                    NetworkMessageTypes.BlueprintImportChunk,
                    begin.RequestId,
                    index,
                    chunkData);
                await _outgoing.Writer.WriteAsync(chunk, cancellationToken);
            }

            return true;
        }
        catch (Exception exception) when (
            exception is OperationCanceledException
                or ChannelClosedException
                or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    /// <summary>Подтверждает одноразовый серверный предпросмотр чертежа.</summary>
    public bool SendBlueprintImportCommit(Guid token, long expectedRevision, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || token == Guid.Empty || expectedRevision < 0)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBlueprintImportCommit(
            NetworkMessageTypes.BlueprintImportCommit,
            requestId,
            token,
            expectedRevision);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Отменяет ещё загружаемый blueprint либо подтверждённый сервером предпросмотр.</summary>
    public bool SendBlueprintImportCancel(
        long uploadRequestId,
        Guid? token,
        out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || uploadRequestId < 0
            || (uploadRequestId == 0 && token is null)
            || token == Guid.Empty)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBlueprintImportCancel(
            NetworkMessageTypes.BlueprintImportCancel,
            requestId,
            uploadRequestId,
            token);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Запрашивает отмену или повтор последней серверно-подтверждённой строительной операции.</summary>
    public bool SendBuilderHistory(bool redo) => SendBuilderHistory(redo, out _);

    public bool SendBuilderHistory(bool redo, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientBuilderHistoryCommand(
            redo ? NetworkMessageTypes.RedoBuilderEdit : NetworkMessageTypes.UndoBuilderEdit,
            requestId);
        if (command.IsValid && _outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Переключает серверную сессию в отдельное игровое или строительное пространство.</summary>
    public bool SendModeChange(ClientGameMode mode)
    {
        if (_shutdown.IsCancellationRequested || !Enum.IsDefined(mode))
            return false;

        return _outgoing.Writer.TryWrite(new ClientModeChange(NetworkMessageTypes.ChangeMode, mode));
    }

    /// <summary>Запрашивает серверный переход в соседний сектор.</summary>
    public bool SendSectorTransition(int targetX, int targetY, int targetZ)
    {
        if (_shutdown.IsCancellationRequested)
            return false;

        var message = new ClientSectorTransition(
            NetworkMessageTypes.ChangeSector,
            Interlocked.Increment(ref _nextRequestId),
            targetX,
            targetY,
            targetZ);
        return message.IsValid && _outgoing.Writer.TryWrite(message);
    }

    /// <summary>Отправляет developer-команду; право выполнения независимо проверяется сервером.</summary>
    public bool SendDeveloperCommand(string command) =>
        SendDeveloperCommand(command, out _);

    /// <summary>Отправляет developer-команду и возвращает RequestId для сопоставления ответа.</summary>
    public bool SendDeveloperCommand(string command, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(command))
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            requestId,
            command);
        if (message.IsValid && _outgoing.Writer.TryWrite(message))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Отправляет текст в секторный чат и возвращает идентификатор запроса.</summary>
    public bool SendChatMessage(string text, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(text))
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientChatMessage(
            NetworkMessageTypes.ChatMessage,
            requestId,
            text.Trim());
        if (message.IsValid && _outgoing.Writer.TryWrite(message))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Запрашивает добычу астероида; количество руды клиент передать не может.</summary>
    public bool SendMineAsteroid(long asteroidEntityId, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || asteroidEntityId <= 0)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            requestId,
            asteroidEntityId);
        if (message.IsValid && _outgoing.Writer.TryWrite(message))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Запрашивает доставку всего груза на станцию; количество подтверждает только сервер.</summary>
    public bool SendCargoToStation(long stationEntityId, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || stationEntityId <= 0)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            requestId,
            stationEntityId);
        if (message.IsValid && _outgoing.Writer.TryWrite(message))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Запрашивает ремонт текущего корабля на станции; здоровье и стоимость рассчитывает сервер.</summary>
    public bool SendRepairShipAtStation(long stationEntityId, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || stationEntityId <= 0)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var message = new ClientStationShipRepairCommand(
            NetworkMessageTypes.RepairShipAtStation,
            requestId,
            stationEntityId);
        if (message.IsValid && _outgoing.Writer.TryWrite(message))
            return true;

        requestId = 0;
        return false;
    }

    /// <summary>Отправляет луч выстрела из выбранной группы; сервер выбирает конкретное готовое орудие.</summary>
    public bool SendDamage(Vector3 origin, Vector3 direction) =>
        SendDamage(origin, direction, weaponGroup: 1);

    public bool SendDamage(Vector3 origin, Vector3 direction, int weaponGroup) =>
        TrySend(NetworkMessageTypes.DamageBlock, origin, direction, 0, out _, weaponGroup);

    /// <summary>Отправляет выстрел и возвращает RequestId для сопоставления ответа сервера с HUD.</summary>
    public bool SendDamage(Vector3 origin, Vector3 direction, out long requestId) =>
        SendDamage(origin, direction, weaponGroup: 1, out requestId);

    public bool SendDamage(Vector3 origin, Vector3 direction, int weaponGroup, out long requestId) =>
        TrySend(NetworkMessageTypes.DamageBlock, origin, direction, 0, out requestId, weaponGroup);

    /// <summary>Отправляет серверу новое состояние органов управления кораблём.</summary>
    public bool SendShipInput(ShipControlState input)
    {
        if (_shutdown.IsCancellationRequested || !input.IsValid)
            return false;

        var message = new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            Interlocked.Increment(ref _nextShipInputSequence),
            input);
        return _outgoing.Writer.TryWrite(message);
    }

    /// <summary>Запрашивает полный снимок видимого корабля после пропуска или рассинхронизации геометрической дельты.</summary>
    public bool SendRemoteShipSnapshotRequest(long entityId, long knownGeometryRevision, out long requestId)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested || entityId <= 0 || knownGeometryRevision < 0)
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var request = new ClientRemoteShipSnapshotRequest(
            NetworkMessageTypes.RequestRemoteShipSnapshot,
            requestId,
            entityId,
            knownGeometryRevision);
        if (request.IsValid && _outgoing.Writer.TryWrite(request))
            return true;

        requestId = 0;
        return false;
    }

    public bool TryDequeueMessage(out ServerMessage message) =>
        _incoming.Reader.TryRead(out message!);

    private bool TrySend(string type, Vector3 origin, Vector3 direction, ushort blockId) =>
        TrySend(type, origin, direction, blockId, out _);

    private bool TrySend(
        string type,
        Vector3 origin,
        Vector3 direction,
        ushort blockId,
        out long requestId,
        int weaponGroup = 1)
    {
        requestId = 0;
        if (_shutdown.IsCancellationRequested
            || !IsFinite(origin)
            || !IsFinite(direction)
            || direction.LengthSquared() < 1e-8f
            || (type == NetworkMessageTypes.DamageBlock && weaponGroup is < 1 or > 9))
            return false;

        requestId = Interlocked.Increment(ref _nextRequestId);
        var command = new ClientCommand(
            type,
            requestId,
            origin.X, origin.Y, origin.Z,
            direction.X, direction.Y, direction.Z,
            blockId,
            weaponGroup);
        if (_outgoing.Writer.TryWrite(command))
            return true;

        requestId = 0;
        return false;
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (object message in _outgoing.Reader.ReadAllAsync(cancellationToken))
            {
                string json = JsonSerializer.Serialize(message, message.GetType(), JsonOptions);
                await _writer.WriteLineAsync(json.AsMemory(), cancellationToken);
                await _writer.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            ReportDisconnected($"Ошибка отправки: {exception.Message}");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await _reader.ReadLineAsync(1_048_576, cancellationToken);
                if (line is null)
                {
                    ReportDisconnected("Сервер закрыл соединение.");
                    return;
                }

                if (line.Length > 1_048_576)
                {
                    ReportDisconnected("Сервер прислал слишком большое сообщение.");
                    return;
                }

                var message = JsonSerializer.Deserialize<ServerMessage>(line, JsonOptions);
                if (message is null)
                {
                    ReportDisconnected("Сервер прислал пустое сетевое сообщение.");
                    return;
                }

                if (!_incoming.Writer.TryWrite(message))
                {
                    ReportDisconnected("Клиент не успевает обрабатывать сетевые сообщения; соединение закрыто.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (JsonException exception)
        {
            ReportDisconnected($"Некорректное сообщение сервера: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidDataException or TimeoutException)
        {
            ReportDisconnected($"Соединение потеряно: {exception.Message}");
        }
    }

    private void ReportDisconnected(string message)
    {
        if (Interlocked.Exchange(ref _disconnectReported, 1) != 0)
            return;

        var disconnected = new ServerMessage(NetworkMessageTypes.ConnectionClosed, Message: message);
        if (!_incoming.Writer.TryWrite(disconnected))
        {
            // Preserve the terminal notification even when the receive queue is full.
            _incoming.Reader.TryRead(out _);
            _incoming.Writer.TryWrite(disconnected);
        }
        _incoming.Writer.TryComplete();
        _outgoing.Writer.TryComplete();
        _shutdown.Cancel();
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _outgoing.Writer.TryComplete();
        _shutdown.Cancel();
        _writer.Dispose();
        _reader.Dispose();
        _transport.Dispose();
        _client.Dispose();
    }
}
