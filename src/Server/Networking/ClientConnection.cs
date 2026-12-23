using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Networking;
using Starforge.Server.World;

namespace Starforge.Server.Networking;

internal sealed class ClientConnection : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly TcpClient _client;
        private readonly Stream _transport;
        private readonly BoundedLineReader _reader;
        private readonly StreamWriter _writer;
        private readonly Channel<ServerMessage> _outgoing = Channel.CreateBounded<ServerMessage>(
            new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
        private readonly CancellationTokenSource _sendShutdown = new();
        private readonly object _shipInputLock = new();
        private readonly TokenBucket _messageBudget = new(120d, 240d);
        private readonly TokenBucket _builderEditBudget = new(8d, 16d);
        private readonly TokenBucket _damageBudget = new(2d, 4d);
        private readonly TokenBucket _miningBudget = new(0.5d, 2d);
        private readonly TokenBucket _snapshotBudget = new(4d, 8d);
        private readonly TokenBucket _sectorTransitionBudget = new(1d, 3d);
        private readonly TokenBucket _developerCommandBudget = new(1d, 5d);
        private readonly TokenBucket _chatBudget = new(1.5d, 5d);
        private ShipControlState? _pendingShipInput;
        private long _lastShipInputSequence;
        private int _disposed;

        public ClientConnection(
            TcpClient client,
            Stream transport,
            BoundedLineReader reader,
            StreamWriter writer,
            BlockStructure gameplayWorld,
            BlockStructure builderWorld,
            SectorRuntime runtime,
            long controlledEntityId,
            Guid playerId,
            string userName)
        {
            _client = client;
            _transport = transport;
            _reader = reader;
            _writer = writer;
            GameplayWorld = gameplayWorld;
            BuilderWorld = builderWorld;
            IsBuilderMode = true;
            Runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            ControlledEntityId = controlledEntityId;
            PlayerId = playerId == Guid.Empty ? throw new ArgumentException("PlayerId не может быть пустым.", nameof(playerId)) : playerId;
            string displayName = new string(userName.Where(static character => !char.IsControl(character)).Take(24).ToArray()).Trim();
            DisplayName = displayName.Length == 0
                ? "Pilot-" + playerId.ToString("N")[..8]
                : displayName;
            LastSentBlocks = new Block[builderWorld.Grid.BlockCount];
            _ = SendLoopAsync(_sendShutdown.Token);
        }

        public BlockStructure GameplayWorld { get; set; }
        public BlockStructure BuilderWorld { get; }
        public bool IsBuilderMode { get; set; }
        public bool IsPublishingShip { get; set; }
        public BlockStructure World => IsBuilderMode ? BuilderWorld : GameplayWorld;
        public SectorRuntime Runtime { get; set; }
        public EntityManager Entities => Runtime.Entities;
        public long ControlledEntityId { get; }
        public Guid PlayerId { get; }
        public string DisplayName { get; }
        public Block[] LastSentBlocks { get; }
        public long Revision { get; set; }
        public long EntityRevision { get; set; }
        public Vector3 SuspendedLinearVelocity { get; set; }
        public Vector3 SuspendedAngularVelocity { get; set; }
        public bool HasSuspendedMotion { get; set; }
        public Dictionary<long, EntityTransformState> LastSentEntityStates { get; } = [];
        public Dictionary<long, RemoteShipState> LastSentRemoteShipStates { get; } = [];

        public bool TryConsumeInboundBudget(string messageType)
        {
            if (!_messageBudget.TryConsume())
                return false;

            if (messageType == NetworkMessageTypes.ChangeSector)
                return _sectorTransitionBudget.TryConsume();

            if (messageType == NetworkMessageTypes.RequestRemoteShipSnapshot)
                return _snapshotBudget.TryConsume();

            if (messageType == NetworkMessageTypes.DamageBlock)
                return _damageBudget.TryConsume();

            if (messageType == NetworkMessageTypes.MineAsteroid)
                return _miningBudget.TryConsume();

            if (messageType == NetworkMessageTypes.DeveloperCommand)
                return _developerCommandBudget.TryConsume();

            if (messageType == NetworkMessageTypes.ChatMessage)
                return _chatBudget.TryConsume();

            if (IsBuilderMode && messageType is
                NetworkMessageTypes.PlaceBlock or
                NetworkMessageTypes.RemoveBlock or
                NetworkMessageTypes.BatchEditBlocks or
                NetworkMessageTypes.MoveBlocks or
                NetworkMessageTypes.MoveMixedBlocks or
                NetworkMessageTypes.RotateBlocks or
                NetworkMessageTypes.RotateMixedBlocks or
                NetworkMessageTypes.PlaceMixedBlocks or
                NetworkMessageTypes.PlaceSpatialBlocks or
                NetworkMessageTypes.ResizeSpatialBlock or
                NetworkMessageTypes.RemoveSpatialBlocks or
                NetworkMessageTypes.TransformSpatialBlocks or
                NetworkMessageTypes.UndoBuilderEdit or
                NetworkMessageTypes.RedoBuilderEdit)
            {
                return _builderEditBudget.TryConsume();
            }

            return true;
        }

        public bool TryQueueShipInput(ClientShipInput message)
        {
            if (!message.IsValid)
                return false;

            lock (_shipInputLock)
            {
                if (message.Sequence <= _lastShipInputSequence)
                    return false;

                _lastShipInputSequence = message.Sequence;
                _pendingShipInput = message.Input;
                return true;
            }
        }

        public bool TryTakeShipInput(out ShipControlState input)
        {
            lock (_shipInputLock)
            {
                if (_pendingShipInput is ShipControlState pending)
                {
                    input = pending;
                    _pendingShipInput = null;
                    return true;
                }
            }

            input = ShipControlState.Neutral;
            return false;
        }

        public ValueTask SendAsync(ServerMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_outgoing.Writer.TryWrite(message))
                return ValueTask.CompletedTask;

            return ValueTask.FromException(
                new IOException("Очередь исходящих сообщений клиента переполнена; сессия будет закрыта."));
        }

        public bool TryQueueSend(ServerMessage message) =>
            _outgoing.Writer.TryWrite(message);

        private async Task SendLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (ServerMessage message in _outgoing.Reader.ReadAllAsync(cancellationToken))
                {
                    string json = JsonSerializer.Serialize(message, JsonOptions);
                    await _writer.WriteLineAsync(json.AsMemory(), cancellationToken);
                    await _writer.FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Console.WriteLine($"Ошибка отправки клиенту: {exception.Message}");
                Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _outgoing.Writer.TryComplete();
            _sendShutdown.Cancel();
            _writer.Dispose();
            _reader.Dispose();
            _transport.Dispose();
            _client.Dispose();
        }
    private sealed class TokenBucket(double refillPerSecond, double capacity)
    {
        private readonly object _sync = new();
        private readonly double _capacity = capacity;
        private readonly double _refillPerSecond = refillPerSecond;
        private double _tokens = capacity;
        private long _lastTimestamp = Stopwatch.GetTimestamp();
    
        public bool TryConsume()
        {
            lock (_sync)
            {
                long now = Stopwatch.GetTimestamp();
                double elapsedSeconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
                _lastTimestamp = now;
                _tokens = Math.Min(_capacity, _tokens + elapsedSeconds * _refillPerSecond);
                if (_tokens < 1d)
                    return false;
    
                _tokens -= 1d;
                return true;
            }
        }
    }

    }
