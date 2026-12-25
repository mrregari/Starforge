using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Systems;
using GameShared.World;
using Starforge.Server.World;
using Starforge.Server.Diagnostics;
using Starforge.Server.Security;
using Starforge.Server.Debugging;

namespace Starforge.Server.Networking;

/// <summary>
/// Авторитетный TCP-сервер. ECS-игровое пространство общее для подключённых игроков,
/// а приватная Builder-комната привязана к постоянному PlayerId и сохраняется отдельно.
/// </summary>
public sealed class TcpGameServer(
    IPAddress address,
    int port,
    GameContent content,
    Func<BlockStructure> createSandbox,
    GalaxyRegistry galaxyRegistry,
    PlayerIdentityRegistry identityRegistry,
    PlayerAccountRegistry accountRegistry,
    FileSectorSnapshotStore? snapshotStore = null,
    X509Certificate2? tlsCertificate = null,
    FileBuilderRoomStore? builderRoomStore = null,
    Func<SslStreamCertificateContext>? tlsCertificateContextProvider = null,
    IReadOnlySet<Guid>? developerPlayerIds = null,
    ServerAccessPasswordService? serverAccessPasswordService = null,
    bool allowLocalArenaCollisionToggle = false) : IAsyncDisposable
{
    private const float BuildReach = 20f;
    private const float WeaponRange = 100f;
    private const float WeaponDamage = 10f;
    private const string WeaponPrototype = "block_weapon";
    private const string MiningLaserPrototype = "block_mining_laser";
    // Временная заморозка межсекторного перемещения: разрешён только возврат в Home Sector.
    private const bool SectorTravelEnabled = false;
    private const int MaxIncomingLineLength = 131_072;
    private const int MaximumConcurrentConnections = 256;
    private const int MaximumConcurrentHandshakes = 32;
    private const float EntityReplicationIntervalSeconds = 1f / 20f;
    private const int MaxReplicatedShipBlockCount = 4096;
    private const int MaximumDeveloperSpawnedEntitiesPerSector = 8;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TcpListener _listener = new(address, port);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();
    // Rebuilt only on client activation/disconnect under _simulationLock.
    // The 60 Hz simulation loop can reuse this stable snapshot without allocating an array each tick.
    private ClientConnection[] _connectionSnapshot = [];
    private readonly ConcurrentDictionary<long, Task> _clientTasks = new();
    private readonly SemaphoreSlim _connectionSlots = new(MaximumConcurrentConnections, MaximumConcurrentConnections);
    private readonly SemaphoreSlim _handshakeSlots = new(MaximumConcurrentHandshakes, MaximumConcurrentHandshakes);
    private readonly SemaphoreSlim _blueprintUploadSlots = new(8, 8);
    private readonly SemaphoreSlim _serverAccessPasswordSlots = new(4, 4);
    private readonly HashSet<Guid> _onlinePlayerIds = [];
    private readonly FileBuilderRoomStore? _builderRoomStore = builderRoomStore;
    private readonly bool _allowLocalArenaCollisionToggle = allowLocalArenaCollisionToggle;
    private readonly object _simulationLock = new();
    private readonly GalaxyRegistry _galaxy = galaxyRegistry ?? throw new ArgumentNullException(nameof(galaxyRegistry));
    private readonly PlayerIdentityRegistry _identities = identityRegistry ?? throw new ArgumentNullException(nameof(identityRegistry));
    private readonly PlayerAccountRegistry _accounts = accountRegistry ?? throw new ArgumentNullException(nameof(accountRegistry));
    private readonly HashSet<Guid> _developerPlayerIds = developerPlayerIds is null
        ? new HashSet<Guid>()
        : new HashSet<Guid>(developerPlayerIds);
    private readonly DeveloperCommandRegistry _developerCommands = new();
    private readonly AuthenticationRateLimiter _authenticationRateLimiter = new();
    private SectorRuntimeManager _sectorRuntimes = null!;
    private float _entityReplicationElapsed;
    private long _simulationUpdateCount;
    private long _entityReplicationPassCount;
    private long _entityDeltaMessageCount;
    private long _appliedShipInputCount;
    private long _nextClientId;
    private Task? _acceptTask;
    private Task? _autosaveTask;
    private Task? _builderAutosaveTask;

    /// <summary>Фактический адрес TCP listener после Start(), включая назначенный ОС порт при port=0.</summary>
    public IPEndPoint LocalEndpoint => (IPEndPoint)_listener.LocalEndpoint;
    public GalaxyRegistry Galaxy => _galaxy;
    public int LoadedSectorRuntimeCount => _sectorRuntimes?.LoadedRuntimeCount ?? 0;
    public int ActiveSectorRuntimeCount => _sectorRuntimes?.ActiveRuntimeCount ?? 0;
    public int ConnectedClientCount => _clients.Count;

    /// <summary>Последняя ошибка ECS-симуляции, пойманная серверным tick loop.</summary>
    public Exception? LastSimulationException { get; private set; }
    public long SimulationUpdateCount => Interlocked.Read(ref _simulationUpdateCount);
    public long EntityReplicationPassCount => Interlocked.Read(ref _entityReplicationPassCount);
    public long EntityDeltaMessageCount => Interlocked.Read(ref _entityDeltaMessageCount);
    public long AppliedShipInputCount => Interlocked.Read(ref _appliedShipInputCount);
    public ServerDynamicCollisionMetrics LastDynamicCollisionMetrics { get; private set; }

    public int ConnectedIdentityCount
    {
        get
        {
            lock (_simulationLock)
                return _onlinePlayerIds.Count;
        }
    }

    public void Start()
    {
        if (_acceptTask is not null)
            throw new InvalidOperationException("TCP-сервер уже запущен.");

        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(createSandbox);
        if (!_galaxy.Contains(GalaxyRegistry.HomeSectorId))
            throw new InvalidOperationException("GalaxyRegistry должен содержать домашний сектор.");
        _sectorRuntimes = new SectorRuntimeManager(_galaxy, content, snapshotStore);
        SectorRuntime homeRuntime = _sectorRuntimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        MiningOutpostService.EnsureInitialized(homeRuntime, allowHomeSector: true);
        if (_builderRoomStore is not null)
        {
            _builderAutosaveTask = BuilderAutosaveLoopAsync(_shutdown.Token);
            Console.WriteLine("Загрузка и автосохранение личных Builder-комнат включены (интервал 15 секунд).");
        }
        else
        {
            Console.WriteLine($"ВНИМАНИЕ: {FileBuilderRoomStore.EnvironmentVariableName} не задан; Builder persistence отключён.");
        }

        _listener.Start();
        _acceptTask = AcceptLoopAsync(_shutdown.Token);
        if (_sectorRuntimes.PersistenceEnabled)
        {
            _autosaveTask = AutosaveLoopAsync(_shutdown.Token);
            Console.WriteLine("Загрузка/автосохранение секторов включены (интервал 30 секунд).");
        }
        else
        {
            Console.WriteLine("ВНИМАНИЕ: STARFORGE_WORLD_SAVE_KEY не задан; persistence секторов отключён.");
        }
        Console.WriteLine($"TCP сервер слушает {_listener.LocalEndpoint}");
    }

    private async Task<bool> SaveBuilderRoomAsync(
        ClientConnection connection,
        CancellationToken cancellationToken)
    {
        if (_builderRoomStore is null)
            return true;

        try
        {
            BuilderRoomSnapshot snapshot;
            lock (_simulationLock)
            {
                snapshot = BuilderRoomSnapshotService.Capture(
                    connection.PlayerId,
                    content.Hash,
                    connection.BuilderWorld);
            }

            await _builderRoomStore.SaveAsync(snapshot, cancellationToken);
            return true;
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"Ошибка сохранения Builder игрока {connection.PlayerId}: {exception}");
            return false;
        }
    }

    private async Task BuilderAutosaveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
                BuilderRoomSnapshot[] snapshots;
                lock (_simulationLock)
                {
                    var captured = new List<BuilderRoomSnapshot>(_clients.Count);
                    foreach (ClientConnection connection in _clients.Values)
                    {
                        try
                        {
                            captured.Add(BuilderRoomSnapshotService.Capture(
                                connection.PlayerId,
                                content.Hash,
                                connection.BuilderWorld));
                        }
                        catch (Exception exception)
                        {
                            Console.WriteLine($"Автосохранение Builder игрока {connection.PlayerId} пропущено: {exception.Message}");
                        }
                    }
                    snapshots = captured.ToArray();
                }

                foreach (BuilderRoomSnapshot snapshot in snapshots)
                {
                    try
                    {
                        await _builderRoomStore!.SaveAsync(snapshot, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine($"Ошибка автосохранения Builder игрока {snapshot.PlayerId}: {exception.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task AutosaveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

                try
                {
                    SectorSnapshot[] snapshots;
                    SectorId[] inactiveAtCapture;
                    lock (_simulationLock)
                    {
                        snapshots = _sectorRuntimes.CaptureSnapshots();
                        inactiveAtCapture = _sectorRuntimes.LoadedRuntimes
                            .Where(runtime => !runtime.IsActive)
                            .Select(runtime => runtime.Id)
                            .ToArray();
                    }

                    await _sectorRuntimes.SaveSnapshotsAsync(snapshots, cancellationToken);
                    lock (_simulationLock)
                    {
                        int unloaded = _sectorRuntimes.UnloadInactive(inactiveAtCapture);
                        if (unloaded > 0)
                            Console.WriteLine($"Автосохранение: сохранено {snapshots.Length} секторов, выгружено {unloaded} неактивных runtime.");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // При ошибке записи runtime остаётся в памяти и не выгружается.
                    Console.WriteLine($"Ошибка автосохранения секторов: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken);
                if (!_connectionSlots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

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
        using var connectionSlot = new SemaphoreLease(_connectionSlots);
        if (!_handshakeSlots.Wait(0))
        {
            client.Dispose();
            return;
        }

        using var handshakeSlot = new SemaphoreLease(_handshakeSlots);
        BoundedLineReader? reader = null;
        StreamWriter? writer = null;
        ClientConnection? connection = null;
        SslStream? tlsStream = null;
        Stream? activeTransport = null;
        Guid reservedPlayerId = Guid.Empty;
        Guid pendingChallengeId = Guid.Empty;
        bool playerIdentityReserved = false;

        try
        {
            string remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
            string remoteAddress = client.Client.RemoteEndPoint is IPEndPoint remoteEndpoint
                ? remoteEndpoint.Address.ToString()
                : remote;
            if (_authenticationRateLimiter.IsRateLimited(remoteAddress))
            {
                Console.WriteLine($"Отклонено подключение {remote}: превышен лимит попыток аутентификации.");
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            SslStreamCertificateContext? certificateContext = tlsCertificateContextProvider?.Invoke();
            X509Certificate2? activeCertificate = certificateContext is null ? tlsCertificate : null;
            if (certificateContext is null && (activeCertificate is null || !activeCertificate.HasPrivateKey))
            {
                Console.WriteLine($"Отклонено подключение {client.Client.RemoteEndPoint}: TLS-сертификат сервера не настроен.");
                return;
            }

            client.NoDelay = true;
            tlsStream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            var authenticationOptions = new SslServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            if (certificateContext is not null)
                authenticationOptions.ServerCertificateContext = certificateContext;
            else
                authenticationOptions.ServerCertificate = activeCertificate;

            await tlsStream.AuthenticateAsServerAsync(authenticationOptions, timeout.Token);
            Stream stream = tlsStream;
            reader = new BoundedLineReader(stream);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            if (serverAccessPasswordService is not null)
            {
                await _serverAccessPasswordSlots.WaitAsync(timeout.Token);
                try
                {
                    string? accessLine = await reader.ReadLineAsync(32_768, timeout.Token);
                    if (string.IsNullOrWhiteSpace(accessLine))
                        throw new CryptographicException("Клиент не начал проверку пароля доступа.");

                    ClientServerAccessLoginRequest? accessRequest =
                        JsonSerializer.Deserialize<ClientServerAccessLoginRequest>(accessLine, JsonOptions);
                    if (accessRequest is null
                        || accessRequest.Type != ServerAccessMessageTypes.LoginRequest
                        || string.IsNullOrWhiteSpace(accessRequest.LoginRequest))
                        throw new CryptographicException("Некорректный запрос пароля доступа к серверу.");

                    if (!serverAccessPasswordService.TryStartServerLogin(
                            accessRequest.LoginRequest,
                            out string serverLoginState,
                            out string loginResponse))
                    {
                        _authenticationRateLimiter.RecordFailure(remoteAddress);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(
                            new ServerServerAccessLoginResult(
                                ServerAccessMessageTypes.LoginResult,
                                false,
                                "Сервер не смог начать проверку пароля доступа."),
                            JsonOptions));
                        return;
                    }

                    await writer.WriteLineAsync(JsonSerializer.Serialize(
                        new ServerServerAccessLoginResponse(
                            ServerAccessMessageTypes.LoginResponse,
                            loginResponse),
                        JsonOptions));

                    accessLine = await reader.ReadLineAsync(32_768, timeout.Token);
                    if (string.IsNullOrWhiteSpace(accessLine))
                        throw new CryptographicException("Клиент не завершил проверку пароля доступа.");

                    ClientServerAccessLoginProof? accessProof =
                        JsonSerializer.Deserialize<ClientServerAccessLoginProof>(accessLine, JsonOptions);
                    if (accessProof is null
                        || accessProof.Type != ServerAccessMessageTypes.LoginProof
                        || string.IsNullOrWhiteSpace(accessProof.FinishLoginRequest))
                        throw new CryptographicException("Некорректное доказательство пароля доступа.");

                    if (!serverAccessPasswordService.TryFinishServerLogin(
                            serverLoginState,
                            accessProof.FinishLoginRequest,
                            out byte[] transportKey))
                    {
                        _authenticationRateLimiter.RecordFailure(remoteAddress);
                        return;
                    }

                    try
                    {
                        // Switch before sending the success result: even the final handshake
                        // acknowledgement is authenticated and encrypted by the PAKE session key.
                        writer.Dispose();
                        reader.Dispose();
                        writer = null;
                        reader = null;

                        activeTransport = new AesGcmRecordStream(
                            tlsStream,
                            transportKey,
                            isServer: true,
                            leaveOpen: false);
                        stream = activeTransport;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(transportKey);
                    }

                    reader = new BoundedLineReader(stream);
                    writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
                    {
                        AutoFlush = true
                    };
                    await writer.WriteLineAsync(JsonSerializer.Serialize(
                        new ServerServerAccessLoginResult(
                            ServerAccessMessageTypes.LoginResult,
                            true,
                            "Пароль доступа подтверждён."),
                        JsonOptions));
                }
                catch (Exception exception) when (
                    exception is CryptographicException or FormatException or ArgumentException
                        or InvalidOperationException or JsonException or AuthenticationException
                    || (exception is OperationCanceledException && !serverToken.IsCancellationRequested))
                {
                    _authenticationRateLimiter.RecordFailure(remoteAddress);
                    throw;
                }
                finally
                {
                    _serverAccessPasswordSlots.Release();
                }
            }
            else
            {
                // With no shared access password the server is public: clients must
                // validate a normal CA-trusted TLS certificate and hostname.
                activeTransport = tlsStream;
            }

            string? line = await reader.ReadLineAsync(MaxIncomingLineLength, timeout.Token);
            if (string.IsNullOrWhiteSpace(line) || line.Length > MaxIncomingLineLength)
                return;

            ClientHandshake? request = JsonSerializer.Deserialize<ClientHandshake>(line, JsonOptions);
            bool protocolMatches = request?.ProtocolVersion == NetworkProtocol.Version;
            bool contentMatches = string.Equals(request?.ContentHash, content.Hash, StringComparison.Ordinal);

            if (!protocolMatches || !contentMatches || string.IsNullOrWhiteSpace(request?.PublicKey))
            {
                string rejection = !protocolMatches
                    ? "Несовместимая версия сетевого протокола."
                    : !contentMatches
                        ? "Игровой контент клиента отличается от контента сервера."
                        : "Клиент не передал публичный ключ.";

                var rejected = new ServerHandshakeResponse(false, NetworkProtocol.Version, content.Hash, rejection);
                await writer.WriteLineAsync(JsonSerializer.Serialize(rejected, JsonOptions));
                Console.WriteLine($"Отклонено подключение {remote}: {rejection}");
                return;
            }

            PlayerIdentity identity;
            string authenticatedUserName = string.Empty;
            try
            {
                if (request.PublicKey.Length > 1024)
                    throw new CryptographicException("Публичный ключ слишком велик.");
                if (string.IsNullOrWhiteSpace(request.UserName) || request.UserName.Length > 64
                    || request.Password is null || request.Password.Length > 512)
                    throw new CryptographicException("Не переданы корректные учётные данные.");

                // В режиме входа проверяем пароль до challenge. Для регистрации пока не
                // резервируем имя или PlayerId: открытый ключ ещё не доказал владение.
                PlayerAccount? account = request.RegisterAccount
                    ? null
                    : _accounts.Authenticate(request.UserName, request.Password)
                        ?? throw new CryptographicException("Неверное имя аккаунта или пароль.");

                byte[] publicKey = Convert.FromBase64String(request.PublicKey);
                try
                {
                    if (publicKey.Length > 512)
                        throw new CryptographicException("Публичный ключ слишком велик.");

                    if (!request.RegisterAccount
                        && _identities.TryGetPlayerId(publicKey, out Guid boundPlayerId)
                        && boundPlayerId != account!.PlayerId)
                    {
                        throw new CryptographicException("Ключ устройства уже привязан к другой учётной записи.");
                    }

                    PlayerAuthenticationChallenge challenge = _identities.BeginChallenge(publicKey);
                    pendingChallengeId = challenge.ChallengeId;
                    var challengeMessage = new ServerAuthenticationChallenge(
                        NetworkMessageTypes.AuthenticationChallenge,
                        challenge.ChallengeId,
                        challenge.Nonce);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(challengeMessage, JsonOptions));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(publicKey);
                }

                line = await reader.ReadLineAsync(4096, timeout.Token);
                if (string.IsNullOrWhiteSpace(line) || line.Length > 4096)
                    throw new CryptographicException("Клиент не прислал корректное доказательство владения ключом.");

                ClientAuthenticationProof? proof = JsonSerializer.Deserialize<ClientAuthenticationProof>(line, JsonOptions);
                if (proof is null
                    || proof.Type != NetworkMessageTypes.AuthenticationProof
                    || proof.ChallengeId == Guid.Empty
                    || string.IsNullOrWhiteSpace(proof.Signature))
                    throw new CryptographicException("Формат доказательства владения ключом некорректен.");

                byte[] signature = Convert.FromBase64String(proof.Signature);
                try
                {
                    if (request.RegisterAccount)
                    {
                        // Фабрика PlayerId вызывается только после проверки подписи, под
                        // блокировкой реестра аккаунтов. Дубликат имени не может привязать
                        // присланный ключ к старой игровой личности.
                        account = _accounts.Register(request.UserName, request.Password, () =>
                        {
                            PlayerIdentity registeredIdentity =
                                _identities.CompleteChallenge(proof.ChallengeId, signature);
                            pendingChallengeId = Guid.Empty;
                            return registeredIdentity.PlayerId;
                        });
                        identity = new PlayerIdentity(account.PlayerId);
                    }
                    else
                    {
                        identity = _identities.CompleteChallenge(
                            proof.ChallengeId,
                            signature,
                            account!.PlayerId);
                        pendingChallengeId = Guid.Empty;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(signature);
                }

                authenticatedUserName = account!.UserName;
            }
            catch (Exception exception) when (
                exception is CryptographicException or FormatException or ArgumentException
                    or InvalidOperationException or JsonException
                || (exception is OperationCanceledException && !serverToken.IsCancellationRequested))
            {
                _authenticationRateLimiter.RecordFailure(remoteAddress);
                string rejection = exception is ArgumentException or InvalidOperationException
                    ? exception.Message
                    : "Аутентификация не пройдена.";
                var rejected = new ServerHandshakeResponse(false, NetworkProtocol.Version, content.Hash, rejection);
                await writer.WriteLineAsync(JsonSerializer.Serialize(rejected, JsonOptions));
                Console.WriteLine($"Отклонена аутентификация {remote}: {exception.Message}");
                return;
            }

            // The expensive TLS and proof-of-possession phase is complete. Do not let
            // authenticated sessions consume the smaller handshake concurrency budget.
            handshakeSlot.Dispose();

            bool identityReserved;
            lock (_simulationLock)
                identityReserved = _onlinePlayerIds.Add(identity.PlayerId);

            if (!identityReserved)
            {
                var duplicate = new ServerHandshakeResponse(
                    false,
                    NetworkProtocol.Version,
                    content.Hash,
                    "Эта учётная запись уже подключена к серверу.");
                await writer.WriteLineAsync(JsonSerializer.Serialize(duplicate, JsonOptions));
                return;
            }

            reservedPlayerId = identity.PlayerId;
            playerIdentityReserved = true;

            BlockStructure gameplayWorld;
            BlockStructure builderWorld;
            SectorRuntime gameplayRuntime;
            Entity scout;
            SectorSnapshot[]? loginSectorSnapshots = null;
            try
            {
                BuilderRoomSnapshot? savedRoom = _builderRoomStore is null
                    ? null
                    : await _builderRoomStore.LoadAsync(identity.PlayerId, serverToken);
                builderWorld = savedRoom is null
                    ? createSandbox()
                    : BuilderRoomSnapshotService.Restore(
                        savedRoom,
                        identity.PlayerId,
                        content.Hash,
                        content.Blocks);
                if (savedRoom is not null)
                    Console.WriteLine($"Builder-комната игрока {identity.PlayerId} восстановлена.");

                // All persisted sectors are prepared outside the simulation lock. The
                // owner-ship reconciliation below scans the complete saved galaxy.
                await LoadAllRegisteredSectorsAsync(serverToken);

                lock (_simulationLock)
                {
                    OwnedShipLocation? savedShip = FindOwnedShip(identity.PlayerId);
                    if (savedShip is OwnedShipLocation existing)
                    {
                        scout = existing.Entity;
                        if (!scout.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? structure)
                            || structure is null)
                        {
                            throw new InvalidDataException("Сохранённый корабль владельца не содержит BlockStructure.");
                        }

                        gameplayWorld = structure.Structure;
                        if (!scout.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
                            || control is null)
                        {
                            throw new InvalidDataException("Сохранённый корабль владельца не содержит ShipControl.");
                        }

                        SectorRuntime savedRuntime = existing.Runtime;
                        gameplayRuntime = _sectorRuntimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
                        Vector3 homeSpawn = FindAvailableHomeSpawnPosition(
                            gameplayRuntime, clientId, scout.Id);
                        gameplayRuntime = HomeSectorReturnService.ReturnToHome(
                            _sectorRuntimes, savedRuntime, scout, homeSpawn);
                        control.SetInput(ShipControlState.Neutral);
                        Console.WriteLine(
                            $"Восстановлен корабль {scout.GetComponent<ShipOwnershipComponent>().ShipId} игрока {identity.PlayerId} " +
                            $"в домашнем секторе (перенос из {savedRuntime.Id}, позиция {homeSpawn}).");
                    }
                    else
                    {
                        gameplayWorld = createSandbox();
                        gameplayRuntime = _sectorRuntimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
                        scout = gameplayRuntime.Entities.Spawn("ship_scout");
                        scout.SetComponent(new ShipStructureComponent(gameplayWorld));
                        scout.SetComponent(new ShipOwnershipComponent(Guid.NewGuid(), identity.PlayerId));
                        // Стартуем в свободной точке домашнего стенда и не выходим
                        // за его границы при последовательных reconnect/новых профилях.
                        scout.GetComponent<TransformComponent>().Position =
                            FindAvailableHomeSpawnPosition(gameplayRuntime, clientId, scout.Id);
                        gameplayRuntime.Sectors.Register(scout, GalaxyRegistry.HomeSectorId);
                    }

                    if (_sectorRuntimes.PersistenceEnabled)
                    {
                        // Фиксируем стартовый корабль/восстановленное состояние до успешного handshake.
                        // Заодно сохраняем очищенные от устаревших копий сектора после reconciliation.
                        loginSectorSnapshots = _sectorRuntimes.CaptureSnapshots();
                    }
                }

                if (loginSectorSnapshots is not null)
                    await _sectorRuntimes.SaveSnapshotsAsync(loginSectorSnapshots, serverToken);
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !serverToken.IsCancellationRequested)
            {
                Console.WriteLine($"Не удалось восстановить игровые данные игрока {identity.PlayerId}: {exception}");
                var rejected = new ServerHandshakeResponse(
                    false,
                    NetworkProtocol.Version,
                    content.Hash,
                    "Сохранение Builder повреждено или несовместимо либо не удалось восстановить принадлежащий игровой корабль; сохранения не изменены.");
                await writer.WriteLineAsync(JsonSerializer.Serialize(rejected, JsonOptions));
                return;
            }

            var response = new ServerHandshakeResponse(
                true,
                NetworkProtocol.Version,
                content.Hash,
                "Соединение и личность подтверждены.",
                identity.PlayerId);
            await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);

            lock (_simulationLock)
            {
                connection = new ClientConnection(
                    client, activeTransport ?? tlsStream!, reader, writer, gameplayWorld, builderWorld, gameplayRuntime, scout.Id, identity.PlayerId, authenticatedUserName);

                // Сначала ставим начальные сообщения в очередь и только затем делаем клиента
                // видимым общему циклу репликации — так delta не обгонит его snapshot.
                if (!connection.TryQueueSend(CreateWorldSnapshot(connection))
                    || !connection.TryQueueSend(CreateEntitySnapshot(connection, gameplayRuntime.Sectors)))
                {
                    throw new IOException("Не удалось поставить начальные снимки в очередь отправки.");
                }

                // Если у сохранённого корабля уже есть груз, передаём его владельцу сразу после ECS snapshot.
                ServerMessage? cargoSnapshot = CreateShipCargoSnapshot(connection);
                if (cargoSnapshot is not null && !connection.TryQueueSend(cargoSnapshot))
                    throw new IOException("Не удалось поставить снимок грузового отсека в очередь отправки.");

                if (!_clients.TryAdd(clientId, connection))
                    throw new InvalidOperationException($"Повторный идентификатор клиента {clientId}.");

                _connectionSnapshot = _clients.Values.ToArray();
                _sectorRuntimes.AttachPlayer(gameplayRuntime);
            }

            Console.WriteLine($"Игрок {clientId}: активирован корабль {scout.PrototypeId} #{scout.Id}.");

            Console.WriteLine($"Игрок {clientId} ({identity.PlayerId}) подключён ({remote}). Личная песочница открыта.");

            while (true)
            {
                line = await reader.ReadLineAsync(MaxIncomingLineLength, serverToken);
                if (line is null)
                    break;

                if (line.Length > MaxIncomingLineLength)
                {
                    Console.WriteLine($"Игрок {clientId} отключён: слишком длинная команда.");
                    break;
                }

                using JsonDocument document = JsonDocument.Parse(line);
                if (!document.RootElement.TryGetProperty("type", out JsonElement typeElement)
                    || typeElement.ValueKind != JsonValueKind.String)
                    break;

                string? messageType = typeElement.GetString();
                if (messageType is null)
                    break;
                if (!connection.TryConsumeInboundBudget(messageType))
                {
                    if (messageType != NetworkMessageTypes.ShipInput
                        && document.RootElement.TryGetProperty("requestId", out JsonElement limitedRequestId)
                        && limitedRequestId.TryGetInt64(out long requestId)
                        && requestId > 0)
                    {
                        await connection.SendAsync(new ServerMessage(
                            NetworkMessageTypes.CommandResult,
                            RequestId: requestId,
                            Accepted: false,
                            Message: "Превышен лимит частоты команд; попробуйте позже."), serverToken);
                    }
                    continue;
                }

                if (messageType == NetworkMessageTypes.MineAsteroid)
                {
                    ClientAsteroidMiningCommand? miningCommand =
                        JsonSerializer.Deserialize<ClientAsteroidMiningCommand>(line, JsonOptions);
                    if (miningCommand is null || !miningCommand.IsValid)
                    {
                        await connection.SendAsync(new ServerMessage(
                            NetworkMessageTypes.CommandResult,
                            RequestId: miningCommand?.RequestId ?? 0,
                            Accepted: false,
                            Message: "Запрос добычи содержит некорректный идентификатор астероида."),
                            serverToken);
                        continue;
                    }

                    await ProcessAsteroidMiningCommandAsync(connection, miningCommand, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.TransferCargoToStation)
                {
                    ClientStationCargoTransferCommand? transfer =
                        JsonSerializer.Deserialize<ClientStationCargoTransferCommand>(line, JsonOptions);
                    if (transfer is null || !transfer.IsValid)
                    {
                        await connection.SendAsync(new ServerMessage(
                            NetworkMessageTypes.CommandResult,
                            RequestId: transfer?.RequestId ?? 0,
                            Accepted: false,
                            Message: "Запрос доставки содержит некорректный идентификатор станции."),
                            serverToken);
                        continue;
                    }

                    await ProcessStationCargoTransferAsync(connection, transfer, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RepairShipAtStation)
                {
                    ClientStationShipRepairCommand? repair =
                        JsonSerializer.Deserialize<ClientStationShipRepairCommand>(line, JsonOptions);
                    if (repair is null || !repair.IsValid)
                    {
                        await connection.SendAsync(new ServerMessage(
                            NetworkMessageTypes.CommandResult,
                            RequestId: repair?.RequestId ?? 0,
                            Accepted: false,
                            Message: "Запрос ремонта содержит некорректный идентификатор станции."),
                            serverToken);
                        continue;
                    }

                    await ProcessStationShipRepairAsync(connection, repair, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ChatMessage)
                {
                    ClientChatMessage? chat = JsonSerializer.Deserialize<ClientChatMessage>(line, JsonOptions);
                    if (chat is null || !chat.IsValid)
                    {
                        await connection.SendAsync(new ServerMessage(
                            NetworkMessageTypes.CommandResult,
                            RequestId: chat?.RequestId ?? 0,
                            Accepted: false,
                            Message: $"Сообщение чата должно содержать от 1 до {ClientChatMessage.MaximumTextLength} символов без управляющих символов."),
                            serverToken);
                        continue;
                    }

                    BroadcastSectorChat(connection, chat);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ChangeMode)
                {
                    ClientModeChange? modeChange = JsonSerializer.Deserialize<ClientModeChange>(line, JsonOptions);
                    if (modeChange is null || !modeChange.IsValid)
                        break;

                    await ProcessModeChangeAsync(connection, modeChange, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.BlueprintImportBegin)
                {
                    ClientBlueprintImportBegin? begin =
                        JsonSerializer.Deserialize<ClientBlueprintImportBegin>(line, JsonOptions);
                    await ProcessBlueprintImportBeginAsync(connection, begin, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.BlueprintImportChunk)
                {
                    ClientBlueprintImportChunk? chunk =
                        JsonSerializer.Deserialize<ClientBlueprintImportChunk>(line, JsonOptions);
                    await ProcessBlueprintImportChunkAsync(connection, chunk, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.BlueprintImportCommit)
                {
                    ClientBlueprintImportCommit? commit =
                        JsonSerializer.Deserialize<ClientBlueprintImportCommit>(line, JsonOptions);
                    await ProcessBlueprintImportCommitAsync(connection, commit, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.BlueprintImportCancel)
                {
                    ClientBlueprintImportCancel? cancel =
                        JsonSerializer.Deserialize<ClientBlueprintImportCancel>(line, JsonOptions);
                    await ProcessBlueprintImportCancelAsync(connection, cancel, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ChangeSector)
                {
                    ClientSectorTransition? transition =
                        JsonSerializer.Deserialize<ClientSectorTransition>(line, JsonOptions);
                    if (transition is null || !transition.IsValid)
                        break;

                    if (!SectorTravelEnabled)
                    {
                        bool isHomeSectorRequest =
                            _galaxy.TryGet(GalaxyRegistry.HomeSectorId, out SectorDescriptor? homeSector)
                            && homeSector is not null
                            && homeSector.Coordinates == new SectorCoordinates(
                                transition.TargetX, transition.TargetY, transition.TargetZ);

                        if (!isHomeSectorRequest)
                        {
                            await connection.SendAsync(new ServerMessage(
                                NetworkMessageTypes.CommandResult,
                                RequestId: transition.RequestId,
                                Accepted: false,
                                Message: "Переходы между секторами временно отключены. Разрешён только возврат в домашний сектор.",
                                Revision: connection.Revision), serverToken);
                            continue;
                        }
                    }

                    await ProcessSectorTransitionAsync(connection, transition, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ShipInput)
                {
                    ClientShipInput? shipInput = JsonSerializer.Deserialize<ClientShipInput>(line, JsonOptions);
                    if (shipInput is null)
                        break;

                    // Сетевой поток только помещает последний ввод в mailbox.
                    // Компонент ECS будет изменён исключительно из главного потока симуляции.
                    connection.TryQueueShipInput(shipInput);
                    continue;
                }

                if (messageType == NetworkMessageTypes.DeveloperCommand)
                {
                    ClientDeveloperCommand? developerCommand =
                        JsonSerializer.Deserialize<ClientDeveloperCommand>(line, JsonOptions);
                    if (developerCommand is null || !developerCommand.IsValid)
                        break;

                    await ProcessDeveloperCommandAsync(connection, developerCommand, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RequestRemoteShipSnapshot)
                {
                    ClientRemoteShipSnapshotRequest? snapshotRequest =
                        JsonSerializer.Deserialize<ClientRemoteShipSnapshotRequest>(line, JsonOptions);
                    if (snapshotRequest is null || !snapshotRequest.IsValid)
                        break;

                    ProcessRemoteShipSnapshotRequest(connection, snapshotRequest);
                    continue;
                }

                if (messageType == NetworkMessageTypes.BatchEditBlocks)
                {
                    ClientBlockBatchCommand? batch = JsonSerializer.Deserialize<ClientBlockBatchCommand>(line, JsonOptions);
                    if (batch is null)
                        break;

                    await ProcessBatchCommandAsync(connection, batch, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ReplaceBlockTypes)
                {
                    ClientReplaceBlockTypesCommand? replacement =
                        JsonSerializer.Deserialize<ClientReplaceBlockTypesCommand>(line, JsonOptions);
                    if (replacement is null)
                        break;

                    await ProcessReplaceBlockTypesCommandAsync(connection, replacement, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.MirrorBlocks)
                {
                    ClientBlockMirrorCommand? mirror =
                        JsonSerializer.Deserialize<ClientBlockMirrorCommand>(line, JsonOptions);
                    if (mirror is null)
                        break;

                    await ProcessMirrorBlocksCommandAsync(connection, mirror, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.MoveBlocks)
                {
                    ClientBlockMoveCommand? move = JsonSerializer.Deserialize<ClientBlockMoveCommand>(line, JsonOptions);
                    if (move is null)
                        break;

                    await ProcessMoveCommandAsync(connection, move, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.MoveMixedBlocks)
                {
                    ClientMixedBlockMoveCommand? mixedMove =
                        JsonSerializer.Deserialize<ClientMixedBlockMoveCommand>(line, JsonOptions);
                    if (mixedMove is null)
                        break;

                    await ProcessMixedMoveCommandAsync(connection, mixedMove, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RotateMixedBlocks)
                {
                    ClientMixedBlockRotateCommand? mixedRotate =
                        JsonSerializer.Deserialize<ClientMixedBlockRotateCommand>(line, JsonOptions);
                    if (mixedRotate is null)
                        break;

                    await ProcessMixedRotateCommandAsync(connection, mixedRotate, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RotateBlocks)
                {
                    ClientBlockRotateCommand? rotate = JsonSerializer.Deserialize<ClientBlockRotateCommand>(line, JsonOptions);
                    if (rotate is null)
                        break;

                    await ProcessRotateCommandAsync(connection, rotate, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.PlaceMixedBlocks)
                {
                    ClientMixedBlockPlaceCommand? mixedPlace =
                        JsonSerializer.Deserialize<ClientMixedBlockPlaceCommand>(line, JsonOptions);
                    if (mixedPlace is null)
                        break;

                    await ProcessMixedPlaceCommandAsync(connection, mixedPlace, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.PlaceSpatialBlocks)
                {
                    ClientSpatialBlockPlaceCommand? spatialPlace =
                        JsonSerializer.Deserialize<ClientSpatialBlockPlaceCommand>(line, JsonOptions);
                    if (spatialPlace is null)
                        break;

                    await ProcessSpatialPlaceCommandAsync(connection, spatialPlace, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.ResizeSpatialBlock)
                {
                    ClientSpatialBlockResizeCommand? spatialResize =
                        JsonSerializer.Deserialize<ClientSpatialBlockResizeCommand>(line, JsonOptions);
                    if (spatialResize is null)
                        break;

                    await ProcessSpatialResizeCommandAsync(connection, spatialResize, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RemoveSpatialBlocks)
                {
                    ClientSpatialBlockRemoveCommand? spatialRemove =
                        JsonSerializer.Deserialize<ClientSpatialBlockRemoveCommand>(line, JsonOptions);
                    if (spatialRemove is null)
                        break;

                    await ProcessSpatialRemoveCommandAsync(connection, spatialRemove, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.RemoveMixedBlocks)
                {
                    ClientMixedBlockRemoveCommand? mixedRemove =
                        JsonSerializer.Deserialize<ClientMixedBlockRemoveCommand>(line, JsonOptions);
                    if (mixedRemove is null)
                        break;

                    await ProcessMixedRemoveCommandAsync(connection, mixedRemove, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.TransformSpatialBlocks)
                {
                    ClientSpatialBlockTransformCommand? spatialTransform =
                        JsonSerializer.Deserialize<ClientSpatialBlockTransformCommand>(line, JsonOptions);
                    if (spatialTransform is null)
                        break;

                    await ProcessSpatialTransformCommandAsync(connection, spatialTransform, serverToken);
                    continue;
                }

                if (messageType == NetworkMessageTypes.UndoBuilderEdit || messageType == NetworkMessageTypes.RedoBuilderEdit)
                {
                    ClientBuilderHistoryCommand? history =
                        JsonSerializer.Deserialize<ClientBuilderHistoryCommand>(line, JsonOptions);
                    if (history is null)
                        break;

                    await ProcessBuilderHistoryCommandAsync(connection, history, serverToken);
                    continue;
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
            Console.WriteLine($"Игрок {clientId} отключён: некорректный JSON.");
        }
        catch (Exception exception) when (
            exception is IOException or SocketException or ObjectDisposedException)
        {
            // Разрыв TCP-соединения — штатная ситуация.
        }
        catch (OperationCanceledException) when (serverToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.WriteLine($"Ошибка сессии игрока {clientId}: {exception}");
        }
        finally
        {
            if (pendingChallengeId != Guid.Empty)
                _identities.CancelChallenge(pendingChallengeId);

            BuilderRoomSnapshot? finalBuilderSnapshot = null;
            SectorSnapshot? finalSectorSnapshot = null;
            lock (_simulationLock)
            {
                if (_clients.TryRemove(clientId, out _))
                    _connectionSnapshot = _clients.Values.ToArray();
                if (connection is not null)
                {
                    ReleaseBlueprintUploadSlot(connection);
                    if (_builderRoomStore is not null)
                    {
                        try
                        {
                            finalBuilderSnapshot = BuilderRoomSnapshotService.Capture(
                                connection.PlayerId,
                                content.Hash,
                                connection.BuilderWorld);
                        }
                        catch (Exception exception)
                        {
                            Console.WriteLine($"Не удалось создать финальный снимок Builder игрока {connection.PlayerId}: {exception.Message}");
                        }
                    }

                    // Отключение не уничтожает принадлежащий игроку корабль: он остаётся
                    // в секторе как обычная игровая сущность и виден остальным игрокам.
                    if (connection.Entities.TryGet(connection.ControlledEntityId, out Entity? ownedShip)
                        && ownedShip is not null
                        && IsOwnedBy(ownedShip, connection.PlayerId)
                        && ownedShip.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
                        && control is not null)
                    {
                        control.SetInput(ShipControlState.Neutral);
                    }

                    if (_sectorRuntimes.PersistenceEnabled)
                    {
                        try
                        {
                            finalSectorSnapshot = SectorSnapshotService.Capture(connection.Runtime);
                        }
                        catch (Exception exception)
                        {
                            Console.WriteLine($"Не удалось создать финальный снимок сектора {connection.Runtime.Id}: {exception.Message}");
                        }
                    }

                    _sectorRuntimes.DetachPlayer(connection.Runtime);
                    connection.Dispose();
                }
                else if (playerIdentityReserved)
                {
                    _onlinePlayerIds.Remove(reservedPlayerId);
                }
            }

            if (finalBuilderSnapshot is not null && _builderRoomStore is not null)
            {
                try
                {
                    await _builderRoomStore.SaveAsync(finalBuilderSnapshot, CancellationToken.None);
                    Console.WriteLine($"Builder-комната игрока {finalBuilderSnapshot.PlayerId} сохранена при отключении.");
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException || !serverToken.IsCancellationRequested)
                {
                    Console.WriteLine($"Ошибка финального сохранения Builder игрока {finalBuilderSnapshot.PlayerId}: {exception}");
                }
            }

            if (finalSectorSnapshot is not null)
            {
                try
                {
                    await _sectorRuntimes.SaveSnapshotsAsync([finalSectorSnapshot], CancellationToken.None);
                    Console.WriteLine($"Состояние сектора {finalSectorSnapshot.SectorId} с кораблём игрока {connection!.PlayerId} сохранено после отключения.");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Ошибка сохранения корабля после отключения игрока {connection!.PlayerId}: {exception}");
                }
            }

            if (connection is not null)
            {
                // Не допускаем повторный вход до завершения финальной записи обеих частей состояния.
                lock (_simulationLock)
                    _onlinePlayerIds.Remove(connection.PlayerId);
            }

            if (connection is null)
            {
                writer?.Dispose();
                reader?.Dispose();
                if (activeTransport is not null)
                    activeTransport.Dispose();
                else
                    tlsStream?.Dispose();
                client.Dispose();
            }

            _clientTasks.TryRemove(clientId, out _);
            Console.WriteLine($"Сессия игрока {clientId} закрыта; корабль оставлен в игровом мире.");
        }
    }

    /// <summary>Один общий шаг ECS-мира и репликация его Transform всем подключённым клиентам.</summary>
    public void Update(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        lock (_simulationLock)
        {
            LastDynamicCollisionMetrics = default;
            ClientConnection[] connections = _connectionSnapshot;
            if (connections.Length == 0)
                return;

            Interlocked.Increment(ref _simulationUpdateCount);

            foreach (ClientConnection connection in connections)
            {
                if (!connection.Entities.TryGet(connection.ControlledEntityId, out Entity? controlledShip)
                    || controlledShip is null
                    || !IsOwnedBy(controlledShip, connection.PlayerId)
                    || !controlledShip.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
                    || control is null)
                {
                    continue;
                }

                if (connection.IsBuilderMode)
                {
                    control.SetInput(ShipControlState.Neutral);
                }
                else if (connection.TryTakeShipInput(out ShipControlState shipInput))
                {
                    control.SetInput(shipInput);
                    Interlocked.Increment(ref _appliedShipInputCount);
                }
            }

            ServerDynamicCollisionMetrics collisionMetrics = default;
            try
            {
                // Каждый активный сектор обновляет только собственный ECS-контекст.
                // Runtime без подключённых игроков остаётся загруженным, но не тикает.
                foreach (SectorRuntime runtime in _sectorRuntimes.ActiveRuntimes)
                {
                    runtime.Systems.Update(runtime.Entities, deltaSeconds);
                    collisionMetrics = collisionMetrics.Add(runtime.DynamicShipCollision);
                    runtime.Sectors.Update(runtime.Entities);
                }

                LastDynamicCollisionMetrics = collisionMetrics;
            }
            catch (Exception exception)
            {
                LastDynamicCollisionMetrics = collisionMetrics;
                LastSimulationException = exception;
                Console.WriteLine($"Ошибка ECS-симуляции сектора: {exception}");
                return;
            }

            _entityReplicationElapsed += deltaSeconds;
            if (_entityReplicationElapsed < EntityReplicationIntervalSeconds)
                return;

            // Не накапливаем устаревшие состояния: каждому клиенту отправляем актуальный delta.
            _entityReplicationElapsed %= EntityReplicationIntervalSeconds;
            Interlocked.Increment(ref _entityReplicationPassCount);
            foreach (ClientConnection connection in connections)
            {
                try
                {
                    ServerMessage? delta = CreateEntityDelta(connection, connection.Runtime.Sectors);
                    if (delta is not null)
                    {
                        Interlocked.Increment(ref _entityDeltaMessageCount);
                        if (!connection.TryQueueSend(delta))
                        {
                            Console.WriteLine("Клиент отключён: очередь ECS-репликации переполнена.");
                            connection.Dispose();
                            continue;
                        }
                    }

                    QueueNewStationStorageSnapshots(connection);
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Ошибка репликации ECS для клиента: {exception}");
                    connection.Dispose();
                }
            }
        }
    }

    private async Task ProcessSectorTransitionAsync(
        ClientConnection sender,
        ClientSectorTransition command,
        CancellationToken cancellationToken)
    {
        // Resolve the target while holding the simulation lock, then perform potentially
        // slow disk I/O without it. The transition is fully revalidated after the await.
        SectorId? preloadTargetSectorId = null;
        lock (_simulationLock)
        {
            if (!sender.IsBuilderMode
                && sender.Entities.TryGet(sender.ControlledEntityId, out Entity? preflightShip)
                && preflightShip is not null
                && preflightShip.TryGetComponent<TransformComponent>(out TransformComponent? preflightTransform)
                && preflightTransform is not null
                && IsOwnedBy(preflightShip, sender.PlayerId)
                && sender.Runtime.Sectors.TryGetSector(sender.ControlledEntityId, out SectorId preflightCurrentId)
                && _galaxy.TryGet(preflightCurrentId, out SectorDescriptor? preflightCurrent)
                && preflightCurrent is not null
                && _galaxy.TryGetByCoordinates(
                    new SectorCoordinates(command.TargetX, command.TargetY, command.TargetZ),
                    out SectorDescriptor? preflightTarget)
                && preflightTarget is not null
                && SectorTransitionRules.CanHyperjump(preflightCurrent.Coordinates, preflightTarget.Coordinates))
            {
                preloadTargetSectorId = preflightTarget.Id;
            }
        }

        SectorRuntime? loadedTargetRuntime = null;
        if (preloadTargetSectorId is SectorId preloadTargetId)
        {
            try
            {
                loadedTargetRuntime = await _sectorRuntimes.LoadSectorCandidateAsync(
                    preloadTargetId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Не удалось загрузить целевой сектор {preloadTargetId} для игрока {sender.PlayerId}: {exception}");
            }
        }

        string? rejection = null;
        string? persistenceWarning = null;
        ServerMessage? snapshot = null;
        SectorRuntime? sourceRuntime = null;
        SectorRuntime? targetRuntime = null;
        Entity? transferredShip = null;
        SectorSnapshot? sourceSectorSnapshot = null;
        SectorSnapshot? targetSectorSnapshot = null;

        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
            {
                rejection = "Переход между секторами недоступен во время строительства.";
            }
            else if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
                || ship is null
                || !ship.TryGetComponent<TransformComponent>(out TransformComponent? transform)
                || transform is null)
            {
                rejection = "Управляемый корабль не найден.";
            }
            else if (!IsOwnedBy(ship, sender.PlayerId))
            {
                rejection = "Переход отклонён: корабль не принадлежит этой учётной записи.";
            }
            else if (!sender.Runtime.Sectors.TryGetSector(sender.ControlledEntityId, out SectorId currentSectorId)
                || !_galaxy.TryGet(currentSectorId, out SectorDescriptor? currentSector)
                || currentSector is null)
            {
                rejection = "Текущий SectorId корабля отсутствует в GalaxyRegistry.";
            }
            else
            {
                var targetCoordinates = new SectorCoordinates(
                    command.TargetX,
                    command.TargetY,
                    command.TargetZ);

                if (!_galaxy.TryGetByCoordinates(targetCoordinates, out SectorDescriptor? targetSector)
                    || targetSector is null)
                {
                    rejection = "Сектор назначения отсутствует в GalaxyRegistry.";
                }
                else if (!SectorTransitionRules.CanHyperjump(currentSector.Coordinates, targetSector.Coordinates))
                {
                    rejection = "Гиперпрыжок пока ограничен одной соседней позицией на карте галактики.";
                }
                else if (loadedTargetRuntime is null)
                {
                    rejection = "Не удалось загрузить сектор назначения. Попробуйте повторить переход.";
                }
                else
                {
                    sourceRuntime = sender.Runtime;
                    targetRuntime = _sectorRuntimes.RegisterLoadedCandidate(loadedTargetRuntime);

                    if (ReferenceEquals(sourceRuntime, targetRuntime)
                        || !sourceRuntime.Entities.TryTransferTo(targetRuntime.Entities, ship.Id))
                    {
                        rejection = "Не удалось перенести корабль в ECS-контекст целевого сектора.";
                    }
                    else
                    {
                        transferredShip = ship;
                        sourceRuntime.Sectors.RemoveEntity(ship.Id);
                        targetRuntime.Sectors.Register(ship, targetSector.Id);
                        _sectorRuntimes.MovePlayer(sourceRuntime, targetRuntime);
                        sender.Runtime = targetRuntime;

                        if (targetSector.Id == GalaxyRegistry.HomeSectorId)
                        {
                            Vector3 homeSpawn = FindAvailableHomeSpawnPosition(
                                targetRuntime, sender.ControlledEntityId, ship.Id);
                            HomeSectorReturnService.ReturnToHome(
                                _sectorRuntimes, targetRuntime, ship, homeSpawn);
                        }

                        // На переходе сохраняем обе стороны переноса. Целевой снимок получает
                        // время на 1 мс позже исходного и записывается первым: если сервер
                        // остановится посередине операции, owner lookup выберет новую локацию.
                        if (_sectorRuntimes.PersistenceEnabled)
                        {
                            try
                            {
                                DateTimeOffset transferTime = DateTimeOffset.UtcNow;
                                if (sourceRuntime.LastSavedAtUtc >= transferTime)
                                    transferTime = sourceRuntime.LastSavedAtUtc;
                                if (targetRuntime.LastSavedAtUtc >= transferTime)
                                    transferTime = targetRuntime.LastSavedAtUtc;
                                transferTime = transferTime.AddMilliseconds(2);

                                sourceSectorSnapshot = SectorSnapshotService.Capture(sourceRuntime) with
                                {
                                    SavedAtUtc = transferTime
                                };
                                targetSectorSnapshot = SectorSnapshotService.Capture(targetRuntime) with
                                {
                                    SavedAtUtc = transferTime.AddMilliseconds(1)
                                };
                            }
                            catch (Exception exception)
                            {
                                if (!targetRuntime.Entities.TryTransferTo(sourceRuntime.Entities, ship.Id))
                                    throw new InvalidOperationException("Не удалось откатить переход после ошибки создания секторного snapshot.", exception);

                                targetRuntime.Sectors.RemoveEntity(ship.Id);
                                sourceRuntime.Sectors.Register(ship, sourceRuntime.Id);
                                _sectorRuntimes.MovePlayer(targetRuntime, sourceRuntime);
                                sender.Runtime = sourceRuntime;
                                rejection = "Гиперпрыжок отменён: целевое состояние нельзя безопасно сохранить.";
                                Console.WriteLine($"Не удалось создать снимки секторов при переходе игрока {sender.PlayerId}: {exception}");
                            }
                        }

                        if (rejection is null)
                        {
                            // Локальный Transform, скорость, компоненты и EntityId сохраняются.
                            snapshot = CreateEntitySnapshot(sender, targetRuntime.Sectors);
                        }
                    }
                }
            }
        }

        if (rejection is not null)
        {
            if (preloadTargetSectorId is SectorId unusedCandidateId && loadedTargetRuntime is not null)
                _sectorRuntimes.DiscardLoadedCandidate(unusedCandidateId);

            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command.RequestId,
                Accepted: false,
                Message: rejection,
                Revision: sender.Revision), cancellationToken);
            return;
        }

        if (targetSectorSnapshot is not null && sourceSectorSnapshot is not null)
        {
            try
            {
                // Commit destination first. The timestamp ordering lets startup reconciliation
                // identify it as authoritative if the process stops before source cleanup.
                await _sectorRuntimes.SaveSnapshotsAsync([targetSectorSnapshot], cancellationToken);
            }
            catch (Exception exception)
            {
                lock (_simulationLock)
                {
                    if (sourceRuntime is null || targetRuntime is null || transferredShip is null
                        || !targetRuntime.Entities.TryTransferTo(sourceRuntime.Entities, transferredShip.Id))
                    {
                        throw new InvalidOperationException("Не удалось откатить переход после ошибки сохранения целевого сектора.", exception);
                    }

                    targetRuntime.Sectors.RemoveEntity(transferredShip.Id);
                    sourceRuntime.Sectors.Register(transferredShip, sourceRuntime.Id);
                    _sectorRuntimes.MovePlayer(targetRuntime, sourceRuntime);
                    sender.Runtime = sourceRuntime;
                }

                Console.WriteLine($"Переход корабля игрока {sender.PlayerId} не сохранён: {exception}");
                await sender.SendAsync(new ServerMessage(
                    NetworkMessageTypes.CommandResult,
                    RequestId: command.RequestId,
                    Accepted: false,
                    Message: "Гиперпрыжок отменён: целевой сектор не удалось надёжно сохранить.",
                    Revision: sender.Revision), cancellationToken);
                return;
            }

            try
            {
                await _sectorRuntimes.SaveSnapshotsAsync([sourceSectorSnapshot], cancellationToken);
            }
            catch (Exception exception)
            {
                // The destination is already durable and has a strictly newer timestamp.
                // Keep the successful transfer; FindOwnedShip will discard an old source copy.
                persistenceWarning = " Целевая локация сохранена; очистка старого снимка будет повторена.";
                Console.WriteLine(
                    $"Не удалось сразу очистить старую копию корабля игрока {sender.PlayerId} из сектора {sourceSectorSnapshot.SectorId}: {exception}");
            }
        }

        await sender.SendAsync(snapshot!, cancellationToken);
        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command.RequestId,
            Accepted: true,
            Message: $"Гиперпрыжок завершён: сектор ({command.TargetX}, {command.TargetY}, {command.TargetZ}).{persistenceWarning}",
            Revision: sender.Revision), cancellationToken);
    }

    private async Task ProcessModeChangeAsync(
        ClientConnection sender,
        ClientModeChange command,
        CancellationToken cancellationToken)
    {
        bool builderMode = command.Mode == ClientGameMode.Builder;
        bool deployedShip = false;
        string? rejection = null;
        BlockStructure? previousGameplayWorld = null;
        SectorSnapshot? deploymentSnapshot = null;

        lock (_simulationLock)
        {
            if (sender.IsBuilderMode == builderMode)
                return;

            if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
                || ship is null
                || !IsOwnedBy(ship, sender.PlayerId)
                || !ship.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
                || shipStructure is null)
            {
                rejection = "Операция отклонена: управляемый корабль не принадлежит этой учётной записи.";
            }
            else if (!builderMode && sender.IsBuilderMode)
            {
                // Публикуем отдельную копию чертежа. Старый gameplay-объект остаётся
                // нетронутым до успешного сохранения и служит точкой отката даже после смерти.
                var publishedWorld = new BlockStructure(
                    "Gameplay",
                    sender.BuilderWorld.Grid.SizeX,
                    sender.BuilderWorld.Grid.SizeY,
                    sender.BuilderWorld.Grid.SizeZ,
                    content.Blocks);
                if (!publishedWorld.TryReplaceContentsFrom(sender.BuilderWorld))
                {
                    rejection = "Запуск отклонён: корабль должен содержать ядро и все блоки должны быть связаны с ним.";
                }
                else
                {
                    previousGameplayWorld = sender.GameplayWorld;
                    sender.GameplayWorld = publishedWorld;
                    ship.SetComponent(new ShipStructureComponent(publishedWorld));
                    sender.IsPublishingShip = _sectorRuntimes.PersistenceEnabled;
                    deployedShip = true;

                    if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? initialPhysics)
                        && initialPhysics is not null)
                    {
                        if (sender.HasSuspendedMotion)
                        {
                            // Для живого корабля возвращаем сохранённую до Builder скорость.
                            initialPhysics.LinearVelocity = sender.SuspendedLinearVelocity;
                            initialPhysics.AngularVelocity = sender.SuspendedAngularVelocity;
                        }
                        else
                        {
                            // После уничтожения ядра никакая скорость старого корпуса не переносится.
                            initialPhysics.LinearVelocity = Vector3.Zero;
                            initialPhysics.AngularVelocity = Vector3.Zero;
                        }
                    }

                    if (_sectorRuntimes.PersistenceEnabled)
                    {
                        try
                        {
                            // Сначала формируем durable snapshot с новой конструкцией и прежней
                            // скоростью. На время дисковой транзакции физика остаётся остановленной.
                            deploymentSnapshot = SectorSnapshotService.Capture(sender.Runtime);
                            if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? publicationPhysics)
                                && publicationPhysics is not null)
                            {
                                publicationPhysics.LinearVelocity = Vector3.Zero;
                                publicationPhysics.AngularVelocity = Vector3.Zero;
                            }
                        }
                        catch (Exception exception)
                        {
                            sender.GameplayWorld = previousGameplayWorld;
                            ship.SetComponent(new ShipStructureComponent(previousGameplayWorld));
                            sender.IsPublishingShip = false;
                            if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? rollbackPhysics)
                                && rollbackPhysics is not null)
                            {
                                rollbackPhysics.LinearVelocity = Vector3.Zero;
                                rollbackPhysics.AngularVelocity = Vector3.Zero;
                            }

                            deployedShip = false;
                            rejection = "Публикация отменена: сервер не смог создать проверенный снимок корабля.";
                            Console.WriteLine($"Не удалось создать snapshot публикации игрока {sender.PlayerId}: {exception}");
                        }
                    }
                }
            }

            if (rejection is null && builderMode)
            {
                if (ship!.TryGetComponent<PhysicsComponent>(out PhysicsComponent? builderPhysics)
                    && builderPhysics is not null)
                {
                    if (ship!.GetComponent<ShipStructureComponent>().Structure.IsDestroyed)
                    {
                        sender.SuspendedLinearVelocity = Vector3.Zero;
                        sender.SuspendedAngularVelocity = Vector3.Zero;
                        sender.HasSuspendedMotion = false;
                    }
                    else
                    {
                        sender.SuspendedLinearVelocity = builderPhysics.LinearVelocity;
                        sender.SuspendedAngularVelocity = builderPhysics.AngularVelocity;
                        sender.HasSuspendedMotion = true;
                    }

                    builderPhysics.LinearVelocity = Vector3.Zero;
                    builderPhysics.AngularVelocity = Vector3.Zero;
                }

                if (ship!.TryGetComponent<ShipControlComponent>(out ShipControlComponent? builderControl)
                    && builderControl is not null)
                {
                    builderControl.SetInput(ShipControlState.Neutral);
                }

                ReleaseBlueprintUploadSlot(sender);
                sender.ClearBlueprintImportState();
                sender.IsBuilderMode = true;
            }
        }

        if (rejection is not null)
        {
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                Accepted: false,
                Message: rejection,
                Revision: sender.Revision), cancellationToken);
            return;
        }

        if (deploymentSnapshot is not null)
        {
            try
            {
                await _sectorRuntimes.SaveSnapshotsAsync([deploymentSnapshot], cancellationToken);
            }
            catch (Exception exception)
            {
                lock (_simulationLock)
                {
                    if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
                        || ship is null
                        || previousGameplayWorld is null)
                    {
                        throw new InvalidOperationException("Не удалось восстановить исходную gameplay-сущность после ошибки сохранения.", exception);
                    }

                    // Возвращаем именно прежний объект: он может быть уничтоженным и потому
                    // принципиально не сериализуемым, но всё ещё корректно представляет wreck.
                    sender.GameplayWorld = previousGameplayWorld;
                    ship.SetComponent(new ShipStructureComponent(previousGameplayWorld));
                    sender.IsPublishingShip = false;
                    if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? saveRollbackPhysics)
                        && saveRollbackPhysics is not null)
                    {
                        saveRollbackPhysics.LinearVelocity = Vector3.Zero;
                        saveRollbackPhysics.AngularVelocity = Vector3.Zero;
                    }

                    sender.IsBuilderMode = true;
                }

                Console.WriteLine($"Публикация корабля игрока {sender.PlayerId} не сохранена: {exception}");
                if (!cancellationToken.IsCancellationRequested)
                {
                    await sender.SendAsync(new ServerMessage(
                        NetworkMessageTypes.CommandResult,
                        Accepted: false,
                        Message: "Публикация отменена: сервер не смог надёжно сохранить корабль.",
                        Revision: sender.Revision), cancellationToken);
                    return;
                }

                throw;
            }
        }

        if (deployedShip)
        {
            lock (_simulationLock)
            {
                if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
                    || ship is null
                    || !IsOwnedBy(ship, sender.PlayerId))
                {
                    throw new InvalidOperationException("Владелец корабля изменился во время публикации.");
                }

                // После смерти SectorManager уже убрал сущность из interest set. Возвращаем
                // её туда только после успешного (или отключённого) сохранения нового корпуса.
                if (!sender.Runtime.Sectors.TryGetSector(ship.Id, out _))
                    sender.Runtime.Sectors.Register(ship, sender.Runtime.Id);

                if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? completedPublicationPhysics)
                    && completedPublicationPhysics is not null)
                {
                    if (sender.HasSuspendedMotion)
                    {
                        completedPublicationPhysics.LinearVelocity = sender.SuspendedLinearVelocity;
                        completedPublicationPhysics.AngularVelocity = sender.SuspendedAngularVelocity;
                    }
                    else
                    {
                        completedPublicationPhysics.LinearVelocity = Vector3.Zero;
                        completedPublicationPhysics.AngularVelocity = Vector3.Zero;
                    }
                }

                if (ship.TryGetComponent<ShipControlComponent>(out ShipControlComponent? completedControl)
                    && completedControl is not null)
                {
                    completedControl.SetInput(ShipControlState.Neutral);
                }

                sender.HasSuspendedMotion = false;
                sender.IsPublishingShip = false;
                ReleaseBlueprintUploadSlot(sender);
                sender.ClearBlueprintImportState();
                sender.IsBuilderMode = false;
            }
        }

        sender.Revision++;
        await sender.SendAsync(CreateWorldSnapshot(sender), cancellationToken);
        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            Accepted: true,
            Message: builderMode
                ? "Открыта личная строительная комната."
                : deployedShip
                    ? _sectorRuntimes.PersistenceEnabled
                        ? "Корабль опубликован и сохранён в игровом мире."
                        : "Корабль опубликован в текущем игровом мире; постоянное сохранение отключено."
                    : "Выполнен вход в игровое пространство.",
            Revision: sender.Revision), cancellationToken);

        if (deployedShip)
            BroadcastRemoteShipGeometry(sender);
    }

    private async Task ProcessStationCargoTransferAsync(
        ClientConnection sender,
        ClientStationCargoTransferCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted;
        string message;
        ServerMessage? cargoSnapshot;
        long stationEntityId;
        lock (_simulationLock)
        {
            accepted = TryExecuteStationCargoTransfer(
                sender, command, out message, out stationEntityId);
            cargoSnapshot = accepted ? CreateShipCargoSnapshot(sender) : null;
        }

        if (accepted)
            sender.Revision++;

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command.RequestId,
            Accepted: accepted,
            Message: message,
            Revision: sender.Revision), cancellationToken);

        // Оба сообщения содержат полное авторитетное состояние и не зависят от порядка дельт.
        if (cargoSnapshot is not null)
            await sender.SendAsync(cargoSnapshot, cancellationToken);
        if (accepted)
            BroadcastStationStorageSnapshot(sender.Runtime, stationEntityId);
    }

    private bool TryExecuteStationCargoTransfer(
        ClientConnection sender,
        ClientStationCargoTransferCommand command,
        out string message,
        out long stationEntityId)
    {
        const float dockingRange = 24f;
        stationEntityId = 0;

        if (sender.IsBuilderMode)
        {
            message = "Доставка ресурсов отключена в приватной строительной комнате.";
            return false;
        }

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
            || ship is null
            || !IsOwnedBy(ship, sender.PlayerId)
            || !ship.TryGetComponent<TransformComponent>(out TransformComponent? shipTransform)
            || shipTransform is null
            || !ship.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
            || shipStructure is null
            || !sender.Runtime.Sectors.TryGetSector(ship.Id, out SectorId shipSector))
        {
            message = "Доставка отклонена: активный корабль не найден или не принадлежит игроку.";
            return false;
        }

        if (!sender.Entities.TryGet(command.StationEntityId, out Entity? station)
            || station is null
            || !string.Equals(station.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)
            || !station.TryGetComponent<StationStorageComponent>(out StationStorageComponent? storage)
            || storage is null
            || !station.TryGetComponent<TransformComponent>(out TransformComponent? stationTransform)
            || stationTransform is null
            || !sender.Runtime.Sectors.TryGetSector(station.Id, out SectorId stationSector)
            || stationSector != shipSector)
        {
            message = "Станция не найдена в текущем секторе или не поддерживает приём ресурсов.";
            return false;
        }

        if (!IsFinite(shipTransform.Position)
            || !IsFinite(stationTransform.Position)
            || Vector3.DistanceSquared(shipTransform.Position, stationTransform.Position) > dockingRange * dockingRange)
        {
            message = $"Станция вне дальности доставки ({dockingRange:0} м).";
            return false;
        }

        if (!ship.TryGetComponent<ShipCargoComponent>(out ShipCargoComponent? cargo)
            || cargo is null
            || cargo.UsedCapacity <= 0)
        {
            message = "Доставка невозможна: грузовой отсек пуст.";
            return false;
        }

        int delivered = 0;
        foreach (KeyValuePair<string, int> resource in cargo.Resources.ToArray())
        {
            int accepted = storage.AddResource(resource.Key, resource.Value);
            if (accepted <= 0)
                continue;

            int removed = cargo.RemoveResource(resource.Key, accepted);
            if (removed != accepted)
                throw new InvalidOperationException("Содержимое трюма изменилось во время атомарной доставки ресурсов.");

            delivered = checked(delivered + accepted);
        }

        if (delivered <= 0)
        {
            message = $"Хранилище станции заполнено ({storage.UsedCapacity}/{storage.Capacity}); ресурсы остались в трюме.";
            return false;
        }

        stationEntityId = station.Id;
        message = $"Доставлено {delivered} ед. ресурсов на станцию. Трюм: {cargo.UsedCapacity}/{cargo.Capacity}. " +
            $"Хранилище: {storage.UsedCapacity}/{storage.Capacity}.";
        return true;
    }

    private async Task ProcessStationShipRepairAsync(
        ClientConnection sender,
        ClientStationShipRepairCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted;
        string message;
        long stationEntityId;
        long repairedShipId;
        ScalarBlockRepairResult repairResult;
        int oreCost;

        lock (_simulationLock)
        {
            accepted = TryExecuteStationShipRepair(
                sender,
                command,
                out message,
                out stationEntityId,
                out repairedShipId,
                out repairResult,
                out oreCost);

            if (accepted)
            {
                sender.Revision++;
                if (sender.TryQueueSend(CreateWorldDelta(sender)))
                {
                    // The owner receives the updated authoritative world state above.
                }
                else
                {
                    Console.WriteLine($"Не удалось передать владельцу обновление после ремонта корабля #{repairedShipId}.");
                    sender.Dispose();
                }

                if (sender.Entities.TryGet(repairedShipId, out Entity? repairedShip)
                    && repairedShip is not null)
                {
                    BroadcastDamagedShipSnapshot(sender.Runtime, repairedShip, sender);
                }

                // Re-entrant monitor lock keeps repair, cost deduction and station-state queueing ordered.
                BroadcastStationStorageSnapshot(sender.Runtime, stationEntityId);
            }
        }

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command.RequestId,
            Accepted: accepted,
            Message: message,
            Revision: sender.Revision), cancellationToken);
    }

    private bool TryExecuteStationShipRepair(
        ClientConnection sender,
        ClientStationShipRepairCommand command,
        out string message,
        out long stationEntityId,
        out long repairedShipId,
        out ScalarBlockRepairResult repairResult,
        out int oreCost)
    {
        const float dockingRange = 24f;
        const int HealthPerIronOre = 10;
        stationEntityId = 0;
        repairedShipId = 0;
        repairResult = default;
        oreCost = 0;

        if (sender.IsBuilderMode)
        {
            message = "Ремонт отключён в приватной строительной комнате.";
            return false;
        }

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
            || ship is null
            || !IsOwnedBy(ship, sender.PlayerId)
            || !ship.TryGetComponent<TransformComponent>(out TransformComponent? shipTransform)
            || shipTransform is null
            || !ship.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
            || shipStructure is null
            || !sender.Runtime.Sectors.TryGetSector(ship.Id, out SectorId shipSector))
        {
            message = "Ремонт отклонён: активный корабль не найден или не принадлежит игроку.";
            return false;
        }

        if (!sender.Entities.TryGet(command.StationEntityId, out Entity? station)
            || station is null
            || !string.Equals(station.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)
            || !station.TryGetComponent<StationStorageComponent>(out StationStorageComponent? storage)
            || storage is null
            || !station.TryGetComponent<TransformComponent>(out TransformComponent? stationTransform)
            || stationTransform is null
            || !sender.Runtime.Sectors.TryGetSector(station.Id, out SectorId stationSector)
            || stationSector != shipSector)
        {
            message = "Станция не найдена в текущем секторе или не поддерживает ремонт.";
            return false;
        }

        if (!IsFinite(shipTransform.Position)
            || !IsFinite(stationTransform.Position)
            || Vector3.DistanceSquared(shipTransform.Position, stationTransform.Position) > dockingRange * dockingRange)
        {
            message = $"Станция вне дальности ремонта ({dockingRange:0} м).";
            return false;
        }

        if (!storage.Resources.TryGetValue(AsteroidComponent.DefaultResourceId, out int availableOre)
            || availableOre <= 0)
        {
            message = "В хранилище станции нет iron_ore для ремонта.";
            return false;
        }

        // Клиент не передаёт объём восстановления или стоимость. Одна единица руды
        // позволяет восстановить до десяти единиц обычной прочности.
        int healthBudget = (int)Math.Min(int.MaxValue, (long)availableOre * HealthPerIronOre);
        repairResult = shipStructure.Structure.RepairScalarDamage(healthBudget);
        if (repairResult.RestoredHealth <= 0)
        {
            message = repairResult.SkippedAdaptiveBlocks > 0
                ? $"Обычные блоки не повреждены. Пропущено adaptive voxel-блоков: {repairResult.SkippedAdaptiveBlocks}; их ремонт пока не поддерживается."
                : "Корабль уже исправен.";
            return false;
        }

        oreCost = (int)(((long)repairResult.RestoredHealth + HealthPerIronOre - 1) / HealthPerIronOre);
        int removedOre = storage.RemoveResource(AsteroidComponent.DefaultResourceId, oreCost);
        if (removedOre != oreCost)
            throw new InvalidOperationException("Содержимое станционного хранилища изменилось во время атомарного ремонта.");

        stationEntityId = station.Id;
        repairedShipId = ship.Id;
        message = $"Ремонт завершён: восстановлено {repairResult.RestoredHealth} ед. прочности в {repairResult.RepairedBlocks} блоках. " +
            $"Стоимость: {oreCost} iron_ore. Остаток хранилища: {storage.Resources.GetValueOrDefault(AsteroidComponent.DefaultResourceId)}/{storage.Capacity}.";
        if (repairResult.SkippedAdaptiveBlocks > 0)
            message += $" Adaptive voxel-блоков пропущено: {repairResult.SkippedAdaptiveBlocks}.";
        return true;
    }

    private void BroadcastSectorChat(ClientConnection sender, ClientChatMessage command)
    {
        var chatEvent = new ServerMessage(
            NetworkMessageTypes.ChatMessage,
            RequestId: command.RequestId,
            Message: command.Text.Trim(),
            SenderName: sender.DisplayName,
            SenderPlayerId: sender.PlayerId,
            SentAtUtc: DateTimeOffset.UtcNow);

        // Runtime отправителя задаёт границы сектора. Под блокировкой членство соединений
        // стабильно, поэтому каждый игрок сектора получает одно и то же авторитетное сообщение.
        lock (_simulationLock)
        {
            foreach (ClientConnection recipient in _connectionSnapshot)
            {
                if (!ReferenceEquals(recipient.Runtime, sender.Runtime))
                    continue;

                if (recipient.TryQueueSend(chatEvent))
                    continue;

                Console.WriteLine($"Отключение клиента {recipient.PlayerId}: переполнена очередь секторного чата.");
                recipient.Dispose();
            }
        }
    }

    private async Task ProcessDeveloperCommandAsync(
        ClientConnection sender,
        ClientDeveloperCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted;
        string message;

        bool localArenaCommand = _allowLocalArenaCollisionToggle
            && command.Command.StartsWith("arena_collision ", StringComparison.OrdinalIgnoreCase);
        if (!_developerPlayerIds.Contains(sender.PlayerId) && !localArenaCommand)
        {
            accepted = false;
            message = "Команда отклонена: для этого PlayerId не выдан доступ разработчика.";
        }
        else
        {
            lock (_simulationLock)
            {
                var context = new DeveloperCommandContext(
                    sender.PlayerId,
                    sender.IsBuilderMode,
                    sender.Runtime.Id == GalaxyRegistry.HomeSectorId,
                    sender.Runtime.Id,
                    sender.ControlledEntityId,
                    _clients.Count,
                    _sectorRuntimes.LoadedRuntimeCount,
                    _sectorRuntimes.ActiveRuntimeCount,
                    LastDynamicCollisionMetrics);

                accepted = TryExecuteDeveloperCommand(sender, command.Command, context, out message);
            }
        }

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command.RequestId,
            Accepted: accepted,
            Message: message,
            Revision: sender.Revision), cancellationToken);
    }

    private bool TryExecuteDeveloperCommand(
        ClientConnection sender,
        string commandLine,
        DeveloperCommandContext context,
        out string message)
    {
        message = "Некорректная developer-команда.";
        if (string.IsNullOrWhiteSpace(commandLine)
            || commandLine.Length > DeveloperCommandRegistry.MaximumCommandLength
            || commandLine.Any(char.IsControl))
            return false;

        string[] parts = commandLine.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        if (parts[0].Equals("arena_collision", StringComparison.OrdinalIgnoreCase))
        {
            if (!_allowLocalArenaCollisionToggle || parts.Length != 2
                || !context.IsHomeSector
                || !(parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                    || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase)))
            {
                message = "Использование: arena_collision on|off (только локальная игра в Home Sector).";
                return false;
            }

            bool enabled = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
            if (!sender.Runtime.SetDebugArenaCollisionEnabled(enabled))
            {
                message = "В этом секторе нет коллайдеров тестовой арены.";
                return false;
            }

            message = enabled ? "Коллизия тестовой арены включена." : "Коллизия тестовой арены отключена.";
            return true;
        }

        if (parts[0].Equals("spawnship", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length != 1)
            {
                message = "Использование: spawnship";
                return false;
            }

            return TrySpawnDeveloperShip(sender, context, out message);
        }

        if (parts[0].Equals("spawnasteroid", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length != 1)
            {
                message = "Использование: spawnasteroid";
                return false;
            }

            return TrySpawnDeveloperAsteroid(sender, context, out message);
        }

        if (parts[0].Equals("arena_reset", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length != 1)
            {
                message = "Использование: arena_reset";
                return false;
            }

            return TryResetDeveloperArena(sender, context, out message);
        }

        return _developerCommands.TryExecute(commandLine, context, out message);
    }

    private bool TrySpawnDeveloperShip(
        ClientConnection sender,
        DeveloperCommandContext context,
        out string message)
    {
        if (!context.IsHomeSector)
        {
            message = "Тестовый корабль можно создать только в Home Sector.";
            return false;
        }

        int existingTestEntities = sender.Entities
            .Query<DeveloperSpawnedEntityComponent>()
            .Take(MaximumDeveloperSpawnedEntitiesPerSector)
            .Count();
        if (existingTestEntities >= MaximumDeveloperSpawnedEntitiesPerSector)
        {
            message = $"Достигнут лимит временных тестовых сущностей ({MaximumDeveloperSpawnedEntitiesPerSector}). Выполните arena_reset.";
            return false;
        }

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? controlledShip)
            || controlledShip is null
            || !controlledShip.TryGetComponent<TransformComponent>(out TransformComponent? sourceTransform)
            || sourceTransform is null)
        {
            message = "Не удалось найти текущий корабль для размещения тестовой цели.";
            return false;
        }

        Quaternion rotation = sourceTransform.Rotation;
        float rotationLength = rotation.LengthSquared();
        if (!float.IsFinite(rotationLength) || rotationLength < 1e-8f
            || !IsFinite(sourceTransform.Position))
        {
            message = "Текущий корабль содержит некорректный Transform.";
            return false;
        }

        rotation = Quaternion.Normalize(rotation);
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, rotation);
        float forwardLength = forward.LengthSquared();
        if (!IsFinite(forward) || !float.IsFinite(forwardLength) || forwardLength < 1e-8f)
        {
            message = "Не удалось вычислить направление тестового корабля.";
            return false;
        }

        forward = Vector3.Normalize(forward);
        Entity testShip = sender.Entities.Spawn("ship_scout");
        try
        {
            testShip.Name = $"[DEV] Collision Test Ship {testShip.Id}";
            var structure = StarterShipFactory.Create(content.Blocks);
            testShip.SetComponent(new ShipStructureComponent(structure));
            testShip.AddComponent(new DeveloperSpawnedEntityComponent());

            TransformComponent transform = testShip.GetComponent<TransformComponent>();
            transform.Position = sourceTransform.Position + forward * 30f;
            transform.Rotation = rotation;

            PhysicsComponent physics = testShip.GetComponent<PhysicsComponent>();
            physics.SetMass(structure.Stats.TotalMass);
            physics.LinearVelocity = -forward * 10f;
            physics.AngularVelocity = Vector3.Zero;

            ShipControlComponent control = testShip.GetComponent<ShipControlComponent>();
            control.SetInput(ShipControlState.Neutral);

            sender.Runtime.Sectors.Register(testShip, sender.Runtime.Id);
        }
        catch
        {
            sender.Entities.Remove(testShip.Id);
            throw;
        }

        message = $"Создан тестовый корабль #{testShip.Id}: он движется к вашему кораблю для проверки столкновений.";
        return true;
    }

    private bool TrySpawnDeveloperAsteroid(
        ClientConnection sender,
        DeveloperCommandContext context,
        out string message)
    {
        if (!context.IsHomeSector)
        {
            message = "Тестовый астероид можно создать только в Home Sector.";
            return false;
        }

        int existingTestEntities = sender.Entities
            .Query<DeveloperSpawnedEntityComponent>()
            .Take(MaximumDeveloperSpawnedEntitiesPerSector)
            .Count();
        if (existingTestEntities >= MaximumDeveloperSpawnedEntitiesPerSector)
        {
            message = $"Достигнут лимит временных тестовых сущностей ({MaximumDeveloperSpawnedEntitiesPerSector}). Выполните arena_reset.";
            return false;
        }

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? controlledShip)
            || controlledShip is null
            || !controlledShip.TryGetComponent<TransformComponent>(out TransformComponent? sourceTransform)
            || sourceTransform is null)
        {
            message = "Не удалось найти текущий корабль для размещения тестового астероида.";
            return false;
        }

        Quaternion rotation = sourceTransform.Rotation;
        float rotationLength = rotation.LengthSquared();
        if (!float.IsFinite(rotationLength) || rotationLength < 1e-8f
            || !IsFinite(sourceTransform.Position))
        {
            message = "Текущий корабль содержит некорректный Transform.";
            return false;
        }

        rotation = Quaternion.Normalize(rotation);
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, rotation);
        float forwardLength = forward.LengthSquared();
        if (!IsFinite(forward) || !float.IsFinite(forwardLength) || forwardLength < 1e-8f)
        {
            message = "Не удалось вычислить направление тестового корабля.";
            return false;
        }

        forward = Vector3.Normalize(forward);
        Entity asteroid = sender.Entities.Spawn("asteroid_small");
        asteroid.SetComponent(new AsteroidComponent());
        try
        {
            asteroid.Name = $"[DEV] Collision Test Asteroid {asteroid.Id}";
            asteroid.AddComponent(new DeveloperSpawnedEntityComponent());

            TransformComponent transform = asteroid.GetComponent<TransformComponent>();
            transform.Position = sourceTransform.Position + forward * 22f;
            transform.Rotation = rotation;

            PhysicsComponent physics = asteroid.GetComponent<PhysicsComponent>();
            physics.LinearVelocity = -forward * 5f;
            physics.AngularVelocity = Vector3.Zero;

            sender.Runtime.Sectors.Register(asteroid, sender.Runtime.Id);
        }
        catch
        {
            sender.Entities.Remove(asteroid.Id);
            throw;
        }

        message = $"Создан тестовый астероид #{asteroid.Id}: он движется к вашему кораблю для проверки динамической коллизии.";
        return true;
    }

    private static bool TryResetDeveloperArena(
        ClientConnection sender,
        DeveloperCommandContext context,
        out string message)
    {
        if (!context.IsHomeSector)
        {
            message = "Сброс тестовых сущностей доступен только в Home Sector.";
            return false;
        }

        long[] spawnedIds = sender.Entities
            .Query<DeveloperSpawnedEntityComponent>()
            .Select(entity => entity.Id)
            .Order()
            .ToArray();

        foreach (long entityId in spawnedIds)
            sender.Entities.Remove(entityId);

        sender.Runtime.Sectors.Update(sender.Entities);
        message = spawnedIds.Length == 0
            ? "Тестовая арена уже чиста: временных сущностей нет."
            : $"Удалено временных тестовых сущностей: {spawnedIds.Length}.";
        return true;
    }

    private async Task ProcessCommandAsync(
        ClientConnection sender,
        ClientCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted;
        string message = "Команда не выполнена.";
        try
        {
            lock (_simulationLock)
            {
                accepted = sender.IsBuilderMode
                    ? sender.BuilderWorld.TryExecuteBuilderEdit(() =>
                        TryExecuteCommand(sender, command, out message))
                    : TryExecuteCommand(sender, command, out message);
            }
        }
        catch (ArgumentException exception)
        {
            // A malformed or numerically unstable client ray must reject that command,
            // not tear down the entire player's TCP session.
            accepted = false;
            message = "Команда отклонена: некорректная точка попадания.";
            Console.WriteLine($"Команда игрока отклонена из-за некорректных координат: {exception.Message}");
        }

        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        var result = new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision);

        await sender.SendAsync(result, cancellationToken);

        // Урон и его репликация уже выполнены атомарно внутри серверной операции попадания.
        // Остальные команды меняют личную верфь и получают обычный WorldDelta.
        if (accepted && command.Type != NetworkMessageTypes.DamageBlock)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessAsteroidMiningCommandAsync(
        ClientConnection sender,
        ClientAsteroidMiningCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted;
        string message;
        ServerMessage? cargoSnapshot;
        lock (_simulationLock)
        {
            accepted = TryExecuteAsteroidMiningCommand(sender, command, out message);
            cargoSnapshot = accepted ? CreateShipCargoSnapshot(sender) : null;
        }

        if (accepted)
            sender.Revision++;

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        // Полное состояние, а не приращение: повтор/потеря запроса не может задвоить ресурсы в HUD.
        if (cargoSnapshot is not null)
            await sender.SendAsync(cargoSnapshot, cancellationToken);
    }

    private bool TryExecuteAsteroidMiningCommand(
        ClientConnection sender,
        ClientAsteroidMiningCommand command,
        out string message)
    {
        const float miningRange = 24f;
        const int unitsPerCommand = 25;

        if (sender.IsBuilderMode)
        {
            message = "Добыча отключена в приватной строительной комнате.";
            return false;
        }

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? ship)
            || ship is null
            || !IsOwnedBy(ship, sender.PlayerId)
            || !ship.TryGetComponent<TransformComponent>(out TransformComponent? shipTransform)
            || shipTransform is null
            || !ship.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
            || shipStructure is null
            || !sender.Runtime.Sectors.TryGetSector(ship.Id, out SectorId shipSector))
        {
            message = "Добыча отклонена: активный корабль не найден или не принадлежит игроку.";
            return false;
        }

        // Добыча требует отдельный модуль: боевое оружие не должно подменять промышленное оборудование.
        if (!HasModule(shipStructure.Structure, MiningLaserPrototype))
        {
            message = "Добыча отклонена: на корабле нет добывающего лазерного модуля block_mining_laser.";
            return false;
        }

        if (!sender.Entities.TryGet(command.AsteroidEntityId, out Entity? asteroidEntity)
            || asteroidEntity is null
            || !asteroidEntity.TryGetComponent<AsteroidComponent>(out AsteroidComponent? asteroid)
            || asteroid is null
            || !asteroidEntity.TryGetComponent<TransformComponent>(out TransformComponent? asteroidTransform)
            || asteroidTransform is null
            || !sender.Runtime.Sectors.TryGetSector(asteroidEntity.Id, out SectorId asteroidSector)
            || asteroidSector != shipSector)
        {
            message = "Добыча отклонена: астероид не найден в текущем секторе или уже удалён.";
            return false;
        }

        if (!IsFinite(shipTransform.Position)
            || !IsFinite(asteroidTransform.Position)
            || Vector3.DistanceSquared(shipTransform.Position, asteroidTransform.Position) > miningRange * miningRange)
        {
            message = $"Астероид вне дальности добычи ({miningRange:0} м).";
            return false;
        }

        if (asteroid.RemainingReserve <= 0)
        {
            sender.Entities.Remove(asteroidEntity.Id);
            sender.Runtime.Sectors.RemoveEntity(asteroidEntity.Id);
            message = "Астероид истощён и удалён.";
            return false;
        }

        if (!ship.TryGetComponent<ShipCargoComponent>(out ShipCargoComponent? cargo) || cargo is null)
        {
            cargo = new ShipCargoComponent();
            ship.SetComponent(cargo);
        }

        int requestedUnits = Math.Min(unitsPerCommand, cargo.FreeCapacity);
        if (requestedUnits <= 0)
        {
            message = $"Грузовой отсек заполнен ({cargo.UsedCapacity}/{cargo.Capacity}).";
            return false;
        }

        int extracted = asteroid.Extract(requestedUnits);
        int acceptedUnits = cargo.AddResource(asteroid.ResourceId, extracted);
        if (acceptedUnits != extracted)
            throw new InvalidOperationException("Грузовой отсек изменился во время атомарной добычи.");

        bool depleted = asteroid.RemainingReserve == 0;
        if (depleted)
        {
            sender.Entities.Remove(asteroidEntity.Id);
            sender.Runtime.Sectors.RemoveEntity(asteroidEntity.Id);
        }

        string resourceName = asteroid.ResourceId switch
        {
            "iron_ore" => "железной руды",
            _ => asteroid.ResourceId
        };
        message = $"Добыто {acceptedUnits} ед. {resourceName}. Трюм: {cargo.UsedCapacity}/{cargo.Capacity}."
            + (depleted ? " Астероид полностью истощён и удалён." : $" Остаток астероида: {asteroid.RemainingReserve}/{asteroid.MaximumReserve}.");
        return acceptedUnits > 0;
    }

    private async Task ProcessBatchCommandAsync(
        ClientConnection sender,
        ClientBlockBatchCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Пакетное редактирование доступно только в строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteBatchCommand(sender.BuilderWorld, command, out message));
        }
        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        var result = new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision);

        await sender.SendAsync(result, cancellationToken);

        // Реплицируем пакетную операцию только владельцу его личной песочницы.
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessReplaceBlockTypesCommandAsync(
        ClientConnection sender,
        ClientReplaceBlockTypesCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Замена доступна только в личном строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode
                && command.IsValid
                && command.LegacyCells is not null
                && command.SpatialInstanceIds is not null)
            {
                accepted = sender.BuilderWorld.TryReplaceBlockTypes(
                    command.LegacyCells.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
                    command.SpatialInstanceIds,
                    command.ReplacementBlockId,
                    out message);
            }
            else if (!command.IsValid)
            {
                message = "Запрос замены содержит некорректное выделение или тип блока.";
            }
        }

        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        // Реплицируем результат замены только владельцу приватной строительной комнаты.
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessMirrorBlocksCommandAsync(
        ClientConnection sender,
        ClientBlockMirrorCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Зеркалирование доступно только в личном строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode && command.IsValid)
            {
                accepted = sender.BuilderWorld.TryMirrorBlocks(
                    command.LegacyCells!.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
                    command.SpatialInstanceIds!,
                    new Vector3(command.PlaneNormalX, command.PlaneNormalY, command.PlaneNormalZ),
                    command.PlaneOffset,
                    out message);
            }
            else if (!command.IsValid)
            {
                message = "Запрос зеркалирования содержит некорректное выделение или плоскость.";
            }
        }

        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        // Приватное преобразование реплицируется только владельцу Builder-комнаты.
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessMoveCommandAsync(
        ClientConnection sender,
        ClientBlockMoveCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Перенос доступен только в строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteMoveCommand(sender.BuilderWorld, command, out message));
        }
        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        var result = new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision);

        await sender.SendAsync(result, cancellationToken);
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessMixedMoveCommandAsync(
        ClientConnection sender,
        ClientMixedBlockMoveCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Смешанное перемещение доступно только в строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode && command.IsValid
                && command.LegacySources is not null
                && command.SpatialInstanceIds is not null)
            {
                var legacySources = command.LegacySources
                    .Select(cell => (cell.X, cell.Y, cell.Z))
                    .ToArray();
                var offset = new Vector3(command.DeltaX, command.DeltaY, command.DeltaZ);
                accepted = sender.BuilderWorld.TryMoveMixedBlocks(
                    legacySources,
                    command.SpatialInstanceIds,
                    offset);
                message = accepted
                    ? $"Смешанно перемещено блоков: {legacySources.Length + command.SpatialInstanceIds.Length}."
                    : "Смешанное перемещение отклонено: проверь границы, коллизии и связность всей конструкции.";
            }
        }

        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteMoveCommand(
        BlockStructure world,
        ClientBlockMoveCommand command,
        out string message)
    {
        message = "Некорректная команда переноса.";
        if (!command.IsValid || command.Sources is null)
            return false;

        var sources = command.Sources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        if (!world.TryMoveBlocks(sources, command.DeltaX, command.DeltaY, command.DeltaZ))
        {
            message = "Перенос отклонён: исходные блоки должны существовать, цель — быть свободной, а весь корабль — оставаться связанным с ядром.";
            return false;
        }

        message = $"Перемещено блоков: {sources.Length}.";
        return true;
    }

    private async Task ProcessRotateCommandAsync(
        ClientConnection sender,
        ClientBlockRotateCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Поворот доступен только в строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteRotateCommand(sender.BuilderWorld, command, out message));
        }
        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessMixedRotateCommandAsync(
        ClientConnection sender,
        ClientMixedBlockRotateCommand command,
        CancellationToken cancellationToken)
    {
        string message = "Смешанный поворот доступен только в строительном пространстве.";
        bool accepted = false;
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode && command.IsValid
                && command.LegacySources is not null
                && command.SpatialInstanceIds is not null)
            {
                var legacySources = command.LegacySources
                    .Select(cell => (cell.X, cell.Y, cell.Z))
                    .ToArray();
                var pivot = (command.Pivot.X, command.Pivot.Y, command.Pivot.Z);
                accepted = sender.BuilderWorld.TryRotateMixedBlocks(
                    legacySources,
                    command.SpatialInstanceIds,
                    pivot,
                    command.Axis,
                    command.QuarterTurns);
                message = accepted
                    ? $"Смешанно повернуто блоков: {legacySources.Length + command.SpatialInstanceIds.Length}."
                    : "Смешанный поворот отклонён: проверь pivot, коллизии и связность всей конструкции.";
            }
        }

        if (accepted)
            sender.Revision++;
        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);
        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteRotateCommand(
        BlockStructure world,
        ClientBlockRotateCommand command,
        out string message)
    {
        message = "Некорректная команда поворота.";
        if (!command.IsValid || command.Sources is null)
            return false;

        var sources = command.Sources
            .Select(cell => (cell.X, cell.Y, cell.Z))
            .ToArray();
        var pivot = (command.Pivot.X, command.Pivot.Y, command.Pivot.Z);
        if (!world.TryRotateBlocks(sources, pivot, command.Axis, command.QuarterTurns))
        {
            message = "Поворот отклонён: проверь границы сетки, свободное место и связность корабля с ядром.";
            return false;
        }

        message = $"Повернуто блоков: {sources.Length} ({command.Axis}, {command.QuarterTurns * 90}°).";
        return true;
    }

    private async Task ProcessBuilderHistoryCommandAsync(
        ClientConnection sender,
        ClientBuilderHistoryCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "История доступна только в личном строительном пространстве.";
        lock (_simulationLock)
        {
            if (command.IsValid && sender.IsBuilderMode)
            {
                accepted = command.Type == NetworkMessageTypes.UndoBuilderEdit
                    ? sender.BuilderWorld.UndoBuilderEdit()
                    : sender.BuilderWorld.RedoBuilderEdit();
                message = accepted
                    ? command.Type == NetworkMessageTypes.UndoBuilderEdit
                        ? "Последняя строительная операция отменена."
                        : "Строительная операция повторена."
                    : command.Type == NetworkMessageTypes.UndoBuilderEdit
                        ? "Нет доступных операций для отмены."
                        : "Нет доступных операций для повтора.";
            }

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessMixedPlaceCommandAsync(
        ClientConnection sender,
        ClientMixedBlockPlaceCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Смешанная вставка доступна только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode && command.IsValid
                && command.LegacyEdits is not null
                && command.SpatialPlacements is not null)
            {
                var spatialPlacements = new SpatialBlockPlacement[command.SpatialPlacements.Length];
                bool validPlacements = true;
                for (int i = 0; i < command.SpatialPlacements.Length; i++)
                {
                    if (command.SpatialPlacements[i].TryToPlacement(
                        sender.BuilderWorld.Registry, out spatialPlacements[i]))
                        continue;
                    validPlacements = false;
                    break;
                }

                if (validPlacements)
                {
                    var legacyPlacements = command.LegacyEdits
                        .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
                        .ToArray();
                    accepted = sender.BuilderWorld.TryPlaceMixedBlocks(
                        legacyPlacements,
                        spatialPlacements);
                }

                message = accepted
                    ? $"Смешанно размещено блоков: {command.LegacyEdits.Length + command.SpatialPlacements.Length}."
                    : "Смешанная вставка отклонена: проверь размеры, коллизии и связность всей группы.";
            }

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private async Task ProcessBlueprintImportBeginAsync(
        ClientConnection sender,
        ClientBlueprintImportBegin? command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        bool reserved = false;
        string message = "Некорректное начало передачи чертежа.";
        if (command is not null && command.IsValid)
        {
            if (!await _blueprintUploadSlots.WaitAsync(0, cancellationToken))
            {
                message = "Сервер уже принимает максимальное количество чертежей. Повторите попытку позже.";
            }
            else if (!sender.TryReserveBlueprintUploadSlot())
            {
                _blueprintUploadSlots.Release();
                message = "У этой сессии уже есть незавершённая передача чертежа.";
            }
            else
            {
                reserved = true;
                lock (_simulationLock)
                {
                    if (!sender.IsBuilderMode)
                        message = "Импорт чертежа доступен только в личной строительной комнате.";
                    else
                        accepted = sender.TryBeginBlueprintUpload(command, out message);
                }
            }
        }

        if (!accepted)
        {
            if (reserved)
                ReleaseBlueprintUploadSlot(sender);
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command?.RequestId ?? 0,
                Accepted: false,
                Message: message,
                Revision: sender.Revision), cancellationToken);
            return;
        }

        _ = ExpireBlueprintUploadAsync(sender, command!.RequestId, _shutdown.Token);
    }

    private async Task ExpireBlueprintUploadAsync(
        ClientConnection sender,
        long requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(46), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (!sender.TryExpireBlueprintUpload(requestId))
            return;

        ReleaseBlueprintUploadSlot(sender);
        if (!cancellationToken.IsCancellationRequested)
        {
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: requestId,
                Accepted: false,
                Message: "Передача чертежа истекла по таймауту. Начните предпросмотр заново.",
                Revision: sender.Revision), cancellationToken);
        }
    }

    private void ReleaseBlueprintUploadSlot(ClientConnection sender)
    {
        if (sender.TryReleaseBlueprintUploadSlot())
            _blueprintUploadSlots.Release();
    }

    private async Task ProcessBlueprintImportChunkAsync(
        ClientConnection sender,
        ClientBlueprintImportChunk? command,
        CancellationToken cancellationToken)
    {
        if (command is null || !command.IsValid)
        {
            if (command is not null)
                sender.CancelBlueprintImport(command.RequestId, token: null);
            if (!sender.HasBlueprintUpload)
                ReleaseBlueprintUploadSlot(sender);
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command?.RequestId ?? 0,
                Accepted: false,
                Message: "Передан некорректный фрагмент чертежа; начните предпросмотр заново.",
                Revision: sender.Revision), cancellationToken);
            return;
        }

        bool appended = sender.TryAppendBlueprintChunk(
            command,
            out byte[]? payload,
            out long expectedRevision,
            out string expectedSha256,
            out string appendError);
        if (!appended)
        {
            ReleaseBlueprintUploadSlot(sender);
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command.RequestId,
                Accepted: false,
                Message: appendError,
                Revision: sender.Revision), cancellationToken);
            return;
        }

        if (payload is null)
            return;

        ShipBlueprintDocument document;
        BlockStructure candidate;
        try
        {
            byte[] expectedHash = Convert.FromHexString(expectedSha256);
            byte[] actualHash = SHA256.HashData(payload);
            bool hashMatches = CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(actualHash);
            if (!hashMatches)
                throw new InvalidDataException("Контрольная сумма чертежа не совпала.");

            document = ShipBlueprintService.Deserialize(payload);
            candidate = await Task.Run(
                () => ShipBlueprintService.Restore(document, content.Blocks),
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is InvalidDataException
                or ArgumentException
                or InvalidOperationException
                or FormatException)
        {
            ReleaseBlueprintUploadSlot(sender);
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command.RequestId,
                Accepted: false,
                Message: $"Сервер отклонил чертёж: {exception.Message}",
                Revision: sender.Revision), cancellationToken);
            return;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }

        Guid token = Guid.NewGuid();
        StructureStats stats = candidate.Stats;
        string rejection = string.Empty;
        lock (_simulationLock)
        {
            if (!sender.IsBuilderMode)
                rejection = "Импорт чертежа доступен только в личной строительной комнате.";
            else if (sender.Revision != expectedRevision)
                rejection = "Верфь изменилась во время передачи. Обновите предпросмотр.";
            else
            {
                sender.SetBlueprintImportPreview(new ClientConnection.PendingBlueprintImport(
                    token,
                    expectedRevision,
                    candidate,
                    document.Name,
                    stats.BlockCount,
                    stats.TotalMass,
                    stats.BoundsSize,
                    DateTimeOffset.UtcNow.AddSeconds(90)));
            }
        }

        ReleaseBlueprintUploadSlot(sender);
        if (rejection.Length > 0)
        {
            await sender.SendAsync(new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command.RequestId,
                Accepted: false,
                Message: rejection,
                Revision: sender.Revision), cancellationToken);
            return;
        }

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command.RequestId,
            Accepted: true,
            Message: $"Сервер проверил чертёж «{document.Name}». Подтвердите замену личного корабля.",
            Revision: sender.Revision,
            BlueprintImportToken: token,
            BlueprintName: document.Name,
            BlueprintBlockCount: stats.BlockCount,
            BlueprintMass: stats.TotalMass,
            BlueprintBoundsX: stats.BoundsSize.X,
            BlueprintBoundsY: stats.BoundsSize.Y,
            BlueprintBoundsZ: stats.BoundsSize.Z), cancellationToken);
    }

    private async Task ProcessBlueprintImportCommitAsync(
        ClientConnection sender,
        ClientBlueprintImportCommit? command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Некорректное подтверждение импорта чертежа.";
        BlockStructure? previousWorld = null;
        BlockStructure? importedWorld = null;
        long previousRevision = 0;

        lock (_simulationLock)
        {
            if (command is null || !command.IsValid)
            {
                message = "Подтверждение импорта содержит некорректный токен.";
            }
            else if (!sender.TryGetBlueprintImportPreview(
                command.Token,
                command.ExpectedRevision,
                out ClientConnection.PendingBlueprintImport? preview,
                out message))
            {
                // Expired or stale previews are invalidated by the session.
            }
            else if (preview is null || !sender.IsBuilderMode)
            {
                message = "Импорт разрешён только в личной строительной комнате.";
            }
            else
            {
                previousWorld = sender.BuilderWorld;
                importedWorld = preview.Structure;
                previousRevision = sender.Revision;
                sender.ReplaceBuilderWorld(importedWorld);
                sender.ClearBlueprintImportPreview(preview.Token);
                sender.Revision++;
                accepted = true;
                message = $"Чертёж «{preview.Name}» применён к серверной личной верфи.";
            }
        }

        if (accepted && !await SaveBuilderRoomAsync(sender, cancellationToken))
        {
            lock (_simulationLock)
            {
                if (previousWorld is not null
                    && importedWorld is not null
                    && ReferenceEquals(sender.BuilderWorld, importedWorld)
                    && sender.Revision == previousRevision + 1)
                {
                    sender.ReplaceBuilderWorld(previousWorld);
                    sender.Revision = previousRevision;
                }
            }

            accepted = false;
            message = "Импорт отменён: сервер не смог надёжно сохранить личную верфь.";
        }

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command?.RequestId ?? 0,
            Accepted: accepted,
            Message: message,
            Revision: sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldSnapshot(sender), cancellationToken);
    }

    private async Task ProcessBlueprintImportCancelAsync(
        ClientConnection sender,
        ClientBlueprintImportCancel? command,
        CancellationToken cancellationToken)
    {
        bool hadUpload = sender.HasBlueprintUpload;
        bool cancelled = command is not null
            && command.IsValid
            && sender.CancelBlueprintImport(command.UploadRequestId, command.Token);
        if (hadUpload && !sender.HasBlueprintUpload)
            ReleaseBlueprintUploadSlot(sender);
        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            RequestId: command?.RequestId ?? 0,
            Accepted: cancelled,
            Message: cancelled
                ? "Предпросмотр импорта чертежа отменён."
                : "Активная передача или предпросмотр чертежа не найдены.",
            Revision: sender.Revision), cancellationToken);
    }

    private async Task ProcessSpatialPlaceCommandAsync(
        ClientConnection sender,
        ClientSpatialBlockPlaceCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Размещение свободных блоков доступно только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteSpatialPlaceCommand(sender.BuilderWorld, command, out message));

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteSpatialPlaceCommand(
        BlockStructure world,
        ClientSpatialBlockPlaceCommand command,
        out string message)
    {
        message = "Некорректная команда размещения свободных блоков.";
        if (!command.IsValid || command.Placements is null)
            return false;

        var placements = new SpatialBlockPlacement[command.Placements.Length];
        for (int i = 0; i < command.Placements.Length; i++)
        {
            if (!command.Placements[i].TryToPlacement(world.Registry, out placements[i]))
            {
                message = "Размещение отклонено: тип блока, размеры или ориентация недопустимы.";
                return false;
            }
        }

        if (!world.TryPlaceSpatialBlocks(placements, out long[] instanceIds))
        {
            message = "Размещение отклонено: блоки пересекаются, не соединяются с ядром или превышают лимиты структуры.";
            return false;
        }

        message = $"Размещено свободных блоков: {instanceIds.Length}.";
        return true;
    }

    private async Task ProcessSpatialResizeCommandAsync(
        ClientConnection sender,
        ClientSpatialBlockResizeCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Изменение размера свободного блока доступно только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteSpatialResizeCommand(sender.BuilderWorld, command, out message));

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteSpatialResizeCommand(
        BlockStructure world,
        ClientSpatialBlockResizeCommand command,
        out string message)
    {
        message = "Некорректная команда изменения размера свободного блока.";
        if (!command.IsValid
            || !BlockDimensions.TryCreate(
                new Vector3(command.SizeX, command.SizeY, command.SizeZ),
                out BlockDimensions dimensions))
            return false;

        if (!world.TryResizeSpatialBlock(command.InstanceId, dimensions, command.Face))
        {
            message = "Изменение размера отклонено: экземпляр не найден, грань недопустима, блок пересекает другие блоки или теряет связь с ядром.";
            return false;
        }

        message = $"Размер свободного блока {command.InstanceId} изменён.";
        return true;
    }

    private async Task ProcessSpatialRemoveCommandAsync(
        ClientConnection sender,
        ClientSpatialBlockRemoveCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Удаление свободных блоков доступно только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteSpatialRemoveCommand(sender.BuilderWorld, command, out message));

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteSpatialRemoveCommand(
        BlockStructure world,
        ClientSpatialBlockRemoveCommand command,
        out string message)
    {
        message = "Некорректная команда удаления свободных блоков.";
        if (!command.IsValid || command.InstanceIds is null)
            return false;

        int removed = world.RemoveSpatialBlocks(command.InstanceIds);
        if (removed == 0)
        {
            message = "Удаление отклонено: экземпляры не существуют, выбрано ядро/legacy-блок или структура потеряет допустимое состояние.";
            return false;
        }

        message = $"Удалено свободных блоков и отсоединённых частей: {removed}.";
        return true;
    }

    private async Task ProcessMixedRemoveCommandAsync(
        ClientConnection sender,
        ClientMixedBlockRemoveCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Удаление смешанной группы доступно только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(
                    () => TryExecuteMixedRemoveCommand(sender.BuilderWorld, command, out message));

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteMixedRemoveCommand(
        BlockStructure world,
        ClientMixedBlockRemoveCommand command,
        out string message)
    {
        message = "Некорректная команда смешанного удаления.";
        if (!command.IsValid || command.LegacyCells is null || command.SpatialInstanceIds is null)
            return false;

        int requestedCount = command.LegacyCells.Length + command.SpatialInstanceIds.Length;
        int removed = world.RemoveMixedBlocks(
            command.LegacyCells.Select(cell => (cell.X, cell.Y, cell.Z)).ToArray(),
            command.SpatialInstanceIds);
        if (removed < requestedCount)
        {
            message = "Удаление отклонено: выбранные экземпляры изменились или содержат ядро.";
            return false;
        }

        message = $"Удалено блоков: {removed}, включая отсоединённые части.";
        return true;
    }

    private async Task ProcessSpatialTransformCommandAsync(
        ClientConnection sender,
        ClientSpatialBlockTransformCommand command,
        CancellationToken cancellationToken)
    {
        bool accepted = false;
        string message = "Преобразование свободных блоков доступно только в строительном пространстве.";
        lock (_simulationLock)
        {
            if (sender.IsBuilderMode)
                accepted = sender.BuilderWorld.TryExecuteBuilderEdit(() => TryExecuteSpatialTransformCommand(sender.BuilderWorld, command, out message));

            if (accepted)
                sender.Revision++;
        }

        if (accepted && sender.IsBuilderMode && !await SaveBuilderRoomAsync(sender, cancellationToken))
            message += " ВНИМАНИЕ: немедленное сохранение не удалось; будет выполнена повторная попытка.";

        await sender.SendAsync(new ServerMessage(
            NetworkMessageTypes.CommandResult,
            command.RequestId,
            accepted,
            message,
            sender.Revision), cancellationToken);

        if (accepted)
            await sender.SendAsync(CreateWorldDelta(sender), cancellationToken);
    }

    private static bool TryExecuteSpatialTransformCommand(
        BlockStructure world,
        ClientSpatialBlockTransformCommand command,
        out string message)
    {
        message = "Некорректная команда преобразования свободных блоков.";
        if (!command.IsValid || command.InstanceIds is null)
            return false;

        bool accepted;
        if (command.Operation == SpatialBlockTransformKind.Move)
        {
            accepted = world.TryMoveSpatialBlocks(
                command.InstanceIds,
                new Vector3(command.X, command.Y, command.Z));
            message = accepted
                ? $"Перемещено свободных блоков: {command.InstanceIds.Length}."
                : "Перенос отклонён: проверь коллизии и контакт группы с остальной конструкцией.";
            return accepted;
        }

        Vector3 pivot = new(command.X, command.Y, command.Z);
        accepted = command.AngleRadians == 0f
            ? world.TryRotateSpatialBlocks(command.InstanceIds, pivot, command.Axis, command.QuarterTurns)
            : world.TryRotateSpatialBlocks(command.InstanceIds, pivot, command.Axis, command.AngleRadians);
        float angleDegrees = command.AngleRadians == 0f
            ? command.QuarterTurns * 90f
            : command.AngleRadians * (180f / MathF.PI);
        message = accepted
            ? $"Повернуто свободных блоков: {command.InstanceIds.Length} ({command.Axis}, {angleDegrees:0.##}°)."
            : "Поворот отклонён: проверь коллизии и связность корабля с ядром.";
        return accepted;
    }

    private bool TryExecuteBatchCommand(
        BlockStructure world,
        ClientBlockBatchCommand command,
        out string message)
    {
        message = "Неизвестный тип пакетной команды.";
        if (!command.IsValid || command.Edits is null)
        {
            message = "Некорректная пакетная команда редактора.";
            return false;
        }

        BlockEdit[] edits = command.Edits;
        bool remove = edits[0].BlockId == 0;
        var positions = new List<(int X, int Y, int Z)>(edits.Length);
        var unique = new HashSet<(int X, int Y, int Z)>();

        foreach (BlockEdit edit in edits)
        {
            var position = (edit.X, edit.Y, edit.Z);
            if (!world.Grid.IsInside(edit.X, edit.Y, edit.Z) || !unique.Add(position))
            {
                message = "Пакет содержит координаты вне сетки или повторяющиеся ячейки.";
                return false;
            }

            var current = world.Grid.GetBlock(edit.X, edit.Y, edit.Z);
            if (remove)
            {
                if (current.IsAir || world.Registry.Find(current.Id)?.IsCore == true)
                {
                    message = "Удаление отклонено: одна из ячеек пуста или содержит ядро корабля.";
                    return false;
                }
            }
            else
            {
                var definition = world.Registry.Find(edit.BlockId);
                if (!current.IsAir || definition is null || !definition.Buildable)
                {
                    message = "Вставка отклонена: ячейка занята или тип блока недоступен для стройки.";
                    return false;
                }
            }

            positions.Add(position);
        }

        if (remove)
        {
            int removed = world.RemoveBlocks(positions, notifyDestroyed: false);
            if (removed != edits.Length)
            {
                message = "Удаление отклонено: состояние песочницы изменилось.";
                return false;
            }

            BlockConnectivitySystem.DestroyDisconnected(world);
            message = $"Удалено блоков: {removed}.";
            return true;
        }

        BlockConnectivitySystem.DestroyDisconnected(world);
        var placements = edits
            .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
            .ToArray();

        if (!world.TryPlaceBlocks(placements))
        {
            message = "Вставка отклонена: группа должна помещаться в пустые ячейки и соединяться с ядром.";
            return false;
        }

        message = $"Вставлено блоков: {placements.Length}.";
        return true;
    }

    private bool TryExecuteCommand(
        ClientConnection sender,
        ClientCommand command,
        out string message)
    {
        message = "Неизвестный тип команды.";
        bool isDamage = command.Type == NetworkMessageTypes.DamageBlock;
        if (isDamage == sender.IsBuilderMode)
        {
            message = sender.IsBuilderMode
                ? "Урон отключён в строительном пространстве."
                : "Строительные команды доступны только в строительном пространстве.";
            return false;
        }

        BlockStructure world = sender.World;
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

        if (command.Type == NetworkMessageTypes.DamageBlock)
        {
            // Origin клиента используется только как sanity check. Фактическое начало луча
            // берётся из Transform принадлежащего игроку корабля, чтобы нельзя было стрелять
            // из произвольной точки мира.
            return TryApplyShipWeaponHit(
                sender,
                origin,
                Vector3.Normalize(direction),
                out message);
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

            message = "Блок установлен в личной песочнице.";
            return true;
        }

        if (command.Type == NetworkMessageTypes.RemoveBlock)
        {
            if (!BlockConnectivitySystem.TryRemove(world, origin, direction, BuildReach, out _))
            {
                message = "Сервер отклонил удаление: под прицелом нет доступного блока.";
                return false;
            }

            message = "Блок удалён из личной песочницы.";
            return true;
        }

        return false;
    }

    private bool TryApplyShipWeaponHit(
        ClientConnection sender,
        Vector3 clientRayOrigin,
        Vector3 worldDirection,
        out string message)
    {

        if (!sender.Entities.TryGet(sender.ControlledEntityId, out Entity? shooter)
            || shooter is null
            || !IsOwnedBy(shooter, sender.PlayerId)
            || !shooter.TryGetComponent<TransformComponent>(out TransformComponent? shooterTransform)
            || shooterTransform is null
            || !shooter.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shooterStructure)
            || shooterStructure is null)
        {
            message = "Выстрел отклонён: сервер не нашёл ваш активный корабль.";
            return false;
        }

        if (!HasModule(shooterStructure.Structure, WeaponPrototype))
        {
            message = "Выстрел отклонён: на корабле нет установленного оружия.";
            return false;
        }

        if (!IsFinite(clientRayOrigin)
            || Vector3.DistanceSquared(clientRayOrigin, shooterTransform.Position) > 2_500f
            || !IsFinite(worldDirection)
            || worldDirection.LengthSquared() < 1e-8f
            || !sender.Runtime.Sectors.TryGetSector(shooter.Id, out SectorId shooterSector))
        {
            message = "Выстрел отклонён: некорректное направление или положение прицела.";
            return false;
        }

        // Камера может находиться позади корабля, но не определяет точку появления выстрела.
        Vector3 authoritativeOrigin = shooterTransform.Position;
        worldDirection = Vector3.Normalize(worldDirection);

        Entity? bestTarget = null;
        ClientConnection? bestTargetOwner = null;
        ShipStructureComponent? bestStructure = null;
        Vector3 bestLocalOrigin = default;
        Vector3 bestLocalDirection = default;
        float bestLocalReach = 0f;
        float bestDistance = float.PositiveInfinity;

        foreach (Entity candidate in sender.Entities.Query<TransformComponent, ShipStructureComponent>())
        {
            if (candidate.Id == shooter.Id
                || !sender.Runtime.Sectors.TryGetSector(candidate.Id, out SectorId candidateSector)
                || candidateSector != shooterSector
                || !candidate.TryGetComponent<TransformComponent>(out TransformComponent? targetTransform)
                || targetTransform is null
                || !candidate.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? targetStructure)
                || targetStructure is null)
            {
                continue;
            }

            // Не позволяем атаковать корабль игрока, который сейчас находится в приватной верфи.
            ClientConnection? targetOwner = _clients.Values.FirstOrDefault(connection =>
                ReferenceEquals(connection.Runtime, sender.Runtime)
                && connection.ControlledEntityId == candidate.Id);
            if (targetOwner?.IsBuilderMode == true)
                continue;

            Matrix4x4 targetWorld =
                Matrix4x4.CreateScale(targetTransform.Scale)
                * Matrix4x4.CreateFromQuaternion(targetTransform.Rotation)
                * Matrix4x4.CreateTranslation(targetTransform.Position);
            if (!Matrix4x4.Invert(targetWorld, out Matrix4x4 inverseTargetWorld))
                continue;

            Vector3 localOrigin = Vector3.Transform(authoritativeOrigin, inverseTargetWorld);
            Vector3 localDirectionRaw = Vector3.TransformNormal(worldDirection, inverseTargetWorld);
            float localDirectionLength = localDirectionRaw.Length();
            if (!IsFinite(localOrigin)
                || !IsFinite(localDirectionRaw)
                || !float.IsFinite(localDirectionLength)
                || localDirectionLength < 1e-8f)
            {
                continue;
            }

            Vector3 localDirection = localDirectionRaw / localDirectionLength;
            float localReach = WeaponRange * localDirectionLength;
            if (!targetStructure.Structure.Raycast(
                localOrigin, localDirection, localReach, out BlockRaycastHit hit))
            {
                continue;
            }

            Vector3 worldHitPoint = Vector3.Transform(hit.Point, targetWorld);
            float worldDistance = Vector3.Distance(authoritativeOrigin, worldHitPoint);
            if (!float.IsFinite(worldDistance)
                || worldDistance < 0f
                || worldDistance > WeaponRange
                || worldDistance >= bestDistance)
            {
                continue;
            }

            bestTarget = candidate;
            bestStructure = targetStructure;
            bestLocalOrigin = localOrigin;
            bestLocalDirection = localDirection;
            bestLocalReach = localReach;
            bestDistance = worldDistance;
            bestTargetOwner = targetOwner;
        }

        if (bestTarget is null || bestStructure is null)
        {
            message = "Промах: в пределах дальности нет корабля на линии огня.";
            return false;
        }

        DamageOutcome outcome = BlockConnectivitySystem.DamageBlockFromRayScalar(
            bestStructure.Structure,
            bestLocalOrigin,
            bestLocalDirection,
            bestLocalReach,
            WeaponDamage,
            out BlockRaycastHit damagedHit);
        if (outcome == DamageOutcome.None)
        {
            message = "Выстрел не нанёс урон: цель изменилась до применения попадания.";
            return false;
        }

        // Применение урона, обновление локальной геометрии владельца и репликация чужой
        // конструкции выполняются в одной секции simulation lock. Это исключает окно,
        // в котором серверное состояние уже изменено, а клиенты ещё не получили результат.
        if (bestTargetOwner is not null)
        {
            ServerMessage ownerDelta = CreateWorldDelta(bestTargetOwner);
            if (!bestTargetOwner.TryQueueSend(ownerDelta))
            {
                Console.WriteLine($"Не удалось передать урон владельцу корабля #{bestTarget.Id}: очередь переполнена.");
                bestTargetOwner.Dispose();
            }
        }

        bool targetShipDestroyed = bestStructure.Structure.IsDestroyed;
        if (targetShipDestroyed)
            sender.Runtime.Sectors.RemoveEntity(bestTarget.Id);

        int replicatedClients = targetShipDestroyed
            ? 0
            : BroadcastDamagedShipSnapshot(sender.Runtime, bestTarget, bestTargetOwner);
        if (targetShipDestroyed && bestTargetOwner is not null)
        {
            var destroyedNotice = new ServerMessage(
                NetworkMessageTypes.CommandResult,
                Accepted: true,
                Message: "Ваш корабль уничтожен. Нажмите B, чтобы открыть личную верфь и опубликовать новый корпус.");
            if (!bestTargetOwner.TryQueueSend(destroyedNotice))
            {
                Console.WriteLine($"Не удалось уведомить владельца об уничтожении корабля #{bestTarget.Id}: очередь переполнена.");
                bestTargetOwner.Dispose();
            }
        }

        Block afterDamage = bestStructure.Structure.Grid.GetBlock(damagedHit.X, damagedHit.Y, damagedHit.Z);
        ushort previousHealth = damagedHit.Block.Health;
        ushort currentHealth = afterDamage.IsAir ? (ushort)0 : afterDamage.Health;

        BlockDefinition? definition = bestStructure.Structure.Registry.Find(damagedHit.Block.Id);
        string hitMessage = outcome == DamageOutcome.Destroyed
            ? $"Попадание в корабль #{bestTarget.Id}: уничтожен блок «{definition?.Name ?? "неизвестный блок"}»."
            : $"Попадание в корабль #{bestTarget.Id}: повреждён блок «{definition?.Name ?? "неизвестный блок"}».";
        message = $"{hitMessage} Прочность {previousHealth} → {currentHealth}; обновление поставлено в очередь {replicatedClients} клиентам.";
        return true;
    }

    private static bool HasModule(BlockStructure structure, string prototypeId)
    {
        if (!structure.Registry.TryGet(prototypeId, out BlockDefinition module))
            return false;

        for (int z = 0; z < structure.Grid.SizeZ; z++)
        for (int y = 0; y < structure.Grid.SizeY; y++)
        for (int x = 0; x < structure.Grid.SizeX; x++)
        {
            if (structure.Grid.GetBlock(x, y, z).Id == module.Id)
                return true;
        }

        return structure.EnumerateSpatialBlocks().Any(block => block.Block.Id == module.Id);
    }

    private ServerMessage CreateEntitySnapshot(
        ClientConnection connection,
        SectorManager sectors)
    {
        var states = new List<EntityTransformState>();
        SectorId? controlledSectorId = null;
        SectorCoordinates? controlledSectorCoordinates = null;
        if (sectors.TryGetSector(connection.ControlledEntityId, out SectorId sectorId)
            && _galaxy.TryGet(sectorId, out SectorDescriptor? sector)
            && sector is not null)
        {
            controlledSectorId = sectorId;
            controlledSectorCoordinates = sector.Coordinates;
            foreach (long entityId in sectors.GetEntityIds(sectorId))
            {
                if (connection.Entities.TryGet(entityId, out Entity? entity)
                    && entity is not null
                    && IsVisibleToConnection(connection, entity)
                    && TryCreateEntityState(entity, out EntityTransformState state))
                {
                    states.Add(state);
                }
            }
        }

        connection.LastSentEntityStates.Clear();
        connection.KnownStationStorageEntityIds.Clear();
        foreach (EntityTransformState state in states)
        {
            connection.LastSentEntityStates.Add(state.EntityId, state);
        }

        RemoteShipState[] remoteShips = CreateRemoteShipSnapshots(connection, sectors);
        connection.LastSentRemoteShipStates.Clear();
        foreach (RemoteShipState remoteShip in remoteShips)
            connection.LastSentRemoteShipStates[remoteShip.EntityId] = remoteShip;

        connection.EntityRevision++;
        return new ServerMessage(
            NetworkMessageTypes.EntitySnapshot,
            EntityRevision: connection.EntityRevision,
            Entities: states.ToArray(),
            RemovedEntityIds: Array.Empty<long>(),
            ControlledEntityId: connection.ControlledEntityId,
            RemoteShips: remoteShips,
            ControlledSectorId: controlledSectorId,
            ControlledSectorCoordinates: controlledSectorCoordinates);
    }

    /// <summary>Создаёт полное состояние трюма только для аутентифицированного владельца корабля.</summary>
    private static ServerMessage? CreateShipCargoSnapshot(ClientConnection connection)
    {
        if (!connection.Entities.TryGet(connection.ControlledEntityId, out Entity? ship)
            || ship is null
            || !IsOwnedBy(ship, connection.PlayerId)
            || !ship.TryGetComponent<ShipCargoComponent>(out ShipCargoComponent? cargo)
            || cargo is null)
        {
            return null;
        }

        var state = new ShipCargoState(
            ship.Id,
            cargo.Capacity,
            cargo.Resources
                .Select(resource => new CargoResourceState(resource.Key, resource.Value))
                .ToArray());
        return new ServerMessage(NetworkMessageTypes.ShipCargoSnapshot, Cargo: state);
    }

    private void QueueNewStationStorageSnapshots(ClientConnection connection)
    {
        if (connection.IsBuilderMode)
            return;

        foreach (EntityTransformState state in connection.LastSentEntityStates.Values)
        {
            if (!string.Equals(state.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)
                || !connection.KnownStationStorageEntityIds.Add(state.EntityId))
            {
                continue;
            }

            ServerMessage? snapshot = CreateStationStorageSnapshot(connection.Entities, state.EntityId);
            if (snapshot is null)
            {
                connection.KnownStationStorageEntityIds.Remove(state.EntityId);
                continue;
            }

            if (!connection.TryQueueSend(snapshot))
            {
                connection.KnownStationStorageEntityIds.Remove(state.EntityId);
                Console.WriteLine($"Клиент отключён: очередь снимка хранилища станции #{state.EntityId} переполнена.");
                connection.Dispose();
                return;
            }
        }
    }

    private void BroadcastStationStorageSnapshot(SectorRuntime runtime, long stationEntityId)
    {
        // Снимок формируется из текущего состояния и ставится в очереди под той же блокировкой,
        // что и мутации хранилища: параллельные доставки не могут разослать снимки в обратном порядке.
        lock (_simulationLock)
        {
            ServerMessage? snapshot = CreateStationStorageSnapshot(runtime.Entities, stationEntityId);
            if (snapshot is null)
                return;

            foreach (ClientConnection recipient in _connectionSnapshot)
            {
                if (recipient.IsBuilderMode || !ReferenceEquals(recipient.Runtime, runtime))
                    continue;

                if (recipient.TryQueueSend(snapshot))
                    continue;

                Console.WriteLine($"Клиент отключён: очередь обновления хранилища станции переполнена ({recipient.PlayerId}).");
                recipient.Dispose();
            }
        }
    }

    private static ServerMessage? CreateStationStorageSnapshot(
        EntityManager entities,
        long stationEntityId)
    {
        if (!entities.TryGet(stationEntityId, out Entity? station)
            || station is null
            || !string.Equals(station.PrototypeId, "station_mining_outpost", StringComparison.Ordinal)
            || !station.TryGetComponent<StationStorageComponent>(out StationStorageComponent? storage)
            || storage is null)
        {
            return null;
        }

        var state = new StationStorageState(
            station.Id,
            storage.Capacity,
            storage.Resources
                .Select(resource => new CargoResourceState(resource.Key, resource.Value))
                .ToArray());
        return new ServerMessage(NetworkMessageTypes.StationStorageSnapshot, StationStorage: state);
    }

    private ServerMessage? CreateEntityDelta(
        ClientConnection connection,
        SectorManager sectors)
    {
        var changed = new List<EntityTransformState>();
        var newlyAddedIds = new HashSet<long>();
        var activeIds = new HashSet<long>();
        var geometryDeltas = new List<RemoteShipGeometryDelta>();
        var refreshedShips = new List<RemoteShipState>();

        if (sectors.TryGetSector(connection.ControlledEntityId, out SectorId sector))
        {
            foreach (long entityId in sectors.GetEntityIds(sector))
            {
                if (!connection.Entities.TryGet(entityId, out Entity? entity)
                    || entity is null
                    || !IsVisibleToConnection(connection, entity)
                    || !TryCreateEntityState(entity, out EntityTransformState state))
                {
                    continue;
                }

                activeIds.Add(state.EntityId);
                if (!connection.LastSentEntityStates.TryGetValue(state.EntityId, out EntityTransformState previous))
                {
                    changed.Add(state);
                    newlyAddedIds.Add(state.EntityId);
                    connection.LastSentEntityStates[state.EntityId] = state;
                }
                else if (previous != state)
                {
                    changed.Add(state);
                    connection.LastSentEntityStates[state.EntityId] = state;
                }

                if (!newlyAddedIds.Contains(state.EntityId)
                    && !IsShipPublishing(connection.Runtime, state.EntityId)
                    && entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? structure)
                    && structure is not null
                    && connection.LastSentRemoteShipStates.TryGetValue(state.EntityId, out RemoteShipState? previousShip)
                    && structure.Structure.GeometryRevision != previousShip.GeometryRevision)
                {
                    RemoteShipState? currentShip = TryCreateRemoteShipSnapshot(entity);
                    if (currentShip is not null)
                    {
                        RemoteShipGeometryDelta? geometryDelta = CreateRemoteShipGeometryDelta(previousShip, currentShip);
                        if (geometryDelta is not null)
                        {
                            geometryDeltas.Add(geometryDelta);
                            currentShip = currentShip with { GeometryRevision = geometryDelta.GeometryRevision };
                        }
                        else
                        {
                            // Нельзя молча продвинуть серверную базу: клиент не узнает новую геометрию
                            // (например, после изменения размеров сетки) и следующая delta не совпадёт.
                            refreshedShips.Add(currentShip);
                        }
                        connection.LastSentRemoteShipStates[state.EntityId] = currentShip;
                    }
                }
            }
        }

        var removed = new List<long>();
        foreach (long entityId in connection.LastSentEntityStates.Keys)
        {
            if (!activeIds.Contains(entityId))
                removed.Add(entityId);
        }

        foreach (long entityId in removed)
        {
            connection.LastSentEntityStates.Remove(entityId);
            connection.LastSentRemoteShipStates.Remove(entityId);
            connection.KnownStationStorageEntityIds.Remove(entityId);
        }

        RemoteShipState[] newlyAddedShips =
            CreateRemoteShipSnapshotsForIds(newlyAddedIds, connection, sectors);
        foreach (RemoteShipState remoteShip in newlyAddedShips)
            connection.LastSentRemoteShipStates[remoteShip.EntityId] = remoteShip;

        if (changed.Count == 0 && removed.Count == 0
            && newlyAddedShips.Length == 0 && geometryDeltas.Count == 0 && refreshedShips.Count == 0)
            return null;

        connection.EntityRevision++;
        return new ServerMessage(
            NetworkMessageTypes.EntityDelta,
            EntityRevision: connection.EntityRevision,
            Entities: changed.ToArray(),
            RemovedEntityIds: removed.ToArray(),
            RemoteShips: newlyAddedShips.Concat(refreshedShips).ToArray(),
            RemoteShipDeltas: geometryDeltas.ToArray());
    }

    private void BroadcastRemoteShipGeometry(ClientConnection owner)
    {
        if (!owner.Entities.TryGet(owner.ControlledEntityId, out Entity? ship) || ship is null)
            return;

        BroadcastRemoteShipGeometry(owner.Runtime, ship, owner);
    }

    private void BroadcastRemoteShipGeometry(
        SectorRuntime runtime,
        Entity ship,
        ClientConnection? excludedRecipient)
    {
        RemoteShipState? snapshot = TryCreateRemoteShipSnapshot(ship);
        if (snapshot is null)
            return;

        lock (_simulationLock)
        {
            if (!runtime.Sectors.TryGetSector(ship.Id, out SectorId shipSector))
                return;

            foreach (ClientConnection recipient in _clients.Values)
            {
                if (ReferenceEquals(recipient, excludedRecipient)
                    || !ReferenceEquals(recipient.Runtime, runtime)
                    || !recipient.Runtime.Sectors.TryGetSector(recipient.ControlledEntityId, out SectorId recipientSector)
                    || recipientSector != shipSector)
                {
                    continue;
                }

                RemoteShipState recipientSnapshot = snapshot;
                ServerMessage update;
                if (recipient.LastSentRemoteShipStates.TryGetValue(recipientSnapshot.EntityId, out RemoteShipState? previous))
                {
                    RemoteShipGeometryDelta? delta = CreateRemoteShipGeometryDelta(previous, recipientSnapshot);
                    if (delta is not null)
                    {
                        recipientSnapshot = recipientSnapshot with { GeometryRevision = delta.GeometryRevision };
                        recipient.LastSentRemoteShipStates[recipientSnapshot.EntityId] = recipientSnapshot;
                        update = new ServerMessage(
                            NetworkMessageTypes.EntityDelta,
                            EntityRevision: ++recipient.EntityRevision,
                            Entities: Array.Empty<EntityTransformState>(),
                            RemovedEntityIds: Array.Empty<long>(),
                            RemoteShipDeltas: [delta]);
                    }
                    else
                    {
                        // При невозможности построить delta (например, изменились размеры сетки)
                        // отправляем цельный snapshot и синхронизируем baseline.
                        recipient.LastSentRemoteShipStates[recipientSnapshot.EntityId] = recipientSnapshot;
                        update = new ServerMessage(
                            NetworkMessageTypes.EntityDelta,
                            EntityRevision: ++recipient.EntityRevision,
                            Entities: Array.Empty<EntityTransformState>(),
                            RemovedEntityIds: Array.Empty<long>(),
                            RemoteShips: [recipientSnapshot]);
                    }
                }
                else
                {
                    recipient.LastSentRemoteShipStates[recipientSnapshot.EntityId] = recipientSnapshot;
                    update = new ServerMessage(
                        NetworkMessageTypes.EntityDelta,
                        EntityRevision: ++recipient.EntityRevision,
                        Entities: Array.Empty<EntityTransformState>(),
                        RemovedEntityIds: Array.Empty<long>(),
                        RemoteShips: [recipientSnapshot]);
                }

                if (!recipient.TryQueueSend(update))
                {
                    Console.WriteLine("Не удалось передать обновлённую геометрию корабля клиенту: очередь переполнена.");
                    recipient.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Рассылает полное актуальное состояние повреждённого корабля всем участникам сектора,
    /// кроме владельца: владелец получает свой WorldDelta. Это намеренно надёжный путь для
    /// боевого урона в первой альфе; компактные геометрические deltas остаются для обычной синхронизации.
    /// </summary>
    private int BroadcastDamagedShipSnapshot(
        SectorRuntime runtime,
        Entity ship,
        ClientConnection? excludedRecipient)
    {
        RemoteShipState? snapshot = TryCreateRemoteShipSnapshot(ship);
        if (snapshot is null)
        {
            Console.WriteLine($"Не удалось создать боевой snapshot корабля #{ship.Id}: пустая или слишком большая конструкция.");
            return 0;
        }

        int queuedRecipients = 0;
        int skippedRecipients = 0;
        SectorId shipSector;
        lock (_simulationLock)
        {
            if (!runtime.Sectors.TryGetSector(ship.Id, out shipSector))
            {
                Console.WriteLine($"Боевой snapshot корабля #{ship.Id} не отправлен: сущность отсутствует в SectorManager.");
                return 0;
            }

            foreach (ClientConnection recipient in _clients.Values)
            {
                if (ReferenceEquals(recipient, excludedRecipient)
                    || !ReferenceEquals(recipient.Runtime, runtime)
                    || !recipient.Runtime.Sectors.TryGetSector(recipient.ControlledEntityId, out SectorId recipientSector)
                    || recipientSector != shipSector)
                {
                    skippedRecipients++;
                    continue;
                }

                long nextGeometryRevision =
                    recipient.LastSentRemoteShipStates.TryGetValue(ship.Id, out RemoteShipState? previous)
                        ? Math.Max(snapshot.GeometryRevision, checked(previous.GeometryRevision + 1))
                        : Math.Max(1L, snapshot.GeometryRevision);

                RemoteShipState recipientSnapshot =
                    snapshot with { GeometryRevision = nextGeometryRevision };
                recipient.LastSentRemoteShipStates[ship.Id] = recipientSnapshot;

                var update = new ServerMessage(
                    NetworkMessageTypes.EntityDelta,
                    EntityRevision: ++recipient.EntityRevision,
                    Entities: Array.Empty<EntityTransformState>(),
                    RemovedEntityIds: Array.Empty<long>(),
                    RemoteShips: [recipientSnapshot]);

                if (!recipient.TryQueueSend(update))
                {
                    Console.WriteLine($"Не удалось передать повреждённый корабль #{ship.Id} клиенту PlayerId={recipient.PlayerId}: очередь переполнена.");
                    recipient.Dispose();
                }
                else
                {
                    queuedRecipients++;
                }
            }
        }

        Console.WriteLine(
            $"Боевой snapshot корабля #{ship.Id}: сектор={shipSector}, " +
            $"получателей поставлено в очередь={queuedRecipients}, пропущено={skippedRecipients}.");
        return queuedRecipients;
    }

    /// <summary>
    /// Возвращает полный snapshot только для корабля, который сейчас находится в том же секторе,
    /// что и запрашивающий клиент. Одновременно перезапускает per-client delta baseline.
    /// </summary>
    private void ProcessRemoteShipSnapshotRequest(
        ClientConnection sender,
        ClientRemoteShipSnapshotRequest request)
    {
        string rejection = "Запрошенный корабль больше не виден в текущем секторе.";
        bool queued = false;

        lock (_simulationLock)
        {
            if (sender.Runtime.Sectors.TryGetSector(sender.ControlledEntityId, out SectorId currentSector)
                && sender.Runtime.Sectors.TryGetSector(request.EntityId, out SectorId requestedSector)
                && currentSector == requestedSector
                && sender.Entities.TryGet(request.EntityId, out Entity? entity)
                && entity is not null)
            {
                RemoteShipState? snapshot = TryCreateRemoteShipSnapshot(entity);
                if (snapshot is not null)
                {
                    sender.LastSentRemoteShipStates[request.EntityId] = snapshot;
                    queued = sender.TryQueueSend(new ServerMessage(
                        NetworkMessageTypes.RemoteShipSnapshot,
                        RequestId: request.RequestId,
                        RemoteShips: [snapshot]));
                }
                else
                {
                    rejection = "Сервер не смог построить snapshot геометрии этого корабля.";
                }
            }

            if (!queued)
            {
                queued = sender.TryQueueSend(new ServerMessage(
                    NetworkMessageTypes.CommandResult,
                    RequestId: request.RequestId,
                    Accepted: false,
                    Message: rejection));
            }
        }

        if (!queued)
            sender.Dispose();
    }

    private static RemoteShipGeometryDelta? CreateRemoteShipGeometryDelta(
        RemoteShipState previous,
        RemoteShipState current)
    {
        if (previous.EntityId != current.EntityId
            || previous.SizeX != current.SizeX
            || previous.SizeY != current.SizeY
            || previous.SizeZ != current.SizeZ)
            return null;

        var previousBlocks = previous.Blocks.ToDictionary(block => (block.X, block.Y, block.Z));
        var currentBlocks = current.Blocks.ToDictionary(block => (block.X, block.Y, block.Z));
        var blockChanges = new List<BlockState>();
        foreach (BlockState block in current.Blocks)
            if (!previousBlocks.TryGetValue((block.X, block.Y, block.Z), out BlockState old) || old != block)
                blockChanges.Add(block);
        foreach (BlockState block in previous.Blocks)
            if (!currentBlocks.ContainsKey((block.X, block.Y, block.Z)))
                blockChanges.Add(new BlockState(block.X, block.Y, block.Z, 0, 0));

        var previousSpatial = (previous.SpatialBlocks ?? []).ToDictionary(block => block.InstanceId);
        var currentSpatial = (current.SpatialBlocks ?? []).ToDictionary(block => block.InstanceId);
        SpatialBlockState[] spatialChanges = currentSpatial.Values
            .Where(block => !previousSpatial.TryGetValue(block.InstanceId, out SpatialBlockState old) || old != block)
            .OrderBy(block => block.InstanceId)
            .ToArray();
        long[] removedSpatialIds = previousSpatial.Keys
            .Where(id => !currentSpatial.ContainsKey(id))
            .Order()
            .ToArray();

        if (blockChanges.Count == 0 && spatialChanges.Length == 0 && removedSpatialIds.Length == 0)
            return null;

        long nextGeometryRevision = Math.Max(
            current.GeometryRevision,
            checked(previous.GeometryRevision + 1));
        return new RemoteShipGeometryDelta(
            current.EntityId,
            previous.GeometryRevision,
            nextGeometryRevision,
            blockChanges.OrderBy(block => block.Z).ThenBy(block => block.Y).ThenBy(block => block.X).ToArray(),
            spatialChanges,
            removedSpatialIds);
    }

    private RemoteShipState[] CreateRemoteShipSnapshots(
        ClientConnection currentConnection,
        SectorManager sectors)
    {
        if (!currentConnection.Runtime.Sectors.TryGetSector(currentConnection.ControlledEntityId, out SectorId currentSector))
            return Array.Empty<RemoteShipState>();

        var visibleIds = new HashSet<long>(sectors.GetEntityIds(currentSector));
        return CreateRemoteShipSnapshotsForIds(visibleIds, currentConnection, sectors);
    }

    private RemoteShipState[] CreateRemoteShipSnapshotsForIds(
        HashSet<long> entityIds,
        ClientConnection currentConnection,
        SectorManager sectors)
    {
        if (entityIds.Count == 0
            || !currentConnection.Runtime.Sectors.TryGetSector(currentConnection.ControlledEntityId, out SectorId currentSector))
        {
            return Array.Empty<RemoteShipState>();
        }

        var snapshots = new List<RemoteShipState>(entityIds.Count);

        foreach (long entityId in entityIds.Order())
        {
            if (IsShipPublishing(currentConnection.Runtime, entityId)
                || !currentConnection.Entities.TryGet(entityId, out Entity? entity)
                || entity is null
                || !currentConnection.Runtime.Sectors.TryGetSector(entityId, out SectorId shipSector)
                || shipSector != currentSector)
            {
                continue;
            }

            RemoteShipState? snapshot = TryCreateRemoteShipSnapshot(entity);
            if (snapshot is not null)
                snapshots.Add(snapshot);
        }

        return snapshots.ToArray();
    }

    private bool IsShipPublishing(SectorRuntime runtime, long entityId)
    {
        foreach (ClientConnection connection in _connectionSnapshot)
        {
            if (connection.IsPublishingShip
                && ReferenceEquals(connection.Runtime, runtime)
                && connection.ControlledEntityId == entityId)
            {
                return true;
            }
        }

        return false;
    }

    private static RemoteShipState? TryCreateRemoteShipSnapshot(Entity entity)
    {
        if (!entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
            || shipStructure is null)
        {
            return null;
        }

        BlockStructure world = shipStructure.Structure;
        if (world.Stats.BlockCount <= 0 || world.Stats.BlockCount > MaxReplicatedShipBlockCount)
            return null;

        var blocks = new List<BlockState>(world.Stats.BlockCount);
        for (int z = 0; z < world.Grid.SizeZ; z++)
        for (int y = 0; y < world.Grid.SizeY; y++)
        for (int x = 0; x < world.Grid.SizeX; x++)
        {
            Block block = world.Grid.GetBlock(x, y, z);
            if (!block.IsAir)
                blocks.Add(new BlockState(x, y, z, block.Id, block.Health));
        }

        SpatialBlockState[] spatialBlocks = CaptureSpatialBlocks(world);
        if (spatialBlocks.Length > BlockStructure.MaximumSpatialBlockCount)
            return null;

        return new RemoteShipState(
            entity.Id,
            world.Grid.SizeX,
            world.Grid.SizeY,
            world.Grid.SizeZ,
            blocks.ToArray(),
            spatialBlocks,
            world.GeometryRevision);
    }

    private static bool TryCreateEntityState(Entity entity, out EntityTransformState state)
    {
        if (!entity.TryGetComponent<TransformComponent>(out TransformComponent? transform)
            || transform is null)
        {
            state = default;
            return false;
        }

        state = new EntityTransformState(
            entity.Id,
            entity.PrototypeId,
            Vector3State.From(transform.Position),
            QuaternionState.From(transform.Rotation),
            Vector3State.From(transform.Scale));
        return state.IsValid;
    }

    private static ServerMessage CreateWorldSnapshot(ClientConnection connection)
    {
        var world = connection.World;
        var blocks = new List<BlockState>(world.Stats.BlockCount);

        for (int z = 0; z < world.Grid.SizeZ; z++)
        for (int y = 0; y < world.Grid.SizeY; y++)
        for (int x = 0; x < world.Grid.SizeX; x++)
        {
            var block = world.Grid.GetBlock(x, y, z);
            int index = GetBlockIndex(world, x, y, z);
            connection.LastSentBlocks[index] = block;

            if (!block.IsAir)
                blocks.Add(new BlockState(x, y, z, block.Id, block.Health));
        }

        return new ServerMessage(
            NetworkMessageTypes.WorldSnapshot,
            Revision: connection.Revision,
            Blocks: blocks.ToArray(),
            SpatialBlocks: CaptureSpatialBlocks(world),
            GridSizeX: world.Grid.SizeX,
            GridSizeY: world.Grid.SizeY,
            GridSizeZ: world.Grid.SizeZ,
            CorePrototypeId: GetCorePrototypeId(world));
    }

    /// <summary>
    /// Сравнивает текущее состояние с последним отправленным и передаёт только изменившиеся ячейки.
    /// Пустой BlockId=0 означает удаление блока. Полный проход по сетке пока оставлен намеренно:
    /// он прост и надёжен, а объём сетевого сообщения зависит только от реальных изменений.
    /// </summary>
    private static ServerMessage CreateWorldDelta(ClientConnection connection)
    {
        var world = connection.World;
        var changes = new List<BlockState>();

        for (int z = 0; z < world.Grid.SizeZ; z++)
        for (int y = 0; y < world.Grid.SizeY; y++)
        for (int x = 0; x < world.Grid.SizeX; x++)
        {
            int index = GetBlockIndex(world, x, y, z);
            var current = world.Grid.GetBlock(x, y, z);
            if (current == connection.LastSentBlocks[index])
                continue;

            changes.Add(new BlockState(x, y, z, current.Id, current.Health));
            connection.LastSentBlocks[index] = current;
        }

        return new ServerMessage(
            NetworkMessageTypes.WorldDelta,
            Revision: connection.Revision,
            Blocks: changes.ToArray(),
            SpatialBlocks: CaptureSpatialBlocks(world),
            GridSizeX: world.Grid.SizeX,
            GridSizeY: world.Grid.SizeY,
            GridSizeZ: world.Grid.SizeZ,
            CorePrototypeId: GetCorePrototypeId(world));
    }

    private static string GetCorePrototypeId(BlockStructure world)
    {
        Block core = world.Grid.GetBlock(world.Core.X, world.Core.Y, world.Core.Z);
        return world.Registry.Find(core.Id)?.PrototypeId
            ?? world.Registry.DefaultCore.PrototypeId;
    }

    private static SpatialBlockState[] CaptureSpatialBlocks(BlockStructure world) =>
        world.SpatialBlocks
            .Where(block => !world.IsLegacySpatialBlock(block.InstanceId))
            .Select(SpatialBlockState.From)
            .ToArray();

    private static int GetBlockIndex(BlockStructure world, int x, int y, int z) =>
        x + world.Grid.SizeX * (y + world.Grid.SizeY * z);

    private async Task LoadAllRegisteredSectorsAsync(CancellationToken cancellationToken)
    {
        if (!_sectorRuntimes.PersistenceEnabled)
            return;

        SectorDescriptor[] descriptors = _galaxy.RegisteredSectors.ToArray();
        Task<SectorRuntime>[] loads = descriptors
            .Select(descriptor => _sectorRuntimes.LoadSectorCandidateAsync(descriptor.Id, cancellationToken))
            .ToArray();

        SectorRuntime[] candidates = await Task.WhenAll(loads);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_simulationLock)
        {
            foreach (SectorRuntime candidate in candidates)
                _sectorRuntimes.RegisterLoadedCandidate(candidate);
        }
    }

    private OwnedShipLocation? FindOwnedShip(Guid ownerPlayerId)
    {
        if (ownerPlayerId == Guid.Empty)
            throw new ArgumentException("PlayerId не может быть пустым.", nameof(ownerPlayerId));

        // В текущей development-галактике число секторов фиксировано и невелико.
        // Когда появится процедурная галактика, полный scan заменится постоянным owner index.
        var shipsById = new Dictionary<Guid, OwnedShipLocation>();
        var staleDuplicates = new List<OwnedShipLocation>();
        var destroyedOwnedShips = new List<OwnedShipLocation>();
        foreach (SectorRuntime runtime in _sectorRuntimes.LoadedRuntimes.ToArray())
        foreach (Entity entity in runtime.Entities.All)
        {
            if (!entity.TryGetComponent<ShipOwnershipComponent>(out ShipOwnershipComponent? ownership)
                || ownership is null)
            {
                continue;
            }

            if (ownership.ShipId == Guid.Empty || ownership.OwnerPlayerId == Guid.Empty
                || !entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? structure)
                || structure is null)
            {
                throw new InvalidDataException("Найден корабль с некорректной идентичностью или структурой.");
            }

            var candidate = new OwnedShipLocation(runtime, entity);
            if (structure.Structure.IsDestroyed)
            {
                // Не трогаем wreck другого всё ещё подключённого игрока. Его владелец
                // очистит сущность при своём следующем входе; собственный wreck удаляем сейчас.
                if (ownership.OwnerPlayerId == ownerPlayerId)
                    destroyedOwnedShips.Add(candidate);
                continue;
            }

            if (!runtime.Sectors.TryGetSector(entity.Id, out SectorId sectorId) || sectorId != runtime.Id)
                throw new InvalidDataException("Найден корабль с некорректным секторным членством.");

            if (!shipsById.TryGetValue(ownership.ShipId, out OwnedShipLocation existing))
            {
                shipsById.Add(ownership.ShipId, candidate);
                continue;
            }

            ShipOwnershipComponent existingOwnership = existing.Entity.GetComponent<ShipOwnershipComponent>();
            if (existingOwnership.OwnerPlayerId != ownership.OwnerPlayerId)
                throw new InvalidDataException("Один ShipId назначен разным владельцам.");

            // Межсекторный перенос пишет новый сектор первым. Если процесс остановился
            // до очистки старого файла, более свежий snapshot указывает авторитетное место корабля.
            if (runtime.LastSavedAtUtc > existing.Runtime.LastSavedAtUtc)
            {
                staleDuplicates.Add(existing);
                shipsById[ownership.ShipId] = candidate;
            }
            else if (runtime.LastSavedAtUtc < existing.Runtime.LastSavedAtUtc)
            {
                staleDuplicates.Add(candidate);
            }
            else
            {
                throw new InvalidDataException(
                    $"Найден неоднозначный дубликат ShipId {ownership.ShipId}: снимки имеют одинаковую версию времени.");
            }
        }

        foreach (OwnedShipLocation stale in staleDuplicates)
        {
            stale.Runtime.Sectors.RemoveEntity(stale.Entity.Id);
            stale.Runtime.Entities.Remove(stale.Entity.Id);
            Console.WriteLine(
                $"Удалена устаревшая копия корабля {stale.Entity.GetComponent<ShipOwnershipComponent>().ShipId} из сектора {stale.Runtime.Id}.");
        }

        foreach (OwnedShipLocation destroyed in destroyedOwnedShips)
        {
            destroyed.Runtime.Sectors.RemoveEntity(destroyed.Entity.Id);
            destroyed.Runtime.Entities.Remove(destroyed.Entity.Id);
            Console.WriteLine(
                $"Удалён уничтоженный корабль {destroyed.Entity.GetComponent<ShipOwnershipComponent>().ShipId}; " +
                $"личный чертёж игрока {ownerPlayerId} сохранён отдельно в Builder.");
        }

        OwnedShipLocation[] ownedShips = shipsById.Values
            .Where(location => location.Entity.GetComponent<ShipOwnershipComponent>().OwnerPlayerId == ownerPlayerId)
            .ToArray();

        if (ownedShips.Length > 1)
            throw new InvalidDataException("Найдено несколько основных кораблей одного владельца; автоматическое создание нового запрещено.");

        return ownedShips.Length == 0 ? null : ownedShips[0];
    }

    private static Vector3 FindAvailableHomeSpawnPosition(
        SectorRuntime homeRuntime,
        long clientId,
        long ignoredEntityId)
    {
        ArgumentNullException.ThrowIfNull(homeRuntime);

        // Не ставим корабли в секторных координатах clientId * 12: это постепенно
        // уводило новые подключения за стены тестового полигона. Используем конечные
        // безопасные парковочные точки в открытой части домашней арены.
        Vector3[] candidates =
        [
            new(0f, 2f, 0f), new(-12f, 2f, 0f), new(12f, 2f, 0f),
            new(0f, 2f, 12f), new(-12f, 2f, 12f), new(12f, 2f, 12f),
            new(0f, 2f, 24f), new(-12f, 2f, 24f), new(12f, 2f, 24f),
            new(0f, 2f, 36f), new(-12f, 2f, 36f), new(12f, 2f, 36f),
            new(0f, 2f, 48f), new(-12f, 2f, 48f), new(12f, 2f, 48f)
        ];

        Vector2[] occupied = homeRuntime.Entities
            .Query<TransformComponent, ShipStructureComponent>()
            .Where(entity => entity.Id != ignoredEntityId)
            .Select(entity => entity.GetComponent<TransformComponent>().Position)
            .Select(position => new Vector2(position.X, position.Z))
            .ToArray();

        int startIndex = (int)((Math.Max(1L, clientId) - 1L) % candidates.Length);
        const float minimumSeparationSquared = 100f;
        for (int offset = 0; offset < candidates.Length; offset++)
        {
            Vector3 candidate = candidates[(startIndex + offset) % candidates.Length];
            Vector2 candidatePosition = new(candidate.X, candidate.Z);
            if (occupied.All(position =>
                    Vector2.DistanceSquared(position, candidatePosition) >= minimumSeparationSquared))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            "В домашнем секторе нет свободного места для корабля. Освободите парковочную точку и повторите вход.");
    }

    private static bool IsVisibleToConnection(ClientConnection connection, Entity entity) =>
        !(connection.IsBuilderMode
            && string.Equals(entity.PrototypeId, "station_mining_outpost", StringComparison.Ordinal));

    private static bool IsOwnedBy(Entity entity, Guid playerId) =>
        entity.TryGetComponent<ShipOwnershipComponent>(out ShipOwnershipComponent? ownership)
        && ownership is not null
        && ownership.OwnerPlayerId == playerId;

    private readonly record struct OwnedShipLocation(SectorRuntime Runtime, Entity Entity);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();

        foreach (var connection in _clients.Values)
        {
            ReleaseBlueprintUploadSlot(connection);
            connection.Dispose();
        }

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

        if (_autosaveTask is not null)
            await _autosaveTask;
        if (_builderAutosaveTask is not null)
            await _builderAutosaveTask;

        _blueprintUploadSlots.Dispose();

        try
        {
            if (_sectorRuntimes.PersistenceEnabled)
            {
                SectorSnapshot[] finalSnapshots;
                lock (_simulationLock)
                    finalSnapshots = _sectorRuntimes.CaptureSnapshots();
                await _sectorRuntimes.SaveSnapshotsAsync(finalSnapshots);
                Console.WriteLine($"Финальное сохранение: записано {finalSnapshots.Length} секторов.");
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"ОШИБКА финального сохранения секторов: {exception}");
            throw;
        }
        finally
        {
            snapshotStore?.Dispose();
            _builderRoomStore?.Dispose();
            _shutdown.Dispose();
        }
    }

    private sealed class SemaphoreLease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                semaphore.Release();
        }
    }


}
