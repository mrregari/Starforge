using System.Net;
using System.Numerics;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.Networking;
using Starforge.Server.Security;
using Starforge.Client.Networking;
using GameShared.World;
using Starforge.Server.Networking;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

/// <summary>
/// Real TCP integration coverage for the server protocol. These tests run the server
/// in-process and use sockets, not mocked connections or the Vulkan client window.
/// </summary>
[Collection("ServerIntegration")]
public sealed class MultiplayerNetworkIntegrationTests
{
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task LocalOfflineHandshake_UsesSaveOwnerWithoutAccountOrDeviceKey()
    {
        Guid savePlayerId = Guid.NewGuid();
        await using RunningServer server = RunningServer.StartLocalOffline(savePlayerId);
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port);
        await using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = true
        };

        var request = new ClientHandshake(
            NetworkProtocol.Version,
            server.Content.Hash,
            PublicKey: string.Empty,
            UserName: string.Empty,
            Password: string.Empty,
            RegisterAccount: false,
            LocalOffline: true,
            DisplayName: "Local Pilot");
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

        using var timeout = new CancellationTokenSource(NetworkTimeout);
        string? line = await reader.ReadLineAsync(timeout.Token);
        Assert.False(string.IsNullOrWhiteSpace(line));
        ServerHandshakeResponse response = JsonSerializer.Deserialize<ServerHandshakeResponse>(line!, JsonOptions)
            ?? throw new InvalidDataException("Сервер не прислал ответ локального handshake.");

        Assert.True(response.Accepted, response.Message);
        Assert.Equal(NetworkProtocol.Version, response.ProtocolVersion);
        Assert.Equal(server.Content.Hash, response.ContentHash);
        Assert.Equal(savePlayerId, response.PlayerId);
        Assert.False(server.AccountExists("Local Pilot"));
    }

    [Fact]
    public async Task LocalGuestHandshake_RequiresHostOptInAndGetsDistinctIdentity()
    {
        Guid saveOwner = Guid.NewGuid();

        await using (RunningServer closedServer = RunningServer.StartLocalOffline(saveOwner))
        {
            ServerHandshakeResponse rejected = await ConnectLocalGuestHandshakeAsync(closedServer, "Invited Pilot");
            Assert.False(rejected.Accepted);
            Assert.Contains("Режим подключения не разрешён", rejected.Message);
        }

        await using (RunningServer openServer = RunningServer.StartLocalOffline(
            saveOwner,
            allowLocalGuestConnections: true))
        {
            ServerHandshakeResponse accepted = await ConnectLocalGuestHandshakeAsync(openServer, "Invited Pilot");
            Assert.True(accepted.Accepted, accepted.Message);
            Assert.NotEqual(Guid.Empty, accepted.PlayerId);
            Assert.NotEqual(saveOwner, accepted.PlayerId);
            Assert.False(openServer.AccountExists("Invited Pilot"));
        }
    }

    [Fact]
    public async Task LocalGuestClient_ConnectsThroughLoopbackAndReceivesServerIdentity()
    {
        Guid saveOwner = Guid.NewGuid();
        await using RunningServer server = RunningServer.StartLocalOffline(
            saveOwner,
            allowLocalGuestConnections: true);

        using TcpGameClient guest = await TcpGameClient.ConnectLocalGuestAsync(
            IPAddress.Loopback.ToString(),
            server.EndPoint.Port,
            server.Content.Hash,
            "Porthole Guest");

        Assert.NotEqual(Guid.Empty, guest.PlayerId);
        Assert.NotEqual(saveOwner, guest.PlayerId);

        using var timeout = new CancellationTokenSource(NetworkTimeout);
        while (server.ConnectedClientCount != 1)
            await Task.Delay(20, timeout.Token);

        Assert.Equal(1, server.ConnectedClientCount);
    }

    [Fact]
    public async Task LocalGuestReconnectWithSameNickname_RestoresBuilderRoomAfterHostRestart()
    {
        string persistenceDirectory = Path.Combine(
            Path.GetTempPath(), "Starforge.LocalGuestReconnectTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(persistenceDirectory);

        Guid saveOwner = Guid.NewGuid();
        Guid originalGuestPlayerId;
        ushort hullId;

        try
        {
            await using (RunningServer firstServer = RunningServer.StartLocalOffline(
                saveOwner,
                allowLocalGuestConnections: true,
                persistenceDirectory: persistenceDirectory))
            {
                using TcpGameClient firstGuest = await TcpGameClient.ConnectLocalGuestAsync(
                    IPAddress.Loopback.ToString(),
                    firstServer.EndPoint.Port,
                    firstServer.Content.Hash,
                    "Porthole Pilot");
                originalGuestPlayerId = firstGuest.PlayerId;
                hullId = firstServer.Content.Blocks.Get("block_hull").Id;

                InvalidOperationException duplicate = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => TcpGameClient.ConnectLocalGuestAsync(
                        IPAddress.Loopback.ToString(),
                        firstServer.EndPoint.Port,
                        firstServer.Content.Hash,
                        "porthole pilot"));
                Assert.Contains("уже подключён", duplicate.Message.ToLowerInvariant());

                _ = await ReadLocalClientMessageAsync(firstGuest, NetworkMessageTypes.WorldSnapshot);
                _ = await ReadLocalClientMessageAsync(firstGuest, NetworkMessageTypes.EntitySnapshot);

                Assert.True(firstGuest.SendBatchEdits([new BlockEdit(6, 4, 4, hullId)]));
                ServerMessage editResult = await ReadLocalClientMessageAsync(
                    firstGuest, NetworkMessageTypes.CommandResult);
                Assert.True(editResult.Accepted, editResult.Message);
                ServerMessage editDelta = await ReadLocalClientMessageAsync(
                    firstGuest, NetworkMessageTypes.WorldDelta);
                Assert.Contains(editDelta.Blocks!, block =>
                    block.X == 6 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);

                firstGuest.Dispose();
                await WaitForPlayerDisconnectAsync(firstServer);
            }

            // Stable save-owner + nickname identity must locate the same persisted Builder room
            // after the host server process (and its in-memory state) has been recreated.
            await using (RunningServer restartedServer = RunningServer.StartLocalOffline(
                saveOwner,
                allowLocalGuestConnections: true,
                persistenceDirectory: persistenceDirectory))
            {
                using TcpGameClient reconnectedGuest = await TcpGameClient.ConnectLocalGuestAsync(
                    IPAddress.Loopback.ToString(),
                    restartedServer.EndPoint.Port,
                    restartedServer.Content.Hash,
                    "porthole pilot");

                Assert.Equal(originalGuestPlayerId, reconnectedGuest.PlayerId);
                ServerMessage restoredWorld = await ReadLocalClientMessageAsync(
                    reconnectedGuest, NetworkMessageTypes.WorldSnapshot);
                Assert.Equal(3, restoredWorld.Blocks!.Length);
                Assert.Contains(restoredWorld.Blocks, block =>
                    block.X == 6 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);

                using var reconnectTimeout = new CancellationTokenSource(NetworkTimeout);
                while (restartedServer.ConnectedClientCount != 1)
                    await Task.Delay(20, reconnectTimeout.Token);
                Assert.Equal(1, restartedServer.ConnectedClientCount);
            }
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory))
                Directory.Delete(persistenceDirectory, recursive: true);
        }
    }

    private static async Task<ServerMessage> ReadLocalClientMessageAsync(TcpGameClient client, string type)
    {
        using var timeout = new CancellationTokenSource(NetworkTimeout);
        while (true)
        {
            while (client.TryDequeueMessage(out ServerMessage message))
            {
                if (message.Type == type)
                    return message;
            }

            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task LocalGuestLobby_ConcurrentHandshakesCannotExceedEightPlayers()
    {
        Guid saveOwner = Guid.NewGuid();
        await using RunningServer server = RunningServer.StartLocalOffline(
            saveOwner,
            allowLocalGuestConnections: true);

        using TcpGameClient host = await TcpGameClient.ConnectLocalOfflineAsync(
            IPAddress.Loopback.ToString(),
            server.EndPoint.Port,
            server.Content.Hash,
            "Concurrent Lobby Host");

        var startGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(TcpGameClient? Client, bool Rejected)>[] attempts = Enumerable
            .Range(1, 10)
            .Select(async index =>
            {
                await startGate.Task;
                try
                {
                    TcpGameClient guest = await TcpGameClient.ConnectLocalGuestAsync(
                        IPAddress.Loopback.ToString(),
                        server.EndPoint.Port,
                        server.Content.Hash,
                        $"Concurrent Guest {index}");
                    return (Client: (TcpGameClient?)guest, Rejected: false);
                }
                catch (InvalidOperationException exception)
                {
                    Assert.Contains("лобби заполнено", exception.Message.ToLowerInvariant());
                    return (Client: (TcpGameClient?)null, Rejected: true);
                }
            })
            .ToArray();

        // Start all handshakes together: the server must reserve guest slots before
        // loading Builder/sector state, not after connections become active.
        startGate.SetResult(true);
        var results = await Task.WhenAll(attempts);
        TcpGameClient[] acceptedGuests = results
            .Where(result => result.Client is not null)
            .Select(result => result.Client!)
            .ToArray();

        try
        {
            Assert.Equal(7, acceptedGuests.Length);
            Assert.Equal(3, results.Count(result => result.Rejected));

            using var timeout = new CancellationTokenSource(NetworkTimeout);
            while (server.ConnectedClientCount != 8 || server.ConnectedIdentityCount != 8)
                await Task.Delay(20, timeout.Token);

            Assert.Equal(8, server.ConnectedClientCount);
            Assert.Equal(8, server.ConnectedIdentityCount);
        }
        finally
        {
            foreach (TcpGameClient guest in acceptedGuests)
                guest.Dispose();
        }
    }

    [Fact]
    public async Task LocalGuestLobby_LimitsPlayersToEightIncludingHost()
    {
        Guid saveOwner = Guid.NewGuid();
        await using RunningServer server = RunningServer.StartLocalOffline(
            saveOwner,
            allowLocalGuestConnections: true);

        using TcpGameClient host = await TcpGameClient.ConnectLocalOfflineAsync(
            IPAddress.Loopback.ToString(),
            server.EndPoint.Port,
            server.Content.Hash,
            "Lobby Host");

        var guests = new List<TcpGameClient>();
        try
        {
            for (int index = 0; index < 7; index++)
            {
                TcpGameClient guest = await TcpGameClient.ConnectLocalGuestAsync(
                    IPAddress.Loopback.ToString(),
                    server.EndPoint.Port,
                    server.Content.Hash,
                    $"Guest {index + 1}");
                guests.Add(guest);
            }

            using var timeout = new CancellationTokenSource(NetworkTimeout);
            while (server.ConnectedClientCount != 8)
                await Task.Delay(20, timeout.Token);

            Assert.Equal(8, server.ConnectedClientCount);

            InvalidOperationException rejected = await Assert.ThrowsAsync<InvalidOperationException>(
                () => TcpGameClient.ConnectLocalGuestAsync(
                    IPAddress.Loopback.ToString(),
                    server.EndPoint.Port,
                    server.Content.Hash,
                    "Extra Guest"));

            Assert.Contains("лобби заполнено", rejected.Message.ToLowerInvariant());
            Assert.Equal(8, server.ConnectedClientCount);

            // A disconnected guest must release its reserved lobby slot after final persistence.
            guests[0].Dispose();
            using var releaseTimeout = new CancellationTokenSource(NetworkTimeout);
            while (server.ConnectedClientCount != 7 || server.ConnectedIdentityCount != 7)
                await Task.Delay(20, releaseTimeout.Token);

            guests[0] = await TcpGameClient.ConnectLocalGuestAsync(
                IPAddress.Loopback.ToString(),
                server.EndPoint.Port,
                server.Content.Hash,
                "Replacement Guest");
            while (server.ConnectedClientCount != 8)
                await Task.Delay(20, releaseTimeout.Token);

            Assert.Equal(8, server.ConnectedClientCount);
        }
        finally
        {
            foreach (TcpGameClient guest in guests)
                guest.Dispose();
        }
    }

    [Fact]
    public async Task RegularServer_RejectsLocalGuestHandshake()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.OpenAsync(
            server,
            NetworkProtocol.Version,
            server.Content.Hash,
            localGuest: true);

        Assert.False(peer.Handshake.Accepted);
        Assert.Contains("Режим подключения не разрешён", peer.Handshake.Message);
    }

    [Fact]
    public async Task RegularServer_RejectsLocalOfflineHandshake()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.OpenAsync(
            server,
            NetworkProtocol.Version,
            server.Content.Hash,
            localOffline: true);

        Assert.False(peer.Handshake.Accepted);
        Assert.Contains("Режим подключения не разрешён", peer.Handshake.Message);
    }

    [Fact]
    public async Task ServerWithOnlineLoginDisabled_RejectsLegacyAccountAuthentication()
    {
        await using RunningServer server = RunningServer.Start(allowLegacyAccountAuthentication: false);
        await using TestPeer peer = await TestPeer.OpenAsync(
            server,
            NetworkProtocol.Version,
            server.Content.Hash);

        Assert.False(peer.Handshake.Accepted);
        Assert.Contains("Режим подключения не разрешён", peer.Handshake.Message);
    }

    [Fact]
    public async Task SectorChat_BroadcastsMessagesBetweenEightAuthenticatedPlayers()
    {
        await using RunningServer server = RunningServer.Start();
        var peers = new List<TestPeer>(8);
        try
        {
            for (int index = 0; index < 8; index++)
            {
                string userName = $"chat_pilot_{index + 1:00}";
                TestPeer peer = await TestPeer.ConnectAsync(server, userName: userName);
                peers.Add(peer);
                _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
            }

            Assert.Equal(8, server.ConnectedClientCount);

            // RequestId счётчик локален для TCP-соединения: у разных игроков номера могут совпадать.
            const long sharedRequestId = 9400;
            for (int index = 0; index < peers.Count; index++)
            {
                await peers[index].SendAsync(new ClientChatMessage(
                    NetworkMessageTypes.ChatMessage,
                    RequestId: sharedRequestId,
                    Text: $"Hello from pilot {index + 1}!"));
            }

            Guid[] expectedSenderIds = peers.Select(peer => peer.Handshake.PlayerId).ToArray();
            Guid[] sortedExpectedSenderIds = expectedSenderIds.Order().ToArray();

            foreach (TestPeer peer in peers)
            {
                var received = new List<ServerMessage>(8);
                for (int messageIndex = 0; messageIndex < 8; messageIndex++)
                {
                    ServerMessage chat = await peer.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.ChatMessage
                            && message.RequestId == sharedRequestId
                            && message.SenderPlayerId.HasValue,
                        NetworkTimeout);
                    received.Add(chat);
                }

                Assert.Equal(sortedExpectedSenderIds, received.Select(message => message.SenderPlayerId!.Value).Order().ToArray());
                foreach (ServerMessage chat in received)
                {
                    int senderIndex = Array.IndexOf(expectedSenderIds, chat.SenderPlayerId!.Value);
                    Assert.InRange(senderIndex, 0, peers.Count - 1);
                    Assert.Equal(sharedRequestId, chat.RequestId);
                    Assert.True(chat.Accepted);
                    Assert.Equal($"chat_pilot_{senderIndex + 1:00}", chat.SenderName);
                    Assert.Equal($"Hello from pilot {senderIndex + 1}!", chat.Message);
                    Assert.NotNull(chat.SentAtUtc);
                    Assert.InRange(chat.SentAtUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddSeconds(1));
                }
            }
        }
        finally
        {
            foreach (TestPeer peer in peers)
                await peer.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeveloperCommand_IsExecutedForPlayerInServerAllowList()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(developerKey: developerKey);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9002,
            Command: "status"));

        ServerMessage result = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9002,
            NetworkTimeout);

        Assert.True(result.Accepted, result.Message);
        Assert.Contains("PlayerId=", result.Message);
        Assert.Contains("mode=Builder", result.Message);
        Assert.Contains("clients=1", result.Message);
    }

    [Fact]
    public async Task DeveloperSpawnAsteroid_CanBeReplicatedAndRemovedByArenaReset()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(developerKey: developerKey);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage initialEntities = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long controlledEntityId = initialEntities.ControlledEntityId;

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9005,
            Command: "spawnasteroid"));

        ServerMessage spawnResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9005,
            NetworkTimeout);
        Assert.True(spawnResult.Accepted, spawnResult.Message);

        ServerMessage spawned = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "asteroid_small") == true,
            NetworkTimeout);
        EntityTransformState asteroid = Assert.Single(
            spawned.Entities!, entity => entity.PrototypeId == "asteroid_small");
        Assert.NotEqual(controlledEntityId, asteroid.EntityId);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9006,
            Command: "arena_reset"));

        ServerMessage resetResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9006,
            NetworkTimeout);
        Assert.True(resetResult.Accepted, resetResult.Message);
        Assert.Contains("Удалено", resetResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage removed = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.RemovedEntityIds?.Contains(asteroid.EntityId) == true,
            NetworkTimeout);
        Assert.Contains(asteroid.EntityId, removed.RemovedEntityIds!);
    }

    [Fact]
    public async Task DeveloperSpawnShip_CanBeReplicatedAndRemovedByArenaReset()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(developerKey: developerKey);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage initialEntities = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long controlledEntityId = initialEntities.ControlledEntityId;

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9003,
            Command: "spawnship"));

        ServerMessage spawnResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9003,
            NetworkTimeout);
        Assert.True(spawnResult.Accepted, spawnResult.Message);

        ServerMessage spawned = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId != controlledEntityId) == true
                && message.RemoteShips?.Any(ship => ship.EntityId != controlledEntityId) == true,
            NetworkTimeout);
        long spawnedEntityId = Assert.Single(
            spawned.Entities!, entity => entity.EntityId != controlledEntityId).EntityId;
        Assert.Contains(spawned.RemoteShips!, ship => ship.EntityId == spawnedEntityId);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9004,
            Command: "arena_reset"));

        ServerMessage resetResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9004,
            NetworkTimeout);
        Assert.True(resetResult.Accepted, resetResult.Message);
        Assert.Contains("Удалено", resetResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage removed = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.RemovedEntityIds?.Contains(spawnedEntityId) == true,
            NetworkTimeout);
        Assert.Contains(spawnedEntityId, removed.RemovedEntityIds!);
    }

    [Fact]
    public async Task DeveloperCommand_IsRejectedForAuthenticatedPlayerWithoutServerGrant()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.ConnectAsync(server);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9001,
            Command: "status"));

        ServerMessage result = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9001,
            NetworkTimeout);

        Assert.False(result.Accepted);
        Assert.Contains("доступ разработчика", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AsteroidMining_UsesServerTargetAndStoresOreInShipCargo()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(
            developerKey: developerKey,
            withMiningModule: true);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        // Добыча разрешена только после публикации корабля из личной Builder-комнаты.
        await peer.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage publishResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(publishResult.Accepted, publishResult.Message);

        ServerMessage outpostDelta = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "station_mining_outpost") == true,
            NetworkTimeout);
        long outpostId = Assert.Single(
            outpostDelta.Entities!, entity => entity.PrototypeId == "station_mining_outpost").EntityId;
        ServerMessage initialStorage = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                && message.StationStorage?.EntityId == outpostId,
            NetworkTimeout);
        Assert.True(initialStorage.StationStorage!.IsValid);
        Assert.Empty(initialStorage.StationStorage.Resources);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9301,
            Command: "spawnasteroid"));
        ServerMessage spawnResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9301,
            NetworkTimeout);
        Assert.True(spawnResult.Accepted, spawnResult.Message);

        ServerMessage asteroidDelta = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "asteroid_small") == true,
            NetworkTimeout);
        long asteroidId = Assert.Single(
            asteroidDelta.Entities!, entity => entity.PrototypeId == "asteroid_small").EntityId;

        await peer.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9300,
            StationEntityId: asteroidId));
        ServerMessage notAStation = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9300,
            NetworkTimeout);
        Assert.False(notAStation.Accepted);
        Assert.Contains("не поддерживает приём ресурсов", notAStation.Message, StringComparison.OrdinalIgnoreCase);

        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9302,
            AsteroidEntityId: asteroidId));
        ServerMessage firstMiningResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9302,
            NetworkTimeout);
        Assert.True(firstMiningResult.Accepted, firstMiningResult.Message);
        Assert.Contains("Добыто 25 ед.", firstMiningResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Трюм: 25/500", firstMiningResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage miningBeam = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "effect_mining_beam") == true,
            NetworkTimeout);
        Assert.Contains(miningBeam.Entities!, entity => entity.PrototypeId == "effect_mining_beam");

        ServerMessage firstCargo = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.ShipCargoSnapshot,
            NetworkTimeout);
        Assert.NotNull(firstCargo.Cargo);
        Assert.True(firstCargo.Cargo!.IsValid);
        Assert.Equal(25, Assert.Single(firstCargo.Cargo.Resources).Amount);
        Assert.Equal("iron_ore", firstCargo.Cargo.Resources[0].ResourceId);

        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9303,
            AsteroidEntityId: asteroidId));
        ServerMessage secondMiningResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9303,
            NetworkTimeout);
        Assert.True(secondMiningResult.Accepted, secondMiningResult.Message);
        Assert.Contains("Трюм: 50/500", secondMiningResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage secondCargo = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.ShipCargoSnapshot,
            NetworkTimeout);
        Assert.NotNull(secondCargo.Cargo);
        Assert.True(secondCargo.Cargo!.IsValid);
        Assert.Equal(50, Assert.Single(secondCargo.Cargo.Resources).Amount);

        await peer.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9304,
            StationEntityId: outpostId));
        ServerMessage deliveryResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9304,
            NetworkTimeout);
        Assert.True(deliveryResult.Accepted, deliveryResult.Message);
        Assert.Contains("Доставлено 50 ед.", deliveryResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Трюм: 0/500", deliveryResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage emptyCargo = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.ShipCargoSnapshot
                && message.Cargo?.EntityId == secondCargo.Cargo!.EntityId,
            NetworkTimeout);
        Assert.True(emptyCargo.Cargo!.IsValid);
        Assert.Empty(emptyCargo.Cargo.Resources);

        ServerMessage stationStorage = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot,
            NetworkTimeout);
        Assert.NotNull(stationStorage.StationStorage);
        Assert.True(stationStorage.StationStorage!.IsValid);
        Assert.Equal(outpostId, stationStorage.StationStorage.EntityId);
        Assert.Equal(50, Assert.Single(stationStorage.StationStorage.Resources).Amount);
        Assert.Equal("iron_ore", stationStorage.StationStorage.Resources[0].ResourceId);

        await using TestPeer observer = await TestPeer.ConnectAsync(server);
        _ = await observer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await observer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        await observer.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await observer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage observerPublish = await observer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(observerPublish.Accepted, observerPublish.Message);

        ServerMessage sharedStorage = await observer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot,
            NetworkTimeout);
        Assert.NotNull(sharedStorage.StationStorage);
        Assert.True(sharedStorage.StationStorage!.IsValid);
        Assert.Equal(50, Assert.Single(sharedStorage.StationStorage.Resources).Amount);
    }

    [Fact]
    public async Task StationRepair_ConsumesStoredOreAndRestoresOwnedShipHealth()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(
            developerKey: developerKey,
            withWeaponModule: true,
            withMiningModule: true);
        await using TestPeer miner = await TestPeer.ConnectAsync(server, developerKey);
        await using TestPeer owner = await TestPeer.ConnectAsync(server);

        _ = await miner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await miner.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        _ = await owner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage ownerEntities = await owner.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long ownerShipId = ownerEntities.ControlledEntityId;

        await miner.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        _ = await miner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage minerPublish = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(minerPublish.Accepted, minerPublish.Message);

        ServerMessage minerOutpostDelta = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "station_mining_outpost") == true,
            NetworkTimeout);
        long outpostId = Assert.Single(
            minerOutpostDelta.Entities!, entity => entity.PrototypeId == "station_mining_outpost").EntityId;

        await owner.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        _ = await owner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage ownerPublish = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(ownerPublish.Accepted, ownerPublish.Message);

        _ = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == outpostId) == true,
            NetworkTimeout);
        ServerMessage ownerInitialStorage = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                && message.StationStorage?.EntityId == outpostId,
            NetworkTimeout);
        Assert.Empty(ownerInitialStorage.StationStorage!.Resources);

        await miner.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9601,
            Command: "spawnasteroid"));
        ServerMessage asteroidSpawn = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9601,
            NetworkTimeout);
        Assert.True(asteroidSpawn.Accepted, asteroidSpawn.Message);

        ServerMessage asteroidDelta = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "asteroid_small") == true,
            NetworkTimeout);
        long asteroidId = Assert.Single(
            asteroidDelta.Entities!, entity => entity.PrototypeId == "asteroid_small").EntityId;

        for (int extraction = 0; extraction < 2; extraction++)
        {
            long requestId = 9602 + extraction;
            await miner.SendAsync(new ClientAsteroidMiningCommand(
                NetworkMessageTypes.MineAsteroid,
                RequestId: requestId,
                AsteroidEntityId: asteroidId));
            ServerMessage extractionResult = await miner.ReadUntilAsync(
                message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == requestId,
                NetworkTimeout);
            Assert.True(extractionResult.Accepted, extractionResult.Message);
        }

        await miner.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9604,
            StationEntityId: outpostId));
        ServerMessage delivery = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9604,
            NetworkTimeout);
        Assert.True(delivery.Accepted, delivery.Message);
        Assert.Contains("Доставлено 50 ед.", delivery.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage stockedStorage = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                && message.StationStorage?.EntityId == outpostId
                && message.StationStorage.Resources.Any(resource => resource.ResourceId == "iron_ore" && resource.Amount == 50),
            NetworkTimeout);
        Assert.True(stockedStorage.StationStorage!.IsValid);

        // Первый игрок повреждает корабль второго; ремонт выполняет именно владелец цели.
        await miner.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9605,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0));
        ServerMessage shot = await miner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9605,
            NetworkTimeout);
        Assert.True(shot.Accepted, shot.Message);
        Assert.Contains("запущено снарядов 1/1", shot.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage ownerDamage = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.WorldDelta && message.Blocks is { Length: > 0 },
            NetworkTimeout);
        Assert.NotEmpty(ownerDamage.Blocks!);

        await owner.SendAsync(new ClientStationShipRepairCommand(
            NetworkMessageTypes.RepairShipAtStation,
            RequestId: 9606,
            StationEntityId: outpostId));
        ServerMessage repair = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9606,
            NetworkTimeout);
        Assert.True(repair.Accepted, repair.Message);
        Assert.Contains("восстановлено 10 ед. прочности", repair.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Стоимость: 1 iron_ore", repair.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage ownerRepair = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.WorldDelta && message.Blocks is { Length: > 0 },
            NetworkTimeout);
        Assert.NotEmpty(ownerRepair.Blocks!);

        ServerMessage remainingStorage = await owner.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                && message.StationStorage?.EntityId == outpostId
                && message.StationStorage.Resources.Any(resource => resource.ResourceId == "iron_ore" && resource.Amount == 49),
            NetworkTimeout);
        Assert.True(remainingStorage.StationStorage!.IsValid);
        Assert.Equal(49, Assert.Single(remainingStorage.StationStorage.Resources).Amount);
    }

    [Fact]
    public async Task ResourceLoop_PersistsStationOreAndRepairedShipAcrossFullServerRestart()
    {
        string persistenceDirectory = Path.Combine(
            Path.GetTempPath(), "Starforge.ResourceLoopRestartTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(persistenceDirectory);
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa ownerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid ownerPlayerId = Guid.Empty;
        long ownerShipEntityId = 0;
        long outpostEntityId = 0;

        try
        {
            await using (RunningServer server = RunningServer.Start(
                persistenceDirectory,
                developerKey: developerKey,
                withWeaponModule: true,
                withMiningModule: true))
            {
                {
                    await using TestPeer miner = await TestPeer.ConnectAsync(server, developerKey);
                    await using TestPeer owner = await TestPeer.ConnectAsync(server, ownerKey);
                    ownerPlayerId = owner.Handshake.PlayerId;

                    _ = await miner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    _ = await miner.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                    _ = await owner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    ServerMessage ownerInitialEntities = await owner.ReadExpectedAsync(
                        NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                    ownerShipEntityId = ownerInitialEntities.ControlledEntityId;

                    await miner.SendAsync(new ClientModeChange(
                        NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
                    _ = await miner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    ServerMessage minerPublish = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult,
                        NetworkTimeout);
                    Assert.True(minerPublish.Accepted, minerPublish.Message);

                    ServerMessage outpostDelta = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.EntityDelta
                            && message.Entities?.Any(entity => entity.PrototypeId == "station_mining_outpost") == true,
                        NetworkTimeout);
                    outpostEntityId = Assert.Single(
                        outpostDelta.Entities!, entity => entity.PrototypeId == "station_mining_outpost").EntityId;

                    await owner.SendAsync(new ClientModeChange(
                        NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
                    _ = await owner.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    ServerMessage ownerPublish = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult,
                        NetworkTimeout);
                    Assert.True(ownerPublish.Accepted, ownerPublish.Message);

                    _ = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.EntityDelta
                            && message.Entities?.Any(entity => entity.EntityId == outpostEntityId) == true,
                        NetworkTimeout);

                    await miner.SendAsync(new ClientDeveloperCommand(
                        NetworkMessageTypes.DeveloperCommand,
                        RequestId: 9701,
                        Command: "spawnasteroid"));
                    ServerMessage asteroidSpawn = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9701,
                        NetworkTimeout);
                    Assert.True(asteroidSpawn.Accepted, asteroidSpawn.Message);

                    ServerMessage asteroidDelta = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.EntityDelta
                            && message.Entities?.Any(entity => entity.PrototypeId == "asteroid_small") == true,
                        NetworkTimeout);
                    long asteroidEntityId = Assert.Single(
                        asteroidDelta.Entities!, entity => entity.PrototypeId == "asteroid_small").EntityId;

                    for (int extraction = 0; extraction < 2; extraction++)
                    {
                        long requestId = 9702 + extraction;
                        await miner.SendAsync(new ClientAsteroidMiningCommand(
                            NetworkMessageTypes.MineAsteroid,
                            RequestId: requestId,
                            AsteroidEntityId: asteroidEntityId));
                        ServerMessage extractionResult = await miner.ReadUntilAsync(
                            message => message.Type == NetworkMessageTypes.CommandResult
                                && message.RequestId == requestId,
                            NetworkTimeout);
                        Assert.True(extractionResult.Accepted, extractionResult.Message);
                    }

                    await miner.SendAsync(new ClientStationCargoTransferCommand(
                        NetworkMessageTypes.TransferCargoToStation,
                        RequestId: 9704,
                        StationEntityId: outpostEntityId));
                    ServerMessage delivery = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9704,
                        NetworkTimeout);
                    Assert.True(delivery.Accepted, delivery.Message);
                    Assert.Contains("Доставлено 50 ед.", delivery.Message, StringComparison.OrdinalIgnoreCase);

                    ServerMessage stockedStorage = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                            && message.StationStorage?.EntityId == outpostEntityId
                            && message.StationStorage.Resources.Any(resource =>
                                resource.ResourceId == "iron_ore" && resource.Amount == 50),
                        NetworkTimeout);
                    Assert.True(stockedStorage.StationStorage!.IsValid);

                    await miner.SendAsync(new ClientCommand(
                        NetworkMessageTypes.DamageBlock,
                        RequestId: 9705,
                        OriginX: 0f,
                        OriginY: 2f,
                        OriginZ: 0f,
                        DirectionX: -1f,
                        DirectionY: 0f,
                        DirectionZ: 0f,
                        BlockId: 0));
                    ServerMessage shot = await miner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9705,
                        NetworkTimeout);
                    Assert.True(shot.Accepted, shot.Message);
                    Assert.Contains("запущено снарядов 1/1", shot.Message, StringComparison.OrdinalIgnoreCase);

                    _ = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.WorldDelta && message.Blocks is { Length: > 0 },
                        NetworkTimeout);

                    await owner.SendAsync(new ClientStationShipRepairCommand(
                        NetworkMessageTypes.RepairShipAtStation,
                        RequestId: 9706,
                        StationEntityId: outpostEntityId));
                    ServerMessage repair = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9706,
                        NetworkTimeout);
                    Assert.True(repair.Accepted, repair.Message);
                    Assert.Contains("восстановлено 10 ед. прочности", repair.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("Стоимость: 1 iron_ore", repair.Message, StringComparison.OrdinalIgnoreCase);

                    ServerMessage remainingStorage = await owner.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                            && message.StationStorage?.EntityId == outpostEntityId
                            && message.StationStorage.Resources.Any(resource =>
                                resource.ResourceId == "iron_ore" && resource.Amount == 49),
                        NetworkTimeout);
                    Assert.True(remainingStorage.StationStorage!.IsValid);
                    Assert.Equal(49, Assert.Single(remainingStorage.StationStorage.Resources).Amount);
                }

                await WaitForPlayerDisconnectAsync(server);
            }

            // RunningServer.DisposeAsync выполняет финальный зашифрованный snapshot всех секторов.
            // Новый TcpGameServer ниже заново создаёт identity/account registries и загружает тот же диск.
            await using (RunningServer restarted = RunningServer.Start(
                persistenceDirectory,
                developerKey: developerKey,
                withWeaponModule: true,
                withMiningModule: true))
            {
                await using TestPeer afterRestart = await TestPeer.ConnectAsync(restarted, ownerKey);
                Assert.Equal(ownerPlayerId, afterRestart.Handshake.PlayerId);

                _ = await afterRestart.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                ServerMessage initialEntities = await afterRestart.ReadExpectedAsync(
                    NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                Assert.Equal(ownerShipEntityId, initialEntities.ControlledEntityId);

                await afterRestart.SendAsync(new ClientModeChange(
                    NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
                ServerMessage restoredWorld = await afterRestart.ReadExpectedAsync(
                    NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                ServerMessage publishResult = await afterRestart.ReadUntilAsync(
                    message => message.Type == NetworkMessageTypes.CommandResult,
                    NetworkTimeout);
                Assert.True(publishResult.Accepted, publishResult.Message);

                ushort hullId = restarted.Content.Blocks.Get("block_hull").Id;
                BlockState restoredHull = Assert.Single(
                    restoredWorld.Blocks!, block => block.BlockId == hullId);
                Assert.Equal(
                    restarted.Content.Blocks.Get("block_hull").MaxHealth,
                    restoredHull.Health);

                ServerMessage restoredStorage = await afterRestart.ReadUntilAsync(
                    message => message.Type == NetworkMessageTypes.StationStorageSnapshot
                        && message.StationStorage?.EntityId == outpostEntityId
                        && message.StationStorage.Resources.Any(resource =>
                            resource.ResourceId == "iron_ore" && resource.Amount == 49),
                    NetworkTimeout);
                Assert.True(restoredStorage.StationStorage!.IsValid);
                Assert.Equal(49, Assert.Single(restoredStorage.StationStorage.Resources).Amount);
            }
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory))
                Directory.Delete(persistenceDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task StationCargoAndRepairCommands_AreRejectedWhenAsteroidBlocksLineOfSight()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(developerKey: developerKey);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        await peer.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage publish = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(publish.Accepted, publish.Message);

        ServerMessage outpostDelta = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "station_mining_outpost") == true,
            NetworkTimeout);
        long outpostId = Assert.Single(
            outpostDelta.Entities!, entity => entity.PrototypeId == "station_mining_outpost").EntityId;

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9811,
            Command: "spawnasteroid"));
        ServerMessage spawn = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9811,
            NetworkTimeout);
        Assert.True(spawn.Accepted, spawn.Message);

        // A developer asteroid spawns 22 m in front of the ship and moves toward it
        // at 5 m/s. After two seconds it sits between the ship and the outpost at 16 m.
        await Task.Delay(TimeSpan.FromSeconds(2));

        await peer.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9812,
            StationEntityId: outpostId));
        ServerMessage blockedTransfer = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9812,
            NetworkTimeout);
        Assert.False(blockedTransfer.Accepted);
        Assert.Contains("путь к станции перекрыт", blockedTransfer.Message, StringComparison.OrdinalIgnoreCase);

        await peer.SendAsync(new ClientStationShipRepairCommand(
            NetworkMessageTypes.RepairShipAtStation,
            RequestId: 9813,
            StationEntityId: outpostId));
        ServerMessage blockedRepair = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9813,
            NetworkTimeout);
        Assert.False(blockedRepair.Accepted);
        Assert.Contains("путь к станции перекрыт", blockedRepair.Message, StringComparison.OrdinalIgnoreCase);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9814,
            Command: "arena_reset"));
        ServerMessage reset = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9814,
            NetworkTimeout);
        Assert.True(reset.Accepted, reset.Message);

        // With the obstruction removed, both commands reach their next validation:
        // cargo is empty and the station has no ore for repairs yet.
        await peer.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9815,
            StationEntityId: outpostId));
        ServerMessage clearTransfer = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9815,
            NetworkTimeout);
        Assert.False(clearTransfer.Accepted);
        Assert.Contains("грузовой отсек пуст", clearTransfer.Message, StringComparison.OrdinalIgnoreCase);

        await peer.SendAsync(new ClientStationShipRepairCommand(
            NetworkMessageTypes.RepairShipAtStation,
            RequestId: 9816,
            StationEntityId: outpostId));
        ServerMessage clearRepair = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9816,
            NetworkTimeout);
        Assert.False(clearRepair.Accepted);
        Assert.Contains("нет iron_ore", clearRepair.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StationRepair_IsRejectedInPrivateBuilderRoom()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.ConnectAsync(server);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        await peer.SendAsync(new ClientStationShipRepairCommand(
            NetworkMessageTypes.RepairShipAtStation,
            RequestId: 9610,
            StationEntityId: 1));
        ServerMessage result = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9610,
            NetworkTimeout);

        Assert.False(result.Accepted);
        Assert.Contains("строительной комнате", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AsteroidMining_IsRejectedInPrivateBuilderRoom()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.ConnectAsync(server);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9310,
            AsteroidEntityId: 1));

        ServerMessage result = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9310,
            NetworkTimeout);

        Assert.False(result.Accepted);
        Assert.Contains("строительной комнате", result.Message, StringComparison.OrdinalIgnoreCase);

        await peer.SendAsync(new ClientStationCargoTransferCommand(
            NetworkMessageTypes.TransferCargoToStation,
            RequestId: 9314,
            StationEntityId: 1));
        ServerMessage transferResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9314,
            NetworkTimeout);
        Assert.False(transferResult.Accepted);
        Assert.Contains("строительной комнате", transferResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AsteroidMining_IsRejectedWhenShipHasNoMiningModule()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(
            developerKey: developerKey,
            withWeaponModule: true);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        long asteroidId = await PublishShipAndSpawnAsteroidAsync(peer, 9311);
        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9313,
            AsteroidEntityId: asteroidId));

        ServerMessage result = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9313,
            NetworkTimeout);

        Assert.False(result.Accepted);
        Assert.Contains("нет добывающего лазерного модуля", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AsteroidMining_IsRejectedWhenAnotherAsteroidBlocksLineOfSight()
    {
        using ECDsa developerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(
            developerKey: developerKey,
            withMiningModule: true);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, developerKey);

        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        long nearAsteroidId = await PublishShipAndSpawnAsteroidAsync(peer, 9320);

        // Developer asteroids move toward the ship at 5 m/s. Let the first target move
        // closer before placing a second asteroid at the default spawn point.
        await Task.Delay(TimeSpan.FromSeconds(1));

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: 9321,
            Command: "spawnasteroid"));
        ServerMessage secondSpawn = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9321,
            NetworkTimeout);
        Assert.True(secondSpawn.Accepted, secondSpawn.Message);

        ServerMessage secondAsteroidDelta = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity =>
                    entity.PrototypeId == "asteroid_small"
                    && entity.EntityId != nearAsteroidId) == true,
            NetworkTimeout);
        long farAsteroidId = Assert.Single(
            secondAsteroidDelta.Entities!,
            entity => entity.PrototypeId == "asteroid_small"
                && entity.EntityId != nearAsteroidId).EntityId;

        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9322,
            AsteroidEntityId: farAsteroidId));
        ServerMessage blockedMining = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9322,
            NetworkTimeout);

        Assert.False(blockedMining.Accepted);
        Assert.Contains("путь к астероиду перекрыт", blockedMining.Message, StringComparison.OrdinalIgnoreCase);

        // The closer asteroid remains mineable; the farther target is behind it.
        await peer.SendAsync(new ClientAsteroidMiningCommand(
            NetworkMessageTypes.MineAsteroid,
            RequestId: 9323,
            AsteroidEntityId: nearAsteroidId));
        ServerMessage clearMining = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9323,
            NetworkTimeout);

        Assert.True(clearMining.Accepted, clearMining.Message);
        Assert.Contains("Добыто 25 ед.", clearMining.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuilderWeaponGroupAssignment_IsServerValidatedAndUsedAfterPublishing()
    {
        using ECDsa firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa secondKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(withWeaponModule: true);
        await using TestPeer first = await TestPeer.ConnectAsync(server, firstKey);
        await using TestPeer second = await TestPeer.ConnectAsync(server, secondKey);

        ServerMessage firstWorld = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        long secondShipId = secondEntities.ControlledEntityId;
        ushort weaponBlockId = server.Content.Blocks.Get("block_weapon").Id;
        BlockState weaponBlock = Assert.Single(
            firstWorld.Blocks!,
            block => block.BlockId == weaponBlockId);
        WeaponGroupState weaponGroup = Assert.Single(
            firstWorld.WeaponGroups!,
            state => state.LegacyCell == new BlockCell(weaponBlock.X, weaponBlock.Y, weaponBlock.Z));
        Assert.Equal(1, weaponGroup.Group);

        await first.SendAsync(new ClientWeaponGroupAssignmentCommand(
            NetworkMessageTypes.SetWeaponGroup,
            RequestId: 9200,
            LegacyCells: [new BlockCell(weaponBlock.X, weaponBlock.Y, weaponBlock.Z)],
            SpatialInstanceIds: [],
            Group: 4));

        ServerMessage assignment = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9200,
            NetworkTimeout);
        Assert.True(assignment.Accepted, assignment.Message);
        Assert.Contains("Группа 4 назначена", assignment.Message, StringComparison.OrdinalIgnoreCase);
        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);

        await first.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstPublish = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 0,
            NetworkTimeout);
        Assert.True(firstPublish.Accepted, firstPublish.Message);

        await second.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondPublish = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 0,
            NetworkTimeout);
        Assert.True(secondPublish.Accepted, secondPublish.Message);

        ServerMessage joined = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == secondShipId) == true
                && message.RemoteShips?.Any(ship => ship.EntityId == secondShipId) == true,
            NetworkTimeout);
        RemoteShipState baselineTarget =
            Assert.Single(joined.RemoteShips!, ship => ship.EntityId == secondShipId);

        await first.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9201,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0,
            WeaponGroup: 4));

        ServerMessage shotResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9201,
            NetworkTimeout);
        Assert.True(shotResult.Accepted, shotResult.Message);
        Assert.Contains("запущено снарядов 1/1", shotResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage muzzleFlash = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "effect_muzzle_flash") == true,
            NetworkTimeout);
        Assert.Contains(muzzleFlash.Entities!, entity => entity.PrototypeId == "effect_muzzle_flash");

        ServerMessage impactFlash = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "effect_projectile_impact") == true,
            NetworkTimeout);
        Assert.Contains(impactFlash.Entities!, entity => entity.PrototypeId == "effect_projectile_impact");

        ServerMessage remoteDamage = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && (
                    message.RemoteShipDeltas?.Any(delta =>
                        delta.EntityId == secondShipId
                        && (delta.BlockChanges.Length > 0
                            || delta.SpatialBlockChanges.Length > 0
                            || delta.RemovedSpatialBlockIds.Length > 0)) == true
                    || message.RemoteShips?.Any(snapshot =>
                        snapshot.EntityId == secondShipId
                        && (!snapshot.Blocks.SequenceEqual(baselineTarget.Blocks)
                            || !(snapshot.SpatialBlocks ?? []).SequenceEqual(baselineTarget.SpatialBlocks ?? []))) == true),
            NetworkTimeout);
        Assert.NotNull(remoteDamage);
    }

    [Fact]
    public async Task WeaponFire_DamagesAnotherPlayersShipAndReplicatesTheHit()
    {
        using ECDsa firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa secondKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(withWeaponModule: true);
        await using TestPeer first = await TestPeer.ConnectAsync(server, firstKey);
        await using TestPeer second = await TestPeer.ConnectAsync(server, secondKey);

        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        long firstShipId = firstEntities.ControlledEntityId;
        long secondShipId = secondEntities.ControlledEntityId;
        Assert.NotEqual(firstShipId, secondShipId);

        // Сразу после входа оба клиента находятся в личной Builder-комнате.
        // Для боевого сценария каждый публикует свою конструкцию в общий сектор.
        await first.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstPublish = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(firstPublish.Accepted, firstPublish.Message);

        await second.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondPublish = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(secondPublish.Accepted, secondPublish.Message);

        // Дожидаемся, пока первый клиент получит реплику второго корабля в общем секторе.
        ServerMessage joined = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == secondShipId) == true
                && message.RemoteShips?.Any(ship => ship.EntityId == secondShipId) == true,
            NetworkTimeout);
        RemoteShipState baselineTarget =
            Assert.Single(joined.RemoteShips!, ship => ship.EntityId == secondShipId);

        // A client cannot fire a module that is not assigned to the requested group.
        await first.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9100,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0,
            WeaponGroup: 2));
        ServerMessage unavailableGroup = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9100,
            NetworkTimeout);
        Assert.False(unavailableGroup.Accepted);
        Assert.Contains("группе 2", unavailableGroup.Message, StringComparison.OrdinalIgnoreCase);

        await first.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9101,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0));

        ServerMessage shotResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9101,
            NetworkTimeout);
        Assert.True(shotResult.Accepted, shotResult.Message);
        Assert.Contains("запущено снарядов 1/1", shotResult.Message, StringComparison.OrdinalIgnoreCase);

        // Сообщение с геометрией может прийти до или после CommandResult. ReadUntilAsync
        // сохраняет неподходящие сообщения в буфере, поэтому порядок доставки не влияет на тест.
        ServerMessage remoteDamage = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && (
                    message.RemoteShipDeltas?.Any(delta =>
                        delta.EntityId == secondShipId
                        && (delta.BlockChanges.Length > 0
                            || delta.SpatialBlockChanges.Length > 0
                            || delta.RemovedSpatialBlockIds.Length > 0)) == true
                    || message.RemoteShips?.Any(snapshot =>
                        snapshot.EntityId == secondShipId
                        && (!snapshot.Blocks.SequenceEqual(baselineTarget.Blocks)
                            || !(snapshot.SpatialBlocks ?? []).SequenceEqual(baselineTarget.SpatialBlocks ?? []))) == true),
            NetworkTimeout);

        if (remoteDamage.RemoteShipDeltas?.FirstOrDefault(delta => delta.EntityId == secondShipId) is { } targetDelta)
        {
            Assert.True(
                targetDelta.BlockChanges.Length > 0
                || targetDelta.SpatialBlockChanges.Length > 0
                || targetDelta.RemovedSpatialBlockIds.Length > 0,
                "Сервер прислал пустую geometry delta вместо повреждённого состояния.");
        }
        else
        {
            RemoteShipState updatedTarget =
                Assert.Single(remoteDamage.RemoteShips!, snapshot => snapshot.EntityId == secondShipId);
            bool legacyGeometryChanged =
                !updatedTarget.Blocks.SequenceEqual(baselineTarget.Blocks);
            bool spatialGeometryChanged =
                !(updatedTarget.SpatialBlocks ?? []).SequenceEqual(baselineTarget.SpatialBlocks ?? []);
            Assert.True(
                legacyGeometryChanged || spatialGeometryChanged,
                "Snapshot пришёл, но ни legacy-, ни spatial-геометрия цели не изменилась после попадания.");
        }

        // Владелец корабля получает WorldDelta для своей локальной геометрии, а не только удалённый snapshot.
        ServerMessage ownerDamage = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.WorldDelta
                && message.Blocks is { Length: > 0 },
            NetworkTimeout);
        Assert.NotEmpty(ownerDamage.Blocks!);

        // Последующие серверные снаряды повреждают корпус и затем уничтожают ядро.
        // Пауза держит частоту команд ниже серверного token bucket.
        for (int shot = 0; shot < 8; shot++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(550));
            long requestId = 9200 + shot;
            await first.SendAsync(new ClientCommand(
                NetworkMessageTypes.DamageBlock,
                RequestId: requestId,
                OriginX: 0f,
                OriginY: 2f,
                OriginZ: 0f,
                DirectionX: -1f,
                DirectionY: 0f,
                DirectionZ: 0f,
                BlockId: 0));

            ServerMessage followUpShot = await first.ReadUntilAsync(
                message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == requestId,
                NetworkTimeout);
            Assert.True(followUpShot.Accepted, followUpShot.Message);
        }

        ServerMessage destroyedNotice = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult
                && message.Message.Contains("Ваш корабль уничтожен", StringComparison.Ordinal),
            NetworkTimeout);
        Assert.True(destroyedNotice.Accepted);

        ServerMessage targetDespawn = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.RemovedEntityIds?.Contains(secondShipId) == true,
            NetworkTimeout);
        Assert.Contains(secondShipId, targetDespawn.RemovedEntityIds!);

        // Владелец открывает свою Builder-комнату и публикует новый корпус.
        await second.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Builder));
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage builderOpened = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(builderOpened.Accepted, builderOpened.Message);
        Assert.Contains("строительная комната", builderOpened.Message, StringComparison.OrdinalIgnoreCase);

        await second.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        ServerMessage recoveredWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        Assert.NotEmpty(recoveredWorld.Blocks!);
        ServerMessage recoveryResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult
                && message.Message.Contains("Корабль опубликован", StringComparison.Ordinal),
            NetworkTimeout);
        Assert.True(recoveryResult.Accepted, recoveryResult.Message);

        // Та же ECS-сущность возвращается в сектор, наблюдатель снова получает её геометрию.
        ServerMessage recoveredRemote = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.RemoteShips?.Any(remote => remote.EntityId == secondShipId && remote.Blocks.Length >= 3) == true,
            NetworkTimeout);
        RemoteShipState recoveredShip = Assert.Single(
            recoveredRemote.RemoteShips!, remote => remote.EntityId == secondShipId);
        Assert.Equal(3, recoveredShip.Blocks.Length);
    }


    [Fact]
    public async Task WeaponFire_FiresEveryReadyModuleInTheSelectedGroupAsOneSalvo()
    {
        using ECDsa firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa secondKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using RunningServer server = RunningServer.Start(
            withWeaponModule: true,
            withWeaponSalvo: true);
        await using TestPeer first = await TestPeer.ConnectAsync(server, firstKey);
        await using TestPeer second = await TestPeer.ConnectAsync(server, secondKey);

        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long secondShipId = secondEntities.ControlledEntityId;

        await first.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstPublish = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(firstPublish.Accepted, firstPublish.Message);

        await second.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondPublish = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(secondPublish.Accepted, secondPublish.Message);

        ServerMessage joined = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == secondShipId) == true
                && message.RemoteShips?.Any(ship => ship.EntityId == secondShipId) == true,
            NetworkTimeout);
        RemoteShipState baselineTarget =
            Assert.Single(joined.RemoteShips!, ship => ship.EntityId == secondShipId);

        await first.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9300,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0,
            WeaponGroup: 2));
        ServerMessage unavailableGroup = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9300,
            NetworkTimeout);
        Assert.False(unavailableGroup.Accepted);

        await first.SendAsync(new ClientCommand(
            NetworkMessageTypes.DamageBlock,
            RequestId: 9301,
            OriginX: 0f,
            OriginY: 2f,
            OriginZ: 0f,
            DirectionX: -1f,
            DirectionY: 0f,
            DirectionZ: 0f,
            BlockId: 0,
            WeaponGroup: 1));
        ServerMessage salvoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 9301,
            NetworkTimeout);

        Assert.True(salvoResult.Accepted, salvoResult.Message);
        Assert.Contains("Залп группы 1: запущено снарядов 2/2", salvoResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage remoteDamage = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && (
                    message.RemoteShipDeltas?.Any(delta =>
                        delta.EntityId == secondShipId
                        && (delta.BlockChanges.Length > 0
                            || delta.SpatialBlockChanges.Length > 0
                            || delta.RemovedSpatialBlockIds.Length > 0)) == true
                    || message.RemoteShips?.Any(snapshot =>
                        snapshot.EntityId == secondShipId
                        && (!snapshot.Blocks.SequenceEqual(baselineTarget.Blocks)
                            || !(snapshot.SpatialBlocks ?? []).SequenceEqual(baselineTarget.SpatialBlocks ?? []))) == true),
            NetworkTimeout);
        Assert.NotNull(remoteDamage);

        ServerMessage ownerDamage = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.WorldDelta
                && message.Blocks is { Length: > 0 },
            NetworkTimeout);
        Assert.NotEmpty(ownerDamage.Blocks!);
    }


    [Fact]
    public async Task TwoClients_KeepBuilderPrivateAndPublishShipGeometryToSectorPeers()
    {
        await using RunningServer server = RunningServer.Start(withPropulsionModules: true);
        await using TestPeer first = await TestPeer.ConnectAsync(server);
        await using TestPeer second = await TestPeer.ConnectAsync(server);

        ServerMessage firstWorld = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        Assert.Equal(4, firstWorld.Blocks!.Length);
        Assert.Single(firstEntities.Entities!);
        Assert.Equal(GalaxyRegistry.HomeSectorId, firstEntities.ControlledSectorId);
        Assert.Equal(new SectorCoordinates(0, 0, 0), firstEntities.ControlledSectorCoordinates);
        long firstEntityId = firstEntities.ControlledEntityId;
        Assert.Contains(firstEntities.Entities!, entity => entity.EntityId == firstEntityId);

        ServerMessage secondWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        Assert.Equal(4, secondWorld.Blocks!.Length);
        Assert.Equal(2, secondEntities.Entities!.Length);
        Assert.Contains(secondEntities.Entities, entity => entity.EntityId == firstEntityId);

        Assert.Equal(GalaxyRegistry.HomeSectorId, secondEntities.ControlledSectorId);
        Assert.Equal(new SectorCoordinates(0, 0, 0), secondEntities.ControlledSectorCoordinates);
        long secondEntityId = secondEntities.ControlledEntityId;
        Assert.NotEqual(firstEntityId, secondEntityId);
        Assert.Equal(2, secondEntities.RemoteShips!.Length);

        // The first player must learn about the second ship through a server delta.
        ServerMessage joined;
        try
        {
            joined = await first.ReadUntilAsync(
                message => message.Type == NetworkMessageTypes.EntityDelta
                    && message.Entities?.Any(entity => entity.EntityId == secondEntityId) == true,
                NetworkTimeout);
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException(
                "Timed out waiting for the join EntityDelta. " +
                $"clients={server.ConnectedClientCount}, activeSectors={server.ActiveSectorRuntimeCount}, " +
                $"simulationTicks={server.SimulationUpdateCount}, " +
                $"replicationPasses={server.EntityReplicationPassCount}, " +
                $"deltaMessages={server.EntityDeltaMessageCount}, " +
                $"lastSimulationException={server.LastSimulationException}",
                exception);
        }
        Assert.Contains(joined.RemoteShips!, ship => ship.EntityId == secondEntityId);
        RemoteShipState joinedSecondShip = joined.RemoteShips!.Single(ship => ship.EntityId == secondEntityId);
        Assert.Equal(4, joinedSecondShip.Blocks.Length);
        Assert.Equal(2, joinedSecondShip.SpatialBlocks?.Length);

        // Each session starts in its own Builder space. Editing it must not produce
        // a WorldDelta or changed remote geometry for another player.
        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        await second.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 41,
            Edits: [new BlockEdit(6, 4, 4, hullId)]));

        ServerMessage editResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 41,
            NetworkTimeout);
        Assert.True(editResult.Accepted, editResult.Message);

        ServerMessage privateDelta = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Contains(privateDelta.Blocks!, block =>
            block.X == 6 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);

        await second.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 42));
        ServerMessage undoResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 42,
            NetworkTimeout);
        Assert.True(undoResult.Accepted, undoResult.Message);
        ServerMessage undoneWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState removedByUndo = Assert.Single(undoneWorld.Blocks!);
        Assert.Equal(new BlockState(6, 4, 4, 0, 0), removedByUndo);

        await second.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.RedoBuilderEdit, RequestId: 43));
        ServerMessage redoResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 43,
            NetworkTimeout);
        Assert.True(redoResult.Accepted, redoResult.Message);
        ServerMessage redoneWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState restoredByRedo = Assert.Single(redoneWorld.Blocks!);
        Assert.Equal(new BlockState(6, 4, 4, hullId, server.Content.Blocks.Find(hullId)!.MaxHealth), restoredByRedo);

        // Bulk replacement is authoritative and stays inside the owner's Builder room.
        BlockDefinition replacementDefinition = server.Content.Blocks.Buildable.First(definition =>
            definition.Id != hullId
            && !definition.IsCore
            && definition.Shape == BlockShapeKind.Box
            && definition.AllowsSize(Vector3.One));
        await second.SendAsync(new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes,
            RequestId: 44,
            LegacyCells: [new BlockCell(6, 4, 4)],
            SpatialInstanceIds: [],
            ReplacementBlockId: replacementDefinition.Id));

        ServerMessage replaceResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 44,
            NetworkTimeout);
        Assert.True(replaceResult.Accepted, replaceResult.Message);
        Assert.Contains("Заменено", replaceResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage replacedWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState replacedBlock = Assert.Single(replacedWorld.Blocks!);
        Assert.Equal(new BlockState(
            6, 4, 4, replacementDefinition.Id,
            replacementDefinition.GetMaximumHealth(BlockDimensions.Unit)), replacedBlock);

        await second.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 45));
        ServerMessage replacementUndo = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 45,
            NetworkTimeout);
        Assert.True(replacementUndo.Accepted, replacementUndo.Message);
        ServerMessage replacementUndoWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState revertedReplacement = Assert.Single(replacementUndoWorld.Blocks!);
        Assert.Equal(new BlockState(
            6, 4, 4, hullId, server.Content.Blocks.Find(hullId)!.MaxHealth), revertedReplacement);

        await second.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.RedoBuilderEdit, RequestId: 46));
        ServerMessage replacementRedo = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 46,
            NetworkTimeout);
        Assert.True(replacementRedo.Accepted, replacementRedo.Message);
        ServerMessage replacementRedoWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState reappliedReplacement = Assert.Single(replacementRedoWorld.Blocks!);
        Assert.Equal(new BlockState(
            6, 4, 4, replacementDefinition.Id,
            replacementDefinition.GetMaximumHealth(BlockDimensions.Unit)), reappliedReplacement);

        Assert.False(await first.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(200)));

        // Leaving Builder publishes the validated layout. Only then does the peer
        // receive the updated geometry for the second player's gameplay ship.
        await second.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));

        ServerMessage publishedWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        Assert.Equal(5, publishedWorld.Blocks!.Length);

        ServerMessage publishResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("опубликован", publishResult.Message, StringComparison.OrdinalIgnoreCase);

        RemoteShipState initialSecondShip = joined.RemoteShips!
            .Single(ship => ship.EntityId == secondEntityId);
        ServerMessage publishedGeometry = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && (message.RemoteShips?.Any(ship =>
                        ship.EntityId == secondEntityId && ship.Blocks.Length == 5) == true
                    || message.RemoteShipDeltas?.Any(delta =>
                        delta.EntityId == secondEntityId
                        && delta.BlockChanges.Any(block => block.BlockId == hullId)) == true),
            NetworkTimeout);
        if (publishedGeometry.RemoteShips?.SingleOrDefault(ship => ship.EntityId == secondEntityId) is RemoteShipState publishedShip)
        {
            Assert.Equal(5, publishedShip.Blocks.Length);
        }
        else
        {
            RemoteShipGeometryDelta publishDelta = publishedGeometry.RemoteShipDeltas!
                .Single(delta => delta.EntityId == secondEntityId);
            Assert.Equal(initialSecondShip.GeometryRevision, publishDelta.BaseGeometryRevision);
            Assert.Contains(publishDelta.BlockChanges, block => block.BlockId == hullId);
        }

        // Both clients leave their private Builder rooms before a sector transition.
        await first.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        ServerMessage firstPublishedWorld = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        Assert.Equal(4, firstPublishedWorld.Blocks!.Length);
        ServerMessage firstPublishResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("опубликован", firstPublishResult.Message, StringComparison.OrdinalIgnoreCase);

        // The second player can now move the published ship through server-authoritative
        // input. The first client must receive a changed Transform through EntityDelta.
        EntityTransformState initialSecondTransform =
            secondEntities.Entities.Single(entity => entity.EntityId == secondEntityId);
        await second.SendAsync(new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            Sequence: 1,
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f)));

        ServerMessage movement;
        try
        {
            movement = await first.ReadUntilAsync(
                message => message.Type == NetworkMessageTypes.EntityDelta
                    && message.Entities?.Any(entity =>
                        entity.EntityId == secondEntityId
                        && entity.Position.Z < initialSecondTransform.Position.Z - 0.001f) == true,
                NetworkTimeout);
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException(
                "Timed out waiting for the ship to move forward after throttle input. " +
                $"initialPosition={initialSecondTransform.Position}, clients={server.ConnectedClientCount}, " +
                $"activeSectors={server.ActiveSectorRuntimeCount}, simulationTicks={server.SimulationUpdateCount}, " +
                $"replicationPasses={server.EntityReplicationPassCount}, deltas={server.EntityDeltaMessageCount}, " +
                $"appliedShipInputs={server.AppliedShipInputCount}, " +
                $"lastSimulationException={server.LastSimulationException}",
                exception);
        }
        EntityTransformState movedSecondTransform =
            movement.Entities!.Single(entity => entity.EntityId == secondEntityId);
        Assert.True(movedSecondTransform.Position.Z < initialSecondTransform.Position.Z);

        // A/D sends lateral thrust through a rotated OBB thruster over the same authoritative TCP path.
        await second.SendAsync(new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            Sequence: 2,
            new ShipControlState(Throttle: 0f, Pitch: 0f, Yaw: 0f, Roll: 0f, Strafe: 1f)));

        ServerMessage strafeMovement = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity =>
                    entity.EntityId == secondEntityId
                    && entity.Position.X > movedSecondTransform.Position.X + 0.001f) == true,
            NetworkTimeout);
        EntityTransformState strafedSecondTransform =
            strafeMovement.Entities!.Single(entity => entity.EntityId == secondEntityId);

        Assert.True(strafedSecondTransform.Position.X > movedSecondTransform.Position.X);
        // Off-center lateral OBB thrust now creates a real moment around the ship COM.
        Assert.NotEqual(movedSecondTransform.Rotation, strafedSecondTransform.Rotation);

        // Space/Ctrl uses the vertically rotated OBB thruster and is also server-authoritative.
        await second.SendAsync(new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            Sequence: 3,
            new ShipControlState(
                Throttle: 0f, Pitch: 0f, Yaw: 0f, Roll: 0f, Vertical: 1f)));

        ServerMessage liftMovement = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity =>
                    entity.EntityId == secondEntityId
                    && entity.Position.Y > strafedSecondTransform.Position.Y + 0.001f) == true,
            NetworkTimeout);
        EntityTransformState liftedSecondTransform =
            liftMovement.Entities!.Single(entity => entity.EntityId == secondEntityId);

        Assert.True(liftedSecondTransform.Position.Y > strafedSecondTransform.Position.Y);
        // The vertically oriented OBB thruster also contributes its lever-arm moment.
        Assert.NotEqual(strafedSecondTransform.Rotation, liftedSecondTransform.Rotation);

        // Ordinary inter-sector travel is intentionally disabled while the test arena and
        // sector persistence are being stabilized. A normal hyperjump must not load a
        // second runtime or change the player's interest set.
        await second.SendAsync(new ClientSectorTransition(
            NetworkMessageTypes.ChangeSector,
            RequestId: 77,
            TargetX: 1,
            TargetY: 0,
            TargetZ: 0));

        ServerMessage disabledTravelResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 77,
            NetworkTimeout);
        Assert.False(disabledTravelResult.Accepted);
        Assert.Contains("отключены", disabledTravelResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GalaxyRegistry.HomeSectorId, secondEntities.ControlledSectorId);
        Assert.Equal(1, server.LoadedSectorRuntimeCount);
        Assert.Equal(1, server.ActiveSectorRuntimeCount);

        // Unknown destinations are rejected by the same freeze; they must not be
        // materialized as implicit sectors.
        await second.SendAsync(new ClientSectorTransition(
            NetworkMessageTypes.ChangeSector,
            RequestId: 79,
            TargetX: 99,
            TargetY: 0,
            TargetZ: 0));
        ServerMessage unknownSectorResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 79,
            NetworkTimeout);
        Assert.False(unknownSectorResult.Accepted);
        Assert.Contains("отключены", unknownSectorResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, server.LoadedSectorRuntimeCount);
        Assert.Equal(1, server.ActiveSectorRuntimeCount);

        // Disconnecting the owner no longer destroys the gameplay ship. It remains
        // in the shared sector, so the first client must not receive a despawn delta.
        await second.DisposeAsync();
        await first.AssertNoDespawnAsync(secondEntityId, TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task SpatialBuilderMirrorPlacement_IsCommittedAsOneServerTransaction()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.ConnectAsync(server);
        ServerMessage initialWorld = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        Assert.Empty(initialWorld.SpatialBlocks!);

        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        // The default test ship has a +X support block. Add its -X counterpart,
        // so both halves of the mirror pair have a real connection to the core.
        await peer.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 31_000,
            Edits: [new BlockEdit(3, 4, 4, hullId)]));
        ServerMessage supportResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 31_000,
            NetworkTimeout);
        Assert.True(supportResult.Accepted, supportResult.Message);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);

        var original = new SpatialBlockPlacementData(
            hullId,
            CenterX: 2f, CenterY: 0f, CenterZ: 0f,
            SizeX: 1f, SizeY: 2f, SizeZ: 0.25f,
            RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f,
            ShapeOverride: BlockShapeKind.Wedge);
        var mirrored = original with
        {
            CenterX = -2f,
            ShapeOverride = BlockShapeKind.MirroredWedge
        };

        // Обе стороны пары отправляются одной командой, а не двумя независимыми запросами.
        await peer.SendAsync(new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 31_001,
            Placements: [original, mirrored]));

        ServerMessage accepted = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 31_001,
            NetworkTimeout);
        Assert.True(accepted.Accepted, accepted.Message);
        ServerMessage delta = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState[] pair = delta.SpatialBlocks!
            .OrderBy(block => block.CenterX)
            .ToArray();
        Assert.Equal(2, pair.Length);
        Assert.Equal(BlockShapeKind.MirroredWedge, pair[0].ShapeOverride);
        Assert.Equal(BlockShapeKind.Wedge, pair[1].ShapeOverride);
        Assert.Equal(-2f, pair[0].CenterX, 4);
        Assert.Equal(2f, pair[1].CenterX, 4);

        // Пересекающаяся пара отклоняется целиком; половина размещения не остаётся в верфи.
        await peer.SendAsync(new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 31_002,
            Placements: [original, original]));
        ServerMessage rejected = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 31_002,
            NetworkTimeout);
        Assert.False(rejected.Accepted);
        Assert.False(await peer.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(150)));
    }

    [Fact]
    public async Task SpatialBuilderCommands_AreValidatedPrivatelyAndPublishedToSectorPeers()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer first = await TestPeer.ConnectAsync(server);
        ServerMessage firstWorld = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        Assert.Empty(firstWorld.SpatialBlocks!);
        long firstEntityId = firstEntities.ControlledEntityId;

        await using TestPeer second = await TestPeer.ConnectAsync(server);
        ServerMessage secondWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        Assert.Empty(secondWorld.SpatialBlocks!);
        long secondEntityId = secondEntities.ControlledEntityId;
        Assert.NotEqual(firstEntityId, secondEntityId);

        await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == secondEntityId) == true,
            NetworkTimeout);

        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        var initialPlacement = new SpatialBlockPlacementData(
            hullId,
            CenterX: 2f, CenterY: 0f, CenterZ: 0f,
            SizeX: 1f, SizeY: 2f, SizeZ: 0.25f,
            RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f,
            ShapeOverride: BlockShapeKind.Box);
        await first.SendAsync(new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 101,
            Placements: [initialPlacement]));

        ServerMessage placeResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 101,
            NetworkTimeout);
        Assert.True(placeResult.Accepted, placeResult.Message);
        ServerMessage firstPlacementDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState placed = Assert.Single(firstPlacementDelta.SpatialBlocks!);
        Assert.Equal(hullId, placed.BlockId);
        Assert.Equal(BlockShapeKind.Box, placed.ShapeOverride);
        Assert.Equal(2f, placed.CenterX, 4);
        Assert.Equal(1f, placed.SizeX, 4);
        long firstSpatialId = placed.InstanceId;

        // A server-side overlap check must reject the command and must not emit a state delta.
        var overlappingPlacement = new SpatialBlockPlacementData(
            hullId,
            CenterX: 2.25f, CenterY: 0f, CenterZ: 0f,
            SizeX: 1f, SizeY: 1f, SizeZ: 0.25f,
            RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f);
        await first.SendAsync(new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 102,
            Placements: [overlappingPlacement]));
        ServerMessage overlapResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 102,
            NetworkTimeout);
        Assert.False(overlapResult.Accepted);
        Assert.False(await first.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(150)));

        await first.SendAsync(new ClientSpatialBlockResizeCommand(
            NetworkMessageTypes.ResizeSpatialBlock,
            RequestId: 103,
            InstanceId: firstSpatialId,
            Face: SpatialBlockFace.PositiveX,
            SizeX: 2f, SizeY: 2f, SizeZ: 0.25f));
        ServerMessage resizeResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 103,
            NetworkTimeout);
        Assert.True(resizeResult.Accepted, resizeResult.Message);
        ServerMessage resizeDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState resized = Assert.Single(resizeDelta.SpatialBlocks!);
        Assert.Equal(firstSpatialId, resized.InstanceId);
        Assert.Equal(2f, resized.SizeX, 4);
        Assert.Equal(2.5f, resized.CenterX, 4);

        var secondPlacement = new SpatialBlockPlacementData(
            hullId,
            CenterX: 3.75f, CenterY: 0f, CenterZ: 0f,
            SizeX: 0.5f, SizeY: 0.5f, SizeZ: 0.25f,
            RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f);
        await first.SendAsync(new ClientSpatialBlockPlaceCommand(
            NetworkMessageTypes.PlaceSpatialBlocks,
            RequestId: 104,
            Placements: [secondPlacement]));
        ServerMessage secondPlaceResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 104,
            NetworkTimeout);
        Assert.True(secondPlaceResult.Accepted, secondPlaceResult.Message);
        ServerMessage secondPlacementDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Equal(2, secondPlacementDelta.SpatialBlocks!.Length);
        long secondSpatialId = secondPlacementDelta.SpatialBlocks.Single(block => block.InstanceId != firstSpatialId).InstanceId;

        await first.SendAsync(new ClientSpatialBlockTransformCommand(
            NetworkMessageTypes.TransformSpatialBlocks,
            RequestId: 105,
            InstanceIds: [secondSpatialId],
            Operation: SpatialBlockTransformKind.Move,
            X: 0f, Y: 0.5f, Z: 0f));
        ServerMessage moveResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 105,
            NetworkTimeout);
        Assert.True(moveResult.Accepted, moveResult.Message);
        ServerMessage moveDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState moved = Assert.Single(
            moveDelta.SpatialBlocks!, block => block.InstanceId == secondSpatialId);
        Assert.Equal(0.5f, moved.CenterY, 4);

        // Mixed commands are routed through one server transaction and invalid legacy
        // coordinates must reject the entire operation without moving the OBB member.
        await first.SendAsync(new ClientMixedBlockMoveCommand(
            NetworkMessageTypes.MoveMixedBlocks,
            RequestId: 107,
            LegacySources: [new BlockCell(-1, 0, 0)],
            SpatialInstanceIds: [secondSpatialId],
            DeltaX: 1, DeltaY: 0, DeltaZ: 0));
        ServerMessage mixedMoveRejected = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 107,
            NetworkTimeout);
        Assert.False(mixedMoveRejected.Accepted);
        Assert.False(await first.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(150)));

        await first.SendAsync(new ClientMixedBlockRotateCommand(
            NetworkMessageTypes.RotateMixedBlocks,
            RequestId: 108,
            LegacySources: [new BlockCell(-1, 0, 0)],
            SpatialInstanceIds: [secondSpatialId],
            Pivot: new BlockCell(-1, 0, 0),
            Axis: Engine.Structures.BlockRotationAxis.Y,
            QuarterTurns: 1));
        ServerMessage mixedRotateRejected = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 108,
            NetworkTimeout);
        Assert.False(mixedRotateRejected.Accepted);
        Assert.False(await first.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(150)));

        await first.SendAsync(new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            RequestId: 109,
            LegacyEdits: [new BlockEdit(-1, 0, 0, hullId)],
            SpatialPlacements:
            [
                new SpatialBlockPlacementData(
                    hullId,
                    CenterX: 10f, CenterY: 10f, CenterZ: 10f,
                    SizeX: 1f, SizeY: 1f, SizeZ: 1f,
                    RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f)
            ]));
        ServerMessage mixedPlaceRejected = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 109,
            NetworkTimeout);
        Assert.False(mixedPlaceRejected.Accepted);
        Assert.False(await first.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(150)));

        await first.SendAsync(new ClientSpatialBlockTransformCommand(
            NetworkMessageTypes.TransformSpatialBlocks,
            RequestId: 106,
            InstanceIds: [secondSpatialId],
            Operation: SpatialBlockTransformKind.Rotate,
            X: 3.75f, Y: 0.5f, Z: 1f,
            Axis: Engine.Structures.BlockRotationAxis.X,
            QuarterTurns: 0,
            AngleRadians: MathF.PI / 6f));
        ServerMessage rotateResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 106,
            NetworkTimeout);
        Assert.True(rotateResult.Accepted, rotateResult.Message);
        ServerMessage rotateDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState rotated = Assert.Single(
            rotateDelta.SpatialBlocks!, block => block.InstanceId == secondSpatialId);
        Assert.Equal(3.75f, rotated.CenterX, 4);
        Assert.Equal(1f, rotated.CenterY, 4);
        Assert.Equal(0.134f, rotated.CenterZ, 3);

        await first.SendAsync(new ClientSpatialBlockRemoveCommand(
            NetworkMessageTypes.RemoveSpatialBlocks,
            RequestId: 107,
            InstanceIds: [secondSpatialId]));
        ServerMessage removeResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 107,
            NetworkTimeout);
        Assert.True(removeResult.Accepted, removeResult.Message);
        ServerMessage removeDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        SpatialBlockState remaining = Assert.Single(removeDelta.SpatialBlocks!);
        Assert.Equal(firstSpatialId, remaining.InstanceId);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 108));
        ServerMessage spatialUndoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 108,
            NetworkTimeout);
        Assert.True(spatialUndoResult.Accepted, spatialUndoResult.Message);
        ServerMessage spatialUndoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Equal(2, spatialUndoDelta.SpatialBlocks!.Length);
        SpatialBlockState restoredSpatial = Assert.Single(
            spatialUndoDelta.SpatialBlocks, block => block.InstanceId == secondSpatialId);
        Assert.Equal(3.75f, restoredSpatial.CenterX, 4);
        Assert.Equal(1f, restoredSpatial.CenterY, 4);
        Assert.Equal(0.134f, restoredSpatial.CenterZ, 3);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.RedoBuilderEdit, RequestId: 109));
        ServerMessage spatialRedoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 109,
            NetworkTimeout);
        Assert.True(spatialRedoResult.Accepted, spatialRedoResult.Message);
        ServerMessage spatialRedoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Single(spatialRedoDelta.SpatialBlocks!);

        // Успешная смешанная вставка проходит через настоящий TLS/TCP сервер.
        // Legacy-ячея и свободный OBB должны примениться одной транзакцией.
        await first.SendAsync(new ClientMixedBlockPlaceCommand(
            NetworkMessageTypes.PlaceMixedBlocks,
            RequestId: 110,
            LegacyEdits: [new BlockEdit(4, 5, 4, hullId)],
            SpatialPlacements:
            [
                new SpatialBlockPlacementData(
                    hullId,
                    CenterX: 0f, CenterY: 2f, CenterZ: 0f,
                    SizeX: 1f, SizeY: 1f, SizeZ: 1f,
                    RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f)
            ]));
        ServerMessage mixedPlaceResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 110,
            NetworkTimeout);
        Assert.True(mixedPlaceResult.Accepted, mixedPlaceResult.Message);
        ServerMessage mixedPlaceDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState mixedLegacyBlock = Assert.Single(
            mixedPlaceDelta.Blocks!, block => block.X == 4 && block.Y == 5 && block.Z == 4);
        Assert.Equal(hullId, mixedLegacyBlock.BlockId);
        SpatialBlockState mixedSpatialBlock = Assert.Single(
            mixedPlaceDelta.SpatialBlocks!, block => block.InstanceId != firstSpatialId);
        Assert.Equal(0f, mixedSpatialBlock.CenterX, 4);
        Assert.Equal(2f, mixedSpatialBlock.CenterY, 4);

        // Undo removes both geometry types with one history command.
        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 111));
        ServerMessage mixedUndoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 111,
            NetworkTimeout);
        Assert.True(mixedUndoResult.Accepted, mixedUndoResult.Message);
        ServerMessage mixedUndoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState removedMixedLegacy = Assert.Single(
            mixedUndoDelta.Blocks!, block => block.X == 4 && block.Y == 5 && block.Z == 4);
        Assert.Equal((ushort)0, removedMixedLegacy.BlockId);
        Assert.Single(mixedUndoDelta.SpatialBlocks!, block => block.InstanceId == firstSpatialId);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.RedoBuilderEdit, RequestId: 112));
        ServerMessage mixedRedoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 112,
            NetworkTimeout);
        Assert.True(mixedRedoResult.Accepted, mixedRedoResult.Message);
        ServerMessage mixedRedoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Contains(mixedRedoDelta.Blocks!, block =>
            block.X == 4 && block.Y == 5 && block.Z == 4 && block.BlockId == hullId);
        Assert.Equal(2, mixedRedoDelta.SpatialBlocks!.Length);

        // Удаление смешанной группы использует grid-координаты для legacy и InstanceId для OBB.
        await first.SendAsync(new ClientMixedBlockRemoveCommand(
            NetworkMessageTypes.RemoveMixedBlocks,
            RequestId: 114,
            LegacyCells: [new BlockCell(4, 5, 4)],
            SpatialInstanceIds: [mixedSpatialBlock.InstanceId]));
        ServerMessage mixedRemoveResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 114,
            NetworkTimeout);
        Assert.True(mixedRemoveResult.Accepted, mixedRemoveResult.Message);
        ServerMessage mixedRemoveDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState removedByMixedCommand = Assert.Single(
            mixedRemoveDelta.Blocks!, block => block.X == 4 && block.Y == 5 && block.Z == 4);
        Assert.Equal((ushort)0, removedByMixedCommand.BlockId);
        Assert.Single(mixedRemoveDelta.SpatialBlocks!, block => block.InstanceId == firstSpatialId);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 115));
        ServerMessage mixedRemoveUndoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 115,
            NetworkTimeout);
        Assert.True(mixedRemoveUndoResult.Accepted, mixedRemoveUndoResult.Message);
        ServerMessage mixedRemoveUndoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Contains(mixedRemoveUndoDelta.Blocks!, block =>
            block.X == 4 && block.Y == 5 && block.Z == 4 && block.BlockId == hullId);
        Assert.Equal(2, mixedRemoveUndoDelta.SpatialBlocks!.Length);
        Assert.Contains(mixedRemoveUndoDelta.SpatialBlocks, block =>
            block.InstanceId == mixedSpatialBlock.InstanceId);

        // Возвращаем Builder-комнату в исходное состояние до проверки публикации.
        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 113));
        ServerMessage mixedRestoreResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 113,
            NetworkTimeout);
        Assert.True(mixedRestoreResult.Accepted, mixedRestoreResult.Message);
        ServerMessage mixedRestoreDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Single(mixedRestoreDelta.SpatialBlocks!);
        Assert.Contains(mixedRestoreDelta.Blocks!, block =>
            block.X == 4 && block.Y == 5 && block.Z == 4 && block.BlockId == 0);

        // The server reflects an existing legacy grid block and a selected spatial support
        // across the same arbitrary-plane-aware mirror API, without touching the peer's Builder.
        await Task.Delay(1_000); // Allow the shared Builder mutation token bucket to refill.
        await first.SendAsync(new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            RequestId: 116,
            LegacyCells: [new BlockCell(5, 4, 4)],
            SpatialInstanceIds: [firstSpatialId],
            PlaneNormalX: 1f,
            PlaneNormalY: 0f,
            PlaneNormalZ: 0f,
            PlaneOffset: 0f));
        ServerMessage mirrorResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 116,
            NetworkTimeout);
        Assert.True(mirrorResult.Accepted, mirrorResult.Message);
        ServerMessage mirrorDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState removedByMirror = Assert.Single(
            mirrorDelta.Blocks!, block => block.X == 5 && block.Y == 4 && block.Z == 4);
        Assert.Equal((ushort)0, removedByMirror.BlockId);
        Assert.Equal(2, mirrorDelta.SpatialBlocks!.Length);
        SpatialBlockState mirroredLegacy = Assert.Single(
            mirrorDelta.SpatialBlocks!, block => block.InstanceId != firstSpatialId);
        Assert.Equal(-1f, mirroredLegacy.CenterX, 4);
        Assert.Equal(0f, mirroredLegacy.CenterY, 4);
        Assert.Equal(0f, mirroredLegacy.CenterZ, 4);
        SpatialBlockState mirroredSupport = Assert.Single(
            mirrorDelta.SpatialBlocks, block => block.InstanceId == firstSpatialId);
        Assert.Equal(-2.5f, mirroredSupport.CenterX, 4);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 117));
        ServerMessage mirrorUndoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 117,
            NetworkTimeout);
        Assert.True(mirrorUndoResult.Accepted, mirrorUndoResult.Message);
        ServerMessage mirrorUndoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        BlockState restoredByMirrorUndo = Assert.Single(
            mirrorUndoDelta.Blocks!, block => block.X == 5 && block.Y == 4 && block.Z == 4);
        Assert.Equal(hullId, restoredByMirrorUndo.BlockId);
        SpatialBlockState[] afterMirrorUndo = mirrorUndoDelta.SpatialBlocks!;
        Assert.Single(afterMirrorUndo);
        Assert.Equal(firstSpatialId, afterMirrorUndo[0].InstanceId);
        Assert.Equal(2.5f, afterMirrorUndo[0].CenterX, 4);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.RedoBuilderEdit, RequestId: 118));
        ServerMessage mirrorRedoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 118,
            NetworkTimeout);
        Assert.True(mirrorRedoResult.Accepted, mirrorRedoResult.Message);
        ServerMessage mirrorRedoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Equal(2, mirrorRedoDelta.SpatialBlocks!.Length);
        SpatialBlockState redoneMirror = Assert.Single(
            mirrorRedoDelta.SpatialBlocks, block => block.InstanceId == mirroredLegacy.InstanceId);
        Assert.Equal(-1f, redoneMirror.CenterX, 4);
        SpatialBlockState redoneSupport = Assert.Single(
            mirrorRedoDelta.SpatialBlocks, block => block.InstanceId == firstSpatialId);
        Assert.Equal(-2.5f, redoneSupport.CenterX, 4);

        await first.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit, RequestId: 119));
        ServerMessage finalMirrorUndoResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 119,
            NetworkTimeout);
        Assert.True(finalMirrorUndoResult.Accepted, finalMirrorUndoResult.Message);
        ServerMessage finalMirrorUndoDelta = await first.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Equal(hullId, Assert.Single(finalMirrorUndoDelta.Blocks!,
            block => block.X == 5 && block.Y == 4 && block.Z == 4).BlockId);
        Assert.Single(finalMirrorUndoDelta.SpatialBlocks!, block => block.InstanceId == firstSpatialId);

        // Builder edits remain private. The peer must not receive the new OBB geometry before publish.
        Assert.False(await second.TryReadUnexpectedMessageAsync(TimeSpan.FromMilliseconds(200)));

        await first.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        ServerMessage publishedWorld = await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        SpatialBlockState published = Assert.Single(publishedWorld.SpatialBlocks!);
        Assert.Equal(firstSpatialId, published.InstanceId);
        Assert.Equal(2f, published.SizeX, 4);

        ServerMessage publishResult = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("опубликован", publishResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage remoteGeometry = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && (message.RemoteShips?.Any(ship =>
                        ship.EntityId == firstEntityId
                        && ship.SpatialBlocks?.Any(block => block.InstanceId == firstSpatialId) == true) == true
                    || message.RemoteShipDeltas?.Any(delta =>
                        delta.EntityId == firstEntityId
                        && delta.SpatialBlockChanges.Any(block => block.InstanceId == firstSpatialId)) == true),
            NetworkTimeout);
        SpatialBlockState remote = remoteGeometry.RemoteShips?.FirstOrDefault(ship => ship.EntityId == firstEntityId) is RemoteShipState full
            ? Assert.Single(full.SpatialBlocks!)
            : Assert.Single(remoteGeometry.RemoteShipDeltas!.Single(delta => delta.EntityId == firstEntityId)
                .SpatialBlockChanges);
        Assert.Equal(firstSpatialId, remote.InstanceId);
        Assert.Equal(2f, remote.SizeX, 4);
        Assert.Equal(2.5f, remote.CenterX, 4);
    }

    [Fact]
    public async Task RemoteShipGeometry_RecoveryRequestResetsDeltaBaselineAndLiveBuilderEditReplicates()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer first = await TestPeer.ConnectAsync(server);
        await using TestPeer second = await TestPeer.ConnectAsync(server);

        await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage firstEntities = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long firstEntityId = firstEntities.ControlledEntityId;

        await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage secondEntities = await second.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        long secondEntityId = secondEntities.ControlledEntityId;
        Assert.NotEqual(firstEntityId, secondEntityId);

        // A newly visible ship is always introduced by a full geometry baseline.
        ServerMessage joined = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.EntityId == secondEntityId) == true,
            NetworkTimeout);
        RemoteShipState initial = Assert.Single(joined.RemoteShips!, ship => ship.EntityId == secondEntityId);
        Assert.Equal(2, initial.Blocks.Length);

        ushort hullId = server.Content.Blocks.Get("block_hull").Id;

        // Publish a first Builder edit so that the ship has a known shared state.
        await second.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 220,
            Edits: [new BlockEdit(6, 4, 4, hullId)]));
        ServerMessage firstEditResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 220,
            NetworkTimeout);
        Assert.True(firstEditResult.Accepted, firstEditResult.Message);
        await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);

        await second.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        ServerMessage firstPublishedWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        Assert.Equal(3, firstPublishedWorld.Blocks!.Length);
        ServerMessage firstPublishResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("опубликован", firstPublishResult.Message, StringComparison.OrdinalIgnoreCase);

        // A recovery request must return a complete snapshot and establish a fresh
        // per-client baseline after publication (which may replace the structure instance).
        await first.SendAsync(new ClientRemoteShipSnapshotRequest(
            NetworkMessageTypes.RequestRemoteShipSnapshot,
            RequestId: 221,
            EntityId: secondEntityId,
            KnownGeometryRevision: initial.GeometryRevision));
        ServerMessage recovered = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.RemoteShipSnapshot && message.RequestId == 221,
            NetworkTimeout);
        RemoteShipState recoveredShip = Assert.Single(recovered.RemoteShips!, ship => ship.EntityId == secondEntityId);
        Assert.True(recoveredShip.GeometryRevision >= initial.GeometryRevision);
        Assert.Equal(3, recoveredShip.Blocks.Length);
        Assert.Contains(recoveredShip.Blocks, block =>
            block.X == 6 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);

        // Make a second, live change to an already-published ship. The remote peer
        // must receive a delta whose BaseGeometryRevision matches its recovered baseline.
        await second.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Builder));
        await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage builderModeResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("строитель", builderModeResult.Message, StringComparison.OrdinalIgnoreCase);

        await second.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 222,
            Edits: [new BlockEdit(7, 4, 4, hullId)]));
        ServerMessage secondEditResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 222,
            NetworkTimeout);
        Assert.True(secondEditResult.Accepted, secondEditResult.Message);
        await second.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);

        await second.SendAsync(new ClientModeChange(NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
        ServerMessage secondPublishedWorld = await second.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        Assert.Equal(4, secondPublishedWorld.Blocks!.Length);
        ServerMessage secondPublishResult = await second.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
            NetworkTimeout);
        Assert.Contains("опубликован", secondPublishResult.Message, StringComparison.OrdinalIgnoreCase);

        ServerMessage liveGeometry = await first.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.RemoteShipDeltas?.Any(delta =>
                    delta.EntityId == secondEntityId
                    && delta.BlockChanges.Any(block =>
                        block.X == 7 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId)) == true,
            NetworkTimeout);
        RemoteShipGeometryDelta geometryDelta = Assert.Single(
            liveGeometry.RemoteShipDeltas!, delta => delta.EntityId == secondEntityId);
        Assert.Equal(recoveredShip.GeometryRevision, geometryDelta.BaseGeometryRevision);
        Assert.True(geometryDelta.GeometryRevision > geometryDelta.BaseGeometryRevision);
        Assert.Contains(geometryDelta.BlockChanges, block =>
            block.X == 7 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);
    }

    [Fact]
    public async Task HandshakeLimit_RejectsExcessTlsConnectionsAndRecoversAfterCleanup()
    {
        await using RunningServer server = RunningServer.Start();
        var heldConnections = new List<(TcpClient Client, SslStream Stream)>();

        async Task<(TcpClient Client, SslStream Stream)> OpenTlsWithoutApplicationHandshakeAsync(IPAddress sourceAddress)
        {
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            client.Client.Bind(new IPEndPoint(sourceAddress, 0));
            try
            {
                using var timeout = new CancellationTokenSource(NetworkTimeout);
                await client.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port, timeout.Token);
                var transport = new SslStream(
                    client.GetStream(),
                    leaveInnerStreamOpen: false,
                    (_, certificate, _, errors) =>
                        CertificatePin.Validate(certificate, server.CertificateSha256, errors));

                try
                {
                    await transport.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, timeout.Token);
                    return (client, transport);
                }
                catch
                {
                    transport.Dispose();
                    throw;
                }
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        try
        {
            // Complete TLS for all 32 allowed handshakes, but deliberately do not
            // send the application handshake. Each connection therefore holds a
            // handshake slot until the test closes it.
            for (int i = 0; i < 32; i++)
            {
                // The independent per-IP authentication window permits 20 attempts;
                // use two loopback source addresses so this test isolates the 32-slot cap.
                IPAddress sourceAddress = IPAddress.Parse(i < 20 ? "127.0.0.2" : "127.0.0.3");
                heldConnections.Add(await OpenTlsWithoutApplicationHandshakeAsync(sourceAddress));
            }

            var overflowClient = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            overflowClient.Client.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.4"u8), 0));
            await overflowClient.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port);
            using (overflowClient)
            using (var overflowTransport = new SslStream(
                overflowClient.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, _, errors) =>
                    CertificatePin.Validate(certificate, server.CertificateSha256, errors)))
            using (var timeout = new CancellationTokenSource(NetworkTimeout))
            {
                Task handshake = overflowTransport.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    },
                    timeout.Token);

                Task completed = await Task.WhenAny(handshake, Task.Delay(NetworkTimeout));
                Assert.Same(handshake, completed);
                await Assert.ThrowsAnyAsync<Exception>(async () => await handshake);
            }
        }
        finally
        {
            foreach ((TcpClient client, SslStream stream) in heldConnections)
            {
                stream.Dispose();
                client.Dispose();
            }
        }

        // Closing the stalled handshakes must release their semaphore leases.
        await Task.Delay(250);
        await using TestPeer recovered = await TestPeer.ConnectAsync(server);
        await recovered.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await recovered.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
    }

    [Fact]
    public async Task BuilderMutationBurst_ReturnsRateLimitFeedbackWithoutDroppingTheSession()
    {
        await using RunningServer server = RunningServer.Start();
        await using TestPeer peer = await TestPeer.ConnectAsync(server);
        await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        const int commandCount = 32;
        const long firstRequestId = 10_000;
        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        var replacementRequestIds = new HashSet<long>();
        for (int index = 0; index < commandCount; index++)
        {
            long requestId = firstRequestId + index;
            if (index % 2 == 0)
            {
                replacementRequestIds.Add(requestId);
                await peer.SendAsync(new ClientReplaceBlockTypesCommand(
                    NetworkMessageTypes.ReplaceBlockTypes,
                    requestId,
                    LegacyCells: [new BlockCell(-1, 0, 0)],
                    SpatialInstanceIds: [],
                    ReplacementBlockId: hullId));
            }
            else
            {
                await peer.SendAsync(new ClientBuilderHistoryCommand(
                    NetworkMessageTypes.UndoBuilderEdit,
                    RequestId: requestId));
            }
        }

        var receivedRequestIds = new HashSet<long>();
        int rateLimitedCount = 0;
        int rateLimitedReplacementCount = 0;
        for (int index = 0; index < commandCount; index++)
        {
            ServerMessage result = await peer.ReadUntilAsync(
                message => message.Type == NetworkMessageTypes.CommandResult
                    && message.RequestId >= firstRequestId
                    && message.RequestId < firstRequestId + commandCount,
                NetworkTimeout);

            Assert.True(receivedRequestIds.Add(result.RequestId));
            if (result.Message?.Contains("лимит частоты", StringComparison.OrdinalIgnoreCase) == true)
            {
                rateLimitedCount++;
                if (replacementRequestIds.Contains(result.RequestId))
                    rateLimitedReplacementCount++;
            }
        }

        Assert.Equal(commandCount, receivedRequestIds.Count);
        Assert.True(rateLimitedCount > 0,
            "A burst above the Builder mutation budget must return explicit rate-limit results.");
        Assert.True(rateLimitedReplacementCount > 0,
            "Bulk replacement commands must share the Builder mutation budget.");

        // After the bucket refills, the same live session must still accept commands.
        await Task.Delay(300);
        const long recoveryRequestId = 20_000;
        await peer.SendAsync(new ClientBuilderHistoryCommand(
            NetworkMessageTypes.UndoBuilderEdit,
            RequestId: recoveryRequestId));

        ServerMessage recovered = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult
                && message.RequestId == recoveryRequestId,
            NetworkTimeout);
        Assert.DoesNotContain("лимит частоты", recovered.Message ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Handshake_RejectsIncompatibleProtocolAndContent()
    {
        await using RunningServer server = RunningServer.Start();

        await using TestPeer wrongProtocol = await TestPeer.OpenAsync(
            server,
            NetworkProtocol.Version + 1,
            server.Content.Hash);
        Assert.False(wrongProtocol.Handshake.Accepted);
        Assert.Equal(NetworkProtocol.Version, wrongProtocol.Handshake.ProtocolVersion);

        await using TestPeer wrongContent = await TestPeer.OpenAsync(
            server,
            NetworkProtocol.Version,
            "not-the-server-content-hash");
        Assert.False(wrongContent.Handshake.Accepted);
        Assert.Equal(NetworkProtocol.Version, wrongContent.Handshake.ProtocolVersion);
        Assert.Equal(server.Content.Hash, wrongContent.Handshake.ContentHash);
    }

    [Fact]
    public async Task AccountAuthentication_RequiresPasswordAndCanLinkAnotherDevice()
    {
        await using RunningServer server = RunningServer.Start();
        using ECDsa firstDevice = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa secondDevice = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        const string userName = "alpha_pilot";
        const string password = "Correct-Horse-Battery-2026!";

        await using TestPeer registered = await TestPeer.OpenAsync(
            server, NetworkProtocol.Version, server.Content.Hash, firstDevice,
            userName, password, registerAccount: true);
        Assert.True(registered.Handshake.Accepted, registered.Handshake.Message);
        Guid playerId = registered.Handshake.PlayerId;
        await registered.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await registered.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        await registered.DisposeAsync();
        await WaitForPlayerDisconnectAsync(server);

        await using TestPeer wrongPassword = await TestPeer.OpenAsync(
            server, NetworkProtocol.Version, server.Content.Hash, firstDevice,
            userName, "Definitely-Wrong-Password!", registerAccount: false);
        Assert.False(wrongPassword.Handshake.Accepted);

        await using TestPeer loggedIn = await TestPeer.OpenAsync(
            server, NetworkProtocol.Version, server.Content.Hash, firstDevice,
            userName, password, registerAccount: false);
        Assert.True(loggedIn.Handshake.Accepted, loggedIn.Handshake.Message);
        Assert.Equal(playerId, loggedIn.Handshake.PlayerId);
        await loggedIn.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await loggedIn.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
        await loggedIn.DisposeAsync();
        await WaitForPlayerDisconnectAsync(server);

        await using TestPeer linkedDevice = await TestPeer.OpenAsync(
            server, NetworkProtocol.Version, server.Content.Hash, secondDevice,
            userName, password, registerAccount: false);
        Assert.True(linkedDevice.Handshake.Accepted, linkedDevice.Handshake.Message);
        Assert.Equal(playerId, linkedDevice.Handshake.PlayerId);
        await linkedDevice.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await linkedDevice.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
    }

    [Fact]
    public async Task PlayerAuthentication_ReusesStableIdentityForTheSameKey()
    {
        await using RunningServer server = RunningServer.Start();
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        TestPeer first = await TestPeer.ConnectAsync(server, identityKey);
        Guid firstPlayerId = first.Handshake.PlayerId;
        Assert.NotEqual(Guid.Empty, firstPlayerId);
        await first.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        await using (TestPeer duplicate = await TestPeer.OpenAsync(
            server, NetworkProtocol.Version, server.Content.Hash, identityKey))
        {
            Assert.False(duplicate.Handshake.Accepted);
            Assert.Contains("уже подключена", duplicate.Handshake.Message, StringComparison.OrdinalIgnoreCase);
        }

        await first.DisposeAsync();
        await WaitForPlayerDisconnectAsync(server);

        await using TestPeer reconnected = await TestPeer.ConnectAsync(server, identityKey);
        Assert.Equal(firstPlayerId, reconnected.Handshake.PlayerId);
        await reconnected.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        await reconnected.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        await using TestPeer differentPlayer = await TestPeer.ConnectAsync(server);
        Assert.NotEqual(firstPlayerId, differentPlayer.Handshake.PlayerId);
    }

    [Fact]
    public async Task BlueprintImport_PreviewIsNonMutatingAndCommitPersistsAcrossReconnectAndRestart()
    {
        string persistenceDirectory = Path.Combine(
            Path.GetTempPath(), "Starforge.BlueprintImportPersistenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(persistenceDirectory);
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid playerId = Guid.Empty;

        try
        {
            await using (RunningServer server = RunningServer.Start(persistenceDirectory))
            {
                await using (TestPeer first = await TestPeer.ConnectAsync(server, identityKey))
                {
                    playerId = first.Handshake.PlayerId;
                    ServerMessage initialWorld = await first.ReadExpectedAsync(
                        NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    _ = await first.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                    Assert.Equal(9, initialWorld.GridSizeX);
                    Assert.Equal(9, initialWorld.GridSizeY);
                    Assert.Equal(9, initialWorld.GridSizeZ);
                    Assert.Equal(2, initialWorld.Blocks!.Length);

                    ShipBlueprintDocument document = CreateNetworkBlueprint(
                        server.Content.Blocks, "Imported Scout", 11, 9, 9);
                    // Trailing JSON whitespace forces two network chunks without changing the document.
                    ServerMessage preview = await UploadBlueprintPreviewAsync(
                        first, document, initialWorld.Revision, requestId: 20_001, paddingBytes: 70_000);

                    Assert.True(preview.Accepted, preview.Message);
                    Assert.NotNull(preview.BlueprintImportToken);
                    Assert.Equal(initialWorld.Revision, preview.Revision);
                    Assert.Equal(2, preview.BlueprintBlockCount);
                    Assert.Equal(2, initialWorld.Blocks.Length);

                    const long commitRequestId = 20_002;
                    await first.SendAsync(new ClientBlueprintImportCommit(
                        NetworkMessageTypes.BlueprintImportCommit,
                        commitRequestId,
                        preview.BlueprintImportToken!.Value,
                        initialWorld.Revision));

                    ServerMessage committed = await first.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult
                            && message.RequestId == commitRequestId,
                        NetworkTimeout);
                    Assert.True(committed.Accepted, committed.Message);
                    Assert.True(committed.Revision > initialWorld.Revision);

                    ServerMessage importedWorld = await first.ReadExpectedAsync(
                        NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    Assert.Equal(committed.Revision, importedWorld.Revision);
                    Assert.Equal(11, importedWorld.GridSizeX);
                    Assert.Equal(9, importedWorld.GridSizeY);
                    Assert.Equal(9, importedWorld.GridSizeZ);
                    Assert.Equal(document.CorePrototypeId, importedWorld.CorePrototypeId);
                    Assert.Single(importedWorld.Blocks!); // The core remains in the legacy grid.
                    SpatialBlockState importedHull = Assert.Single(importedWorld.SpatialBlocks!);
                    Assert.Equal(server.Content.Blocks.Get("block_hull").Id, importedHull.BlockId);
                    Assert.Equal(1f, importedHull.CenterX);
                    Assert.Equal(0f, importedHull.CenterY);
                    Assert.Equal(0f, importedHull.CenterZ);

                }

                await WaitForPlayerDisconnectAsync(server);

                await using (TestPeer reconnected = await TestPeer.ConnectAsync(server, identityKey))
                {
                    Assert.Equal(playerId, reconnected.Handshake.PlayerId);
                    ServerMessage restoredWorld = await reconnected.ReadExpectedAsync(
                        NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    _ = await reconnected.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                    Assert.Equal(11, restoredWorld.GridSizeX);
                    Assert.Equal(9, restoredWorld.GridSizeY);
                    Assert.Equal(9, restoredWorld.GridSizeZ);
                    Assert.Single(restoredWorld.Blocks!);
                    SpatialBlockState restoredHull = Assert.Single(restoredWorld.SpatialBlocks!);
                    Assert.Equal(server.Content.Blocks.Get("block_hull").Id, restoredHull.BlockId);
                    Assert.Equal(1f, restoredHull.CenterX);
                    Assert.Equal(0f, restoredHull.CenterY);
                    Assert.Equal(0f, restoredHull.CenterZ);

                }

                await WaitForPlayerDisconnectAsync(server);
            }

            // The new server process must load the same imported Builder grid from disk.
            await using (RunningServer restarted = RunningServer.Start(persistenceDirectory))
            {
                await using TestPeer afterRestart = await TestPeer.ConnectAsync(restarted, identityKey);
                Assert.Equal(playerId, afterRestart.Handshake.PlayerId);
                ServerMessage restoredWorld = await afterRestart.ReadExpectedAsync(
                    NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                _ = await afterRestart.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                Assert.Equal(11, restoredWorld.GridSizeX);
                Assert.Equal(9, restoredWorld.GridSizeY);
                Assert.Equal(9, restoredWorld.GridSizeZ);
                Assert.Single(restoredWorld.Blocks!);
                SpatialBlockState restoredHull = Assert.Single(restoredWorld.SpatialBlocks!);
                Assert.Equal(restarted.Content.Blocks.Get("block_hull").Id, restoredHull.BlockId);
                Assert.Equal(1f, restoredHull.CenterX);
                Assert.Equal(0f, restoredHull.CenterY);
                Assert.Equal(0f, restoredHull.CenterZ);

            }
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory))
                Directory.Delete(persistenceDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task BlueprintImport_RejectsStaleRevisionWithoutReplacingCurrentBuilder()
    {
        await using RunningServer server = RunningServer.Start();
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, identityKey);
        ServerMessage initialWorld = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        ShipBlueprintDocument document = CreateNetworkBlueprint(server.Content.Blocks, "Stale Preview", 11, 9, 9);
        ServerMessage preview = await UploadBlueprintPreviewAsync(
            peer, document, initialWorld.Revision, requestId: 21_001);
        Assert.True(preview.Accepted, preview.Message);
        Assert.NotNull(preview.BlueprintImportToken);

        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        await peer.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 21_002,
            Edits: [new BlockEdit(6, 4, 4, hullId)]));
        ServerMessage editResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 21_002,
            NetworkTimeout);
        Assert.True(editResult.Accepted, editResult.Message);
        ServerMessage editDelta = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldDelta, NetworkTimeout);
        Assert.Equal(9, editDelta.GridSizeX);

        await peer.SendAsync(new ClientBlueprintImportCommit(
            NetworkMessageTypes.BlueprintImportCommit,
            RequestId: 21_003,
            Token: preview.BlueprintImportToken!.Value,
            ExpectedRevision: initialWorld.Revision));
        ServerMessage rejectedCommit = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 21_003,
            NetworkTimeout);

        Assert.False(rejectedCommit.Accepted);
        Assert.Contains("изменилась", rejectedCommit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(editDelta.Revision, rejectedCommit.Revision);

        // A rejected stale confirmation must not disconnect the session or roll back the newer edit.
        await peer.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 21_004,
            Edits: [new BlockEdit(7, 4, 4, hullId)]));
        ServerMessage followUp = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 21_004,
            NetworkTimeout);
        Assert.True(followUp.Accepted, followUp.Message);
    }

    [Fact]
    public async Task BlueprintImport_RejectsOutOfOrderChunksAndInvalidSha256()
    {
        await using RunningServer server = RunningServer.Start();
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using TestPeer peer = await TestPeer.ConnectAsync(server, identityKey);
        ServerMessage initialWorld = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);

        ShipBlueprintDocument document = CreateNetworkBlueprint(server.Content.Blocks, "Chunk Validation", 11, 9, 9);
        byte[] paddedPayload = AddBlueprintPadding(ShipBlueprintService.Serialize(document), 70_000);
        int chunkCount = (paddedPayload.Length + ClientBlueprintImportBegin.ChunkBytes - 1)
            / ClientBlueprintImportBegin.ChunkBytes;
        Assert.Equal(2, chunkCount);

        var badOrderBegin = new ClientBlueprintImportBegin(
            NetworkMessageTypes.BlueprintImportBegin,
            RequestId: 22_001,
            ExpectedRevision: initialWorld.Revision,
            TotalBytes: paddedPayload.Length,
            ChunkCount: chunkCount,
            Sha256: Convert.ToHexString(SHA256.HashData(paddedPayload)));
        await peer.SendAsync(badOrderBegin);
        byte[] secondChunk = paddedPayload.AsSpan(ClientBlueprintImportBegin.ChunkBytes).ToArray();
        await peer.SendAsync(new ClientBlueprintImportChunk(
            NetworkMessageTypes.BlueprintImportChunk,
            RequestId: badOrderBegin.RequestId,
            Index: 1,
            Data: secondChunk));
        ServerMessage badOrder = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult
                && message.RequestId == badOrderBegin.RequestId,
            NetworkTimeout);
        Assert.False(badOrder.Accepted);
        Assert.Contains("поряд", badOrder.Message, StringComparison.OrdinalIgnoreCase);

        const long badHashRequestId = 22_002;
        var badHashBegin = badOrderBegin with
        {
            RequestId = badHashRequestId,
            Sha256 = new string('0', 64)
        };
        await peer.SendAsync(badHashBegin);
        for (int index = 0; index < chunkCount; index++)
        {
            int offset = index * ClientBlueprintImportBegin.ChunkBytes;
            int length = Math.Min(ClientBlueprintImportBegin.ChunkBytes, paddedPayload.Length - offset);
            await peer.SendAsync(new ClientBlueprintImportChunk(
                NetworkMessageTypes.BlueprintImportChunk,
                badHashRequestId,
                index,
                paddedPayload.AsSpan(offset, length).ToArray()));
        }

        ServerMessage badHash = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult
                && message.RequestId == badHashRequestId,
            NetworkTimeout);
        Assert.False(badHash.Accepted);
        Assert.Contains("сумм", badHash.Message, StringComparison.OrdinalIgnoreCase);

        ushort hullId = server.Content.Blocks.Get("block_hull").Id;
        await peer.SendAsync(new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            RequestId: 22_003,
            Edits: [new BlockEdit(5, 4, 5, hullId)]));
        ServerMessage stillConnected = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 22_003,
            NetworkTimeout);
        Assert.True(stillConnected.Accepted, stillConnected.Message);
    }

    [Fact]
    public async Task BuilderRoom_PersistsAcrossReconnectAndFullServerRestart()
    {
        string persistenceDirectory = Path.Combine(
            Path.GetTempPath(), "Starforge.BuilderNetworkTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(persistenceDirectory);
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid playerId = Guid.Empty;
        long originalShipEntityId = 0;

        try
        {
            await using (RunningServer server = RunningServer.Start(persistenceDirectory))
            {
                TestPeer first = await TestPeer.ConnectAsync(server, identityKey);
                try
                {
                    playerId = first.Handshake.PlayerId;
                    ServerMessage initialWorld = await first.ReadExpectedAsync(
                        NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    ServerMessage initialEntities = await first.ReadExpectedAsync(
                        NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                    originalShipEntityId = initialEntities.ControlledEntityId;
                    Assert.Single(initialEntities.Entities!);
                    Assert.Equal(2, initialWorld.Blocks!.Length);

                    ushort hullId = server.Content.Blocks.Get("block_hull").Id;
                    await first.SendAsync(new ClientBlockBatchCommand(
                        NetworkMessageTypes.BatchEditBlocks,
                        RequestId: 901,
                        Edits: [new BlockEdit(6, 4, 4, hullId)]));

                    ServerMessage editResult = await first.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 901,
                        NetworkTimeout);
                    Assert.True(editResult.Accepted, editResult.Message);
                    ServerMessage editDelta = await first.ReadExpectedAsync(
                        NetworkMessageTypes.WorldDelta, NetworkTimeout);
                    Assert.Contains(editDelta.Blocks!, block =>
                        block.X == 6 && block.Y == 4 && block.Z == 4 && block.BlockId == hullId);

                    // Publish before disconnect: the durable gameplay ship must contain
                    // the latest Builder layout, not merely the private Builder snapshot.
                    await first.SendAsync(new ClientModeChange(
                        NetworkMessageTypes.ChangeMode, ClientGameMode.Gameplay));
                    ServerMessage publishedWorld = await first.ReadExpectedAsync(
                        NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                    Assert.Equal(3, publishedWorld.Blocks!.Length);
                    ServerMessage publishResult = await first.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.Accepted,
                        NetworkTimeout);
                    Assert.Contains("сохранён", publishResult.Message, StringComparison.OrdinalIgnoreCase);

                    // Sector travel is frozen. The server must reject the request without
                    // moving or deleting the published ship; reconnect below must restore
                    // the same ship to Home Sector for access to the test arena.
                    int loadedSectorCountBeforeDisabledTransition = server.LoadedSectorRuntimeCount;
                    await first.SendAsync(new ClientSectorTransition(
                        NetworkMessageTypes.ChangeSector,
                        RequestId: 902,
                        TargetX: 1,
                        TargetY: 0,
                        TargetZ: 0));
                    ServerMessage transferResult = await first.ReadUntilAsync(
                        message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == 902,
                        NetworkTimeout);
                    Assert.False(transferResult.Accepted);
                    Assert.Contains("отключены", transferResult.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(loadedSectorCountBeforeDisabledTransition, server.LoadedSectorRuntimeCount);
                    Assert.Equal(1, server.ActiveSectorRuntimeCount);
                }
                finally
                {
                    await first.DisposeAsync();
                }

                await WaitForPlayerDisconnectAsync(server);

                await using TestPeer reconnected = await TestPeer.ConnectAsync(server, identityKey);
                Assert.Equal(playerId, reconnected.Handshake.PlayerId);
                ServerMessage restoredWorld = await reconnected.ReadExpectedAsync(
                    NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                ServerMessage restoredEntities = await reconnected.ReadExpectedAsync(
                    NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                Assert.Equal(originalShipEntityId, restoredEntities.ControlledEntityId);
                Assert.Equal(GalaxyRegistry.HomeSectorId, restoredEntities.ControlledSectorId);
                Assert.Single(restoredEntities.Entities!);
                RemoteShipState restoredGameplayShip = Assert.Single(restoredEntities.RemoteShips!);
                Assert.Equal(originalShipEntityId, restoredGameplayShip.EntityId);
                Assert.Equal(3, restoredGameplayShip.Blocks.Length);
                Assert.Equal(3, restoredWorld.Blocks!.Length);
                Assert.Contains(restoredWorld.Blocks, block =>
                    block.X == 6 && block.Y == 4 && block.Z == 4);
            }

            // Новый TcpGameServer и новые FileBuilderRoomStore/PlayerIdentityRegistry
            // читают те же дисковые данные после полного завершения предыдущего процесса.
            await using (RunningServer restarted = RunningServer.Start(persistenceDirectory))
            {
                await using TestPeer afterRestart = await TestPeer.ConnectAsync(restarted, identityKey);
                Assert.Equal(playerId, afterRestart.Handshake.PlayerId);
                ServerMessage restoredWorld = await afterRestart.ReadExpectedAsync(
                    NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                ServerMessage restoredEntities = await afterRestart.ReadExpectedAsync(
                    NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                Assert.Equal(originalShipEntityId, restoredEntities.ControlledEntityId);
                Assert.Equal(GalaxyRegistry.HomeSectorId, restoredEntities.ControlledSectorId);
                Assert.Single(restoredEntities.Entities!);
                RemoteShipState restartedGameplayShip = Assert.Single(restoredEntities.RemoteShips!);
                Assert.Equal(originalShipEntityId, restartedGameplayShip.EntityId);
                Assert.Equal(3, restartedGameplayShip.Blocks.Length);
                Assert.Equal(3, restoredWorld.Blocks!.Length);
                Assert.Contains(restoredWorld.Blocks, block =>
                    block.X == 6 && block.Y == 4 && block.Z == 4);
            }
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory))
                Directory.Delete(persistenceDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task BuilderRoom_TamperedSaveRejectsLoginWithoutOverwritingFile()
    {
        string persistenceDirectory = Path.Combine(
            Path.GetTempPath(), "Starforge.BuilderTamperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(persistenceDirectory);
        using ECDsa identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid playerId = Guid.Empty;

        try
        {
            await using (RunningServer server = RunningServer.Start(persistenceDirectory))
            {
                TestPeer peer = await TestPeer.ConnectAsync(server, identityKey);
                playerId = peer.Handshake.PlayerId;
                await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
                await peer.ReadExpectedAsync(NetworkMessageTypes.EntitySnapshot, NetworkTimeout);
                await peer.DisposeAsync();
                await WaitForPlayerDisconnectAsync(server);
            }

            string builderPath = Path.Combine(
                persistenceDirectory, "builders", $"builder-{playerId:N}.sfbuilder");
            byte[] tampered = await File.ReadAllBytesAsync(builderPath);
            tampered[^1] ^= 0x40;
            await File.WriteAllBytesAsync(builderPath, tampered);
            byte[] expectedUnchangedContents = await File.ReadAllBytesAsync(builderPath);

            await using (RunningServer restarted = RunningServer.Start(persistenceDirectory))
            {
                await using TestPeer rejected = await TestPeer.OpenAsync(
                    restarted, NetworkProtocol.Version, restarted.Content.Hash, identityKey);
                Assert.False(rejected.Handshake.Accepted);
                Assert.Contains("сохранение Builder повреждено", rejected.Handshake.Message, StringComparison.OrdinalIgnoreCase);
            }

            byte[] actualContents = await File.ReadAllBytesAsync(builderPath);
            Assert.Equal(expectedUnchangedContents, actualContents);
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory))
                Directory.Delete(persistenceDirectory, recursive: true);
        }
    }

    private static async Task<long> PublishShipAndSpawnAsteroidAsync(TestPeer peer, long requestId)
    {
        await peer.SendAsync(new ClientModeChange(
            NetworkMessageTypes.ChangeMode,
            ClientGameMode.Gameplay));
        _ = await peer.ReadExpectedAsync(NetworkMessageTypes.WorldSnapshot, NetworkTimeout);
        ServerMessage publishResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult,
            NetworkTimeout);
        Assert.True(publishResult.Accepted, publishResult.Message);

        await peer.SendAsync(new ClientDeveloperCommand(
            NetworkMessageTypes.DeveloperCommand,
            RequestId: requestId,
            Command: "spawnasteroid"));
        ServerMessage spawnResult = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == requestId,
            NetworkTimeout);
        Assert.True(spawnResult.Accepted, spawnResult.Message);

        ServerMessage asteroidDelta = await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.EntityDelta
                && message.Entities?.Any(entity => entity.PrototypeId == "asteroid_small") == true,
            NetworkTimeout);
        return Assert.Single(
            asteroidDelta.Entities!, entity => entity.PrototypeId == "asteroid_small").EntityId;
    }

    private static ShipBlueprintDocument CreateNetworkBlueprint(
        BlockRegistry registry,
        string name,
        int sizeX,
        int sizeY,
        int sizeZ)
    {
        var structure = new BlockStructure(name, sizeX, sizeY, sizeZ, registry);
        if (!structure.PlaceBlockAt(
            structure.Core.X + 1,
            structure.Core.Y,
            structure.Core.Z,
            "block_hull"))
        {
            throw new InvalidOperationException("Не удалось создать тестовый blueprint.");
        }

        return ShipBlueprintService.Capture(structure, name);
    }

    private static byte[] AddBlueprintPadding(byte[] payload, int paddingBytes)
    {
        if (paddingBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(paddingBytes));

        byte[] padded = new byte[payload.Length + paddingBytes];
        payload.CopyTo(padded, 0);
        Array.Fill(padded, (byte)' ', payload.Length, paddingBytes);
        return padded;
    }

    private static async Task<ServerMessage> UploadBlueprintPreviewAsync(
        TestPeer peer,
        ShipBlueprintDocument document,
        long expectedRevision,
        long requestId,
        int paddingBytes = 0,
        string? sha256Override = null)
    {
        byte[] payload = ShipBlueprintService.Serialize(document);
        if (paddingBytes > 0)
            payload = AddBlueprintPadding(payload, paddingBytes);

        int chunkCount = (payload.Length + ClientBlueprintImportBegin.ChunkBytes - 1)
            / ClientBlueprintImportBegin.ChunkBytes;
        var begin = new ClientBlueprintImportBegin(
            NetworkMessageTypes.BlueprintImportBegin,
            requestId,
            expectedRevision,
            payload.Length,
            chunkCount,
            sha256Override ?? Convert.ToHexString(SHA256.HashData(payload)));
        await peer.SendAsync(begin);

        for (int index = 0; index < chunkCount; index++)
        {
            int offset = index * ClientBlueprintImportBegin.ChunkBytes;
            int length = Math.Min(ClientBlueprintImportBegin.ChunkBytes, payload.Length - offset);
            await peer.SendAsync(new ClientBlueprintImportChunk(
                NetworkMessageTypes.BlueprintImportChunk,
                requestId,
                index,
                payload.AsSpan(offset, length).ToArray()));
        }

        return await peer.ReadUntilAsync(
            message => message.Type == NetworkMessageTypes.CommandResult && message.RequestId == requestId,
            NetworkTimeout);
    }

    private static async Task<ServerHandshakeResponse> ConnectLocalGuestHandshakeAsync(
        RunningServer server,
        string displayName)
    {
        using var client = new TcpClient { NoDelay = true };
        using var timeout = new CancellationTokenSource(NetworkTimeout);
        await client.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port, timeout.Token);
        using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = true
        };

        var request = new ClientHandshake(
            NetworkProtocol.Version,
            server.Content.Hash,
            PublicKey: string.Empty,
            UserName: string.Empty,
            Password: string.Empty,
            RegisterAccount: false,
            DisplayName: displayName,
            LocalGuest: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions));

        string? line = await reader.ReadLineAsync(timeout.Token);
        Assert.False(string.IsNullOrWhiteSpace(line));
        return JsonSerializer.Deserialize<ServerHandshakeResponse>(line!, JsonOptions)
            ?? throw new InvalidDataException("Сервер не прислал ответ гостевого handshake.");
    }

    private static async Task WaitForPlayerDisconnectAsync(RunningServer server)
    {
        using var timeout = new CancellationTokenSource(NetworkTimeout);
        while (server.ConnectedClientCount != 0 || server.ConnectedIdentityCount != 0)
            await Task.Delay(20, timeout.Token);
    }

    private sealed class RunningServer : IAsyncDisposable
    {
        private readonly TcpGameServer _server;
        private readonly X509Certificate2 _certificate;
        private readonly string _identityDirectory;
        private readonly bool _ownsIdentityDirectory;
        private readonly PlayerAccountRegistry _accountRegistry;
        private readonly CancellationTokenSource _simulationShutdown = new();
        private readonly Task _simulationTask;
        private static readonly byte[] BuilderTestKey =
            SHA256.HashData(Encoding.UTF8.GetBytes("Starforge integration test key; not for production."));
        private static readonly byte[] SectorTestKey =
            SHA256.HashData(Encoding.UTF8.GetBytes("Starforge sector integration test key; not for production."));

        private RunningServer(
            GameContent content,
            string? persistenceDirectory,
            bool withPropulsionModules,
            ECDsa? developerKey,
            bool withWeaponModule,
            bool withMiningModule,
            bool withWeaponSalvo = false,
            Guid localOfflinePlayerId = default,
            bool allowLegacyAccountAuthentication = true,
            bool allowLocalGuestConnections = false)
        {
            Content = content;
            _certificate = CreateServerCertificate();
            CertificateSha256 = CertificatePin.Compute(_certificate);
            _identityDirectory = persistenceDirectory
                ?? Path.Combine(Path.GetTempPath(), "Starforge.AuthTests", Guid.NewGuid().ToString("N"));
            _ownsIdentityDirectory = persistenceDirectory is null;
            Directory.CreateDirectory(_identityDirectory);
            var identityRegistry = new PlayerIdentityRegistry(Path.Combine(_identityDirectory, "identities.json"));
            _accountRegistry = new PlayerAccountRegistry(Path.Combine(_identityDirectory, "accounts.json"));
            IReadOnlySet<Guid> developerPlayerIds = developerKey is null
                ? new HashSet<Guid>()
                : new HashSet<Guid> { RegisterDeveloperIdentity(identityRegistry, developerKey) };
            var builderRoomStore = new FileBuilderRoomStore(
                Path.Combine(_identityDirectory, "builders"),
                BuilderTestKey);
            FileSectorSnapshotStore? sectorSnapshotStore = persistenceDirectory is null
                ? null
                : new FileSectorSnapshotStore(
                    Path.Combine(_identityDirectory, "sectors"),
                    SectorTestKey);
            _server = new TcpGameServer(
                IPAddress.Loopback,
                0,
                content,
                () => CreateTestShip(content.Blocks, withPropulsionModules, withWeaponModule, withMiningModule, withWeaponSalvo),
                GalaxyRegistry.CreateDevelopmentRegistry(),
                identityRegistry,
                _accountRegistry,
                snapshotStore: sectorSnapshotStore,
                tlsCertificate: _certificate,
                builderRoomStore: builderRoomStore,
                developerPlayerIds: developerPlayerIds,
                allowLocalOfflineConnections: localOfflinePlayerId != Guid.Empty,
                localOfflinePlayerId: localOfflinePlayerId,
                allowLegacyAccountAuthentication: allowLegacyAccountAuthentication,
                allowLocalGuestConnections: allowLocalGuestConnections);
            _server.Start();
            _simulationTask = Task.Run(RunSimulationAsync);
        }

        public GameContent Content { get; }
        public string CertificateSha256 { get; }
        public IPEndPoint EndPoint => _server.LocalEndpoint;
        public int LoadedSectorRuntimeCount => _server.LoadedSectorRuntimeCount;
        public int ActiveSectorRuntimeCount => _server.ActiveSectorRuntimeCount;
        public int ConnectedClientCount => _server.ConnectedClientCount;
        public int ConnectedIdentityCount => _server.ConnectedIdentityCount;
        public bool AccountExists(string userName) => _accountRegistry.ContainsUserName(userName);
        public Exception? LastSimulationException => _server.LastSimulationException;
        public long SimulationUpdateCount => _server.SimulationUpdateCount;
        public long EntityReplicationPassCount => _server.EntityReplicationPassCount;
        public long EntityDeltaMessageCount => _server.EntityDeltaMessageCount;
        public long AppliedShipInputCount => _server.AppliedShipInputCount;

        public static RunningServer Start(
            string? persistenceDirectory = null,
            bool withPropulsionModules = false,
            ECDsa? developerKey = null,
            bool withWeaponModule = false,
            bool withMiningModule = false,
            bool withWeaponSalvo = false,
            bool allowLegacyAccountAuthentication = true) =>
            new(
                ContentLoader.Load(),
                persistenceDirectory,
                withPropulsionModules,
                developerKey,
                withWeaponModule,
                withMiningModule,
                withWeaponSalvo: withWeaponSalvo,
                allowLegacyAccountAuthentication: allowLegacyAccountAuthentication);

        public static RunningServer StartLocalOffline(
            Guid playerId,
            bool allowLocalGuestConnections = false,
            string? persistenceDirectory = null)
        {
            if (playerId == Guid.Empty)
                throw new ArgumentException("Локальное сохранение требует постоянного PlayerId.", nameof(playerId));

            return new(
                ContentLoader.Load(),
                persistenceDirectory,
                false,
                null,
                false,
                false,
                localOfflinePlayerId: playerId,
                allowLegacyAccountAuthentication: false,
                allowLocalGuestConnections: allowLocalGuestConnections);
        }

        private static Guid RegisterDeveloperIdentity(PlayerIdentityRegistry registry, ECDsa key)
        {
            byte[] publicKey = key.ExportSubjectPublicKeyInfo();
            try
            {
                PlayerAuthenticationChallenge challenge = registry.BeginChallenge(publicKey);
                byte[] payload = PlayerAuthenticationProtocol.BuildSignedPayload(
                    challenge.ChallengeId,
                    challenge.Nonce);
                byte[] signature;
                try
                {
                    signature = key.SignData(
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
                    return registry.CompleteChallenge(challenge.ChallengeId, signature).PlayerId;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(signature);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(publicKey);
            }
        }

        private static X509Certificate2 CreateServerCertificate()
        {
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            return request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        private async Task RunSimulationAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000d / 60d));
            try
            {
                while (await timer.WaitForNextTickAsync(_simulationShutdown.Token))
                    _server.Update(1f / 60f);
            }
            catch (OperationCanceledException) when (_simulationShutdown.IsCancellationRequested)
            {
                // Normal test-server shutdown.
            }
        }

        private static BlockStructure CreateTestShip(
            BlockRegistry registry,
            bool withPropulsionModules,
            bool withWeaponModule,
            bool withMiningModule,
            bool withWeaponSalvo)
        {
            var ship = new BlockStructure("Network integration ship", 9, 9, 9, registry);
            if (!ship.PlaceBlockAt(ship.Core.X + 1, ship.Core.Y, ship.Core.Z, "block_hull"))
                throw new InvalidOperationException("Не удалось создать тестовый корпус корабля.");

            if (withWeaponModule
                && !ship.PlaceBlockAt(ship.Core.X, ship.Core.Y, ship.Core.Z + 1, "block_weapon"))
            {
                throw new InvalidOperationException("Не удалось установить тестовое оружие.");
            }

            if (withMiningModule
                && !ship.PlaceBlockAt(ship.Core.X, ship.Core.Y, ship.Core.Z - 1, "block_mining_laser"))
            {
                throw new InvalidOperationException("Не удалось установить тестовый добывающий лазер.");
            }

            if (withWeaponSalvo
                && withWeaponModule
                && !ship.PlaceBlockAt(ship.Core.X, ship.Core.Y, ship.Core.Z + 2, "block_weapon"))
            {
                throw new InvalidOperationException("Не удалось установить второе орудие для теста залпа.");
            }

            if (withPropulsionModules)
            {
                if (!ship.PlaceBlockAt(ship.Core.X - 1, ship.Core.Y, ship.Core.Z, "block_engine")
                    || !ship.PlaceBlockAt(ship.Core.X, ship.Core.Y + 1, ship.Core.Z, "block_reactor"))
                {
                    throw new InvalidOperationException("Не удалось установить продольный двигатель и реактор.");
                }

                Quaternion sideRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2f);
                Quaternion liftRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f);
                var sideThruster = new SpatialBlockPlacement(
                    registry.Get("block_engine").Id,
                    new BlockInstanceGeometry(
                        ship.CellToLocal(ship.Core.X, ship.Core.Y, ship.Core.Z + 1),
                        BlockDimensions.Unit,
                        sideRotation));
                var liftThruster = new SpatialBlockPlacement(
                    registry.Get("block_engine").Id,
                    new BlockInstanceGeometry(
                        ship.CellToLocal(ship.Core.X, ship.Core.Y - 1, ship.Core.Z),
                        BlockDimensions.Unit,
                        liftRotation));

                if (!ship.TryPlaceSpatialBlocks([sideThruster, liftThruster], out _))
                    throw new InvalidOperationException("Не удалось установить боковой и вертикальный OBB-двигатели.");
            }

            return ship;
        }

        public async ValueTask DisposeAsync()
        {
            _simulationShutdown.Cancel();
            await _simulationTask;
            await _server.DisposeAsync();
            _certificate.Dispose();
            _simulationShutdown.Dispose();
            if (_ownsIdentityDirectory && Directory.Exists(_identityDirectory))
                Directory.Delete(_identityDirectory, recursive: true);
        }
    }

    private sealed class TestPeer : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SslStream _transport;
        private readonly Queue<ServerMessage> _pendingMessages = new();

        private TestPeer(
            TcpClient client,
            SslStream transport,
            StreamReader reader,
            StreamWriter writer,
            ServerHandshakeResponse handshake)
        {
            _client = client;
            _transport = transport;
            _reader = reader;
            _writer = writer;
            Handshake = handshake;
        }

        public ServerHandshakeResponse Handshake { get; }

        public static async Task<TestPeer> ConnectAsync(
            RunningServer server,
            ECDsa? identityKey = null,
            string? userName = null)
        {
            TestPeer peer = await OpenAsync(
                server,
                NetworkProtocol.Version,
                server.Content.Hash,
                identityKey,
                userName: userName);
            Assert.True(peer.Handshake.Accepted, peer.Handshake.Message);
            Assert.NotEqual(Guid.Empty, peer.Handshake.PlayerId);
            return peer;
        }

        public static async Task<TestPeer> OpenAsync(
            RunningServer server,
            int protocolVersion,
            string contentHash,
            ECDsa? identityKey = null,
            string? userName = null,
            string? password = null,
            bool? registerAccount = null,
            bool localOffline = false,
            bool localGuest = false)
        {
            var client = new TcpClient { NoDelay = true };
            SslStream? tlsStream = null;
            try
            {
                using var timeout = new CancellationTokenSource(NetworkTimeout);
                await client.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port, timeout.Token);
                tlsStream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                    (_, certificate, _, errors) => CertificatePin.Validate(certificate, server.CertificateSha256, errors));
                await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, timeout.Token);
                Stream stream = tlsStream;
                var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };

                using ECDsa? generatedKey = identityKey is null
                    ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
                    : null;
                ECDsa signingKey = identityKey ?? generatedKey!;
                byte[] publicKey = signingKey.ExportSubjectPublicKeyInfo();
                string effectiveUserName = userName
                    ?? "t" + Convert.ToHexString(SHA256.HashData(publicKey)).Substring(0, 23).ToLowerInvariant();
                string effectivePassword = password ?? "Starforge-Test-Password-2026!";
                bool effectiveRegister = registerAccount ?? !server.AccountExists(effectiveUserName);
                var handshake = new ClientHandshake(
                    protocolVersion,
                    contentHash,
                    Convert.ToBase64String(publicKey),
                    effectiveUserName,
                    effectivePassword,
                    effectiveRegister,
                    localOffline,
                    DisplayName: localGuest ? "Invited Pilot" : null,
                    LocalGuest: localGuest);
                CryptographicOperations.ZeroMemory(publicKey);
                await writer.WriteLineAsync(JsonSerializer.Serialize(handshake, JsonOptions));

                string? line = await reader.ReadLineAsync(timeout.Token);
                if (line is null)
                    throw new EndOfStreamException("Сервер закрыл соединение до challenge.");

                using JsonDocument firstMessage = JsonDocument.Parse(line);
                if (firstMessage.RootElement.TryGetProperty("type"u8, out JsonElement type)
                    && type.GetString() == NetworkMessageTypes.AuthenticationChallenge)
                {
                    ServerAuthenticationChallenge challenge =
                        JsonSerializer.Deserialize<ServerAuthenticationChallenge>(line, JsonOptions)
                        ?? throw new InvalidDataException("Сервер прислал пустой challenge.");
                    byte[] payload = PlayerAuthenticationProtocol.BuildSignedPayload(challenge.ChallengeId, challenge.Nonce);
                    byte[] signature;
                    try
                    {
                        signature = signingKey.SignData(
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

                    line = await reader.ReadLineAsync(timeout.Token);
                    if (line is null)
                        throw new EndOfStreamException("Сервер закрыл соединение до ответа аутентификации.");
                }

                ServerHandshakeResponse response =
                    JsonSerializer.Deserialize<ServerHandshakeResponse>(line, JsonOptions)
                    ?? throw new InvalidDataException("Сервер прислал пустой ответ handshake.");

                return new TestPeer(client, tlsStream, reader, writer, response);
            }
            catch
            {
                tlsStream?.Dispose();
                client.Dispose();
                throw;
            }
        }

        public async Task SendAsync<TMessage>(TMessage message)
        {
            string json = JsonSerializer.Serialize(message, JsonOptions);
            await _writer.WriteLineAsync(json);
        }

        public async Task<bool> TryReadUnexpectedMessageAsync(TimeSpan timeout)
        {
            using var timeoutSource = new CancellationTokenSource(timeout);
            try
            {
                string? line = await _reader.ReadLineAsync(timeoutSource.Token);
                if (line is null)
                    throw new EndOfStreamException("Соединение закрылось во время проверки приватности Builder.");

                _ = JsonSerializer.Deserialize<ServerMessage>(line, JsonOptions)
                    ?? throw new InvalidDataException("Сервер прислал пустое сообщение.");
                return true;
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                return false;
            }
        }

        public Task<ServerMessage> ReadExpectedAsync(string type, TimeSpan timeout) =>
            ReadUntilAsync(message => message.Type == type, timeout);

        public async Task AssertNoDespawnAsync(long entityId, TimeSpan timeout)
        {
            using var timeoutSource = new CancellationTokenSource(timeout);
            try
            {
                while (true)
                {
                    string? line = await _reader.ReadLineAsync(timeoutSource.Token);
                    if (line is null)
                        throw new EndOfStreamException("Соединение закрылось во время проверки сохранения корабля.");

                    ServerMessage message = JsonSerializer.Deserialize<ServerMessage>(line, JsonOptions)
                        ?? throw new InvalidDataException("Сервер прислал пустое сообщение.");

                    Assert.DoesNotContain(entityId, message.RemovedEntityIds ?? Array.Empty<long>());
                }
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                // За весь интервал сервер не отправил despawn для принадлежащего корабля.
            }
        }

        public async Task<ServerMessage> ReadUntilAsync(
            Func<ServerMessage, bool> predicate,
            TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(predicate);

            // Повторно проверяем уже прочитанные сообщения, сохраняя исходный порядок.
            int bufferedCount = _pendingMessages.Count;
            for (int i = 0; i < bufferedCount; i++)
            {
                ServerMessage pending = _pendingMessages.Dequeue();
                if (predicate(pending))
                    return pending;

                _pendingMessages.Enqueue(pending);
            }

            using var timeoutSource = new CancellationTokenSource(timeout);
            while (true)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(timeoutSource.Token);
                }
                catch (OperationCanceledException exception) when (timeoutSource.IsCancellationRequested)
                {
                    string buffered = string.Join(
                        " | ",
                        _pendingMessages.Select(message =>
                        {
                            string remoteStates = string.Join(
                                "; ",
                                (message.RemoteShips ?? Array.Empty<RemoteShipState>()).Select(ship =>
                                    $"#{ship.EntityId}/g{ship.GeometryRevision}/legacy=[{string.Join(",", ship.Blocks.Select(block => $"{block.X}:{block.Y}:{block.Z}:{block.BlockId}:{block.Health}"))}]/spatial=[{string.Join(",", (ship.SpatialBlocks ?? []).Select(block => $"{block.InstanceId}:{block.BlockId}:{block.Health}"))}]"));
                            string deltaStates = string.Join(
                                "; ",
                                (message.RemoteShipDeltas ?? Array.Empty<RemoteShipGeometryDelta>()).Select(delta =>
                                    $"#{delta.EntityId}/g{delta.BaseGeometryRevision}->{delta.GeometryRevision}/blocks=[{string.Join(",", delta.BlockChanges.Select(block => $"{block.X}:{block.Y}:{block.Z}:{block.BlockId}:{block.Health}"))}]/spatial=[{string.Join(",", delta.SpatialBlockChanges.Select(block => $"{block.InstanceId}:{block.BlockId}:{block.Health}"))}]/removed=[{string.Join(",", delta.RemovedSpatialBlockIds)}]"));
                            return $"{message.Type}(req={message.RequestId}, rev={message.EntityRevision}, remote=[{remoteStates}], deltas=[{deltaStates}])";
                        }));
                    throw new TimeoutException(
                        $"Timeout waiting for server message. Buffered messages: {buffered}",
                        exception);
                }

                if (line is null)
                    throw new EndOfStreamException("Сервер закрыл соединение до ожидаемого сообщения.");

                ServerMessage message = JsonSerializer.Deserialize<ServerMessage>(line, JsonOptions)
                    ?? throw new InvalidDataException("Сервер прислал пустое сообщение.");

                if (predicate(message))
                    return message;

                _pendingMessages.Enqueue(message);
            }
        }

        public ValueTask DisposeAsync()
        {
            _writer.Dispose();
            _reader.Dispose();
            _transport.Dispose();
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
