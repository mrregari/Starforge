using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Engine.Entities;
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
    private readonly TokenBucket _stationTransferBudget = new(0.5d, 2d);
    private readonly TokenBucket _stationRepairBudget = new(0.25d, 1d);
    private readonly TokenBucket _snapshotBudget = new(4d, 8d);
    private readonly TokenBucket _sectorTransitionBudget = new(1d, 3d);
    private readonly TokenBucket _developerCommandBudget = new(1d, 5d);
    private readonly TokenBucket _chatBudget = new(1.5d, 5d);
    private ShipControlState? _pendingShipInput;
    private long _lastShipInputSequence;
    private MemoryStream? _blueprintUploadBuffer;
    private long _blueprintUploadRequestId;
    private long _blueprintUploadExpectedRevision;
    private int _blueprintUploadTotalBytes;
    private int _blueprintUploadChunkCount;
    private int _blueprintUploadNextChunkIndex;
    private string? _blueprintUploadSha256;
    private DateTimeOffset _blueprintUploadExpiresAtUtc;
    private int _blueprintUploadSlotHeld;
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
    public BlockStructure BuilderWorld { get; private set; }
    public PendingBlueprintImport? BlueprintImportPreview { get; private set; }
    public bool IsBuilderMode { get; set; }
    public bool IsPublishingShip { get; set; }
    public BlockStructure World => IsBuilderMode ? BuilderWorld : GameplayWorld;
    public SectorRuntime Runtime { get; set; }
    public EntityManager Entities => Runtime.Entities;
    public long ControlledEntityId { get; }
    public Guid PlayerId { get; }
    public string DisplayName { get; }
    public Block[] LastSentBlocks { get; private set; }
    public bool HasBlueprintUpload => _blueprintUploadBuffer is not null;

    public bool TryReserveBlueprintUploadSlot() =>
        Interlocked.CompareExchange(ref _blueprintUploadSlotHeld, 1, 0) == 0;

    public bool TryReleaseBlueprintUploadSlot() =>
        Interlocked.Exchange(ref _blueprintUploadSlotHeld, 0) == 1;

    public bool TryExpireBlueprintUpload(long requestId)
    {
        if (_blueprintUploadBuffer is null
            || requestId != _blueprintUploadRequestId
            || DateTimeOffset.UtcNow <= _blueprintUploadExpiresAtUtc)
            return false;

        ClearBlueprintUpload();
        return true;
    }
    public long Revision { get; set; }
    public long EntityRevision { get; set; }
    public Vector3 SuspendedLinearVelocity { get; set; }
    public Vector3 SuspendedAngularVelocity { get; set; }
    public bool HasSuspendedMotion { get; set; }
    public Dictionary<long, EntityTransformState> LastSentEntityStates { get; } = [];
    public Dictionary<long, RemoteShipState> LastSentRemoteShipStates { get; } = [];
    public HashSet<long> KnownStationStorageEntityIds { get; } = [];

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

        if (messageType == NetworkMessageTypes.TransferCargoToStation)
            return _stationTransferBudget.TryConsume();

        if (messageType == NetworkMessageTypes.RepairShipAtStation)
            return _stationRepairBudget.TryConsume();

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
            NetworkMessageTypes.ReplaceBlockTypes or
            NetworkMessageTypes.MirrorBlocks or
            NetworkMessageTypes.UndoBuilderEdit or
            NetworkMessageTypes.RedoBuilderEdit or
            NetworkMessageTypes.BlueprintImportBegin or
            NetworkMessageTypes.BlueprintImportCommit or
            NetworkMessageTypes.BlueprintImportCancel)
        {
            return _builderEditBudget.TryConsume();
        }

        return true;
    }

    /// <summary>Заменяет личную конструкцию после серверной проверки. Сбрасывает базу WorldDelta под новые размеры.</summary>
    public void ReplaceBuilderWorld(BlockStructure replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (!ReferenceEquals(replacement.Registry, BuilderWorld.Registry))
            throw new InvalidOperationException("Импортированный корабль использует другой BlockRegistry.");

        BuilderWorld = replacement;
        LastSentBlocks = new Block[replacement.Grid.BlockCount];
    }

    /// <summary>Начинает единственную ограниченную передачу blueprint для текущей сессии.</summary>
    public bool TryBeginBlueprintUpload(ClientBlueprintImportBegin command, out string error)
    {
        error = "Передача чертежа доступна только в личной строительной комнате.";
        if (!IsBuilderMode || !command.IsValid)
            return false;
        if (BlueprintImportPreview is { } existingPreview
            && DateTimeOffset.UtcNow > existingPreview.ExpiresAtUtc)
        {
            BlueprintImportPreview = null;
        }
        if (BlueprintImportPreview is not null)
        {
            error = "Сначала подтвердите или отмените уже проверенный чертёж.";
            return false;
        }
        if (command.ExpectedRevision != Revision)
        {
            error = $"Верфь уже изменилась (revision {Revision}); обновите предпросмотр.";
            return false;
        }

        if (_blueprintUploadBuffer is not null)
        {
            error = "Другая передача чертежа уже выполняется.";
            return false;
        }

        _blueprintUploadBuffer = new MemoryStream(command.TotalBytes);
        _blueprintUploadRequestId = command.RequestId;
        _blueprintUploadExpectedRevision = command.ExpectedRevision;
        _blueprintUploadTotalBytes = command.TotalBytes;
        _blueprintUploadChunkCount = command.ChunkCount;
        _blueprintUploadSha256 = command.Sha256;
        _blueprintUploadNextChunkIndex = 0;
        _blueprintUploadExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(45);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Принимает строго следующий чанк. Завершённый payload возвращается только при точном совпадении длины.
    /// </summary>
    public bool TryAppendBlueprintChunk(
        ClientBlueprintImportChunk command,
        out byte[]? completedPayload,
        out long expectedRevision,
        out string expectedSha256,
        out string error)
    {
        completedPayload = null;
        expectedRevision = 0;
        expectedSha256 = string.Empty;
        error = "Неожиданный фрагмент передачи чертежа.";

        if (!command.IsValid || _blueprintUploadBuffer is null
            || command.RequestId != _blueprintUploadRequestId)
        {
            ClearBlueprintUpload();
            return false;
        }

        if (DateTimeOffset.UtcNow > _blueprintUploadExpiresAtUtc)
        {
            ClearBlueprintUpload();
            error = "Передача чертежа просрочена. Начните предпросмотр заново.";
            return false;
        }

        int expectedChunkLength = command.Index == _blueprintUploadChunkCount - 1
            ? _blueprintUploadTotalBytes - command.Index * ClientBlueprintImportBegin.ChunkBytes
            : ClientBlueprintImportBegin.ChunkBytes;
        if (command.Index != _blueprintUploadNextChunkIndex
            || command.Index >= _blueprintUploadChunkCount
            || command.Data is null
            || command.Data.Length != expectedChunkLength
            || command.Data.Length > _blueprintUploadTotalBytes - _blueprintUploadBuffer.Length)
        {
            ClearBlueprintUpload();
            error = "Чанки чертежа пришли не по порядку или превышают заявленный размер.";
            return false;
        }

        _blueprintUploadBuffer.Write(command.Data);
        _blueprintUploadNextChunkIndex++;
        if (_blueprintUploadNextChunkIndex < _blueprintUploadChunkCount)
        {
            error = string.Empty;
            return true;
        }

        if (_blueprintUploadBuffer.Length != _blueprintUploadTotalBytes)
        {
            ClearBlueprintUpload();
            error = "Фактический размер чертежа не совпадает с заявленным.";
            return false;
        }

        completedPayload = _blueprintUploadBuffer.ToArray();
        expectedRevision = _blueprintUploadExpectedRevision;
        expectedSha256 = _blueprintUploadSha256 ?? string.Empty;
        ClearBlueprintUpload();
        error = string.Empty;
        return true;
    }

    public void SetBlueprintImportPreview(PendingBlueprintImport preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!IsBuilderMode || preview.Token == Guid.Empty)
            throw new InvalidOperationException("Предпросмотр чертежа нельзя закрепить вне личной верфи.");
        BlueprintImportPreview = preview;
    }

    public bool TryGetBlueprintImportPreview(
        Guid token,
        long expectedRevision,
        out PendingBlueprintImport? preview,
        out string error)
    {
        preview = BlueprintImportPreview;
        error = "Предпросмотр чертежа не найден или уже истёк.";
        if (preview is null || token == Guid.Empty || preview.Token != token)
            return false;

        if (DateTimeOffset.UtcNow > preview.ExpiresAtUtc)
        {
            BlueprintImportPreview = null;
            preview = null;
            return false;
        }

        if (!IsBuilderMode || expectedRevision != Revision
            || preview.ExpectedRevision != expectedRevision)
        {
            BlueprintImportPreview = null;
            preview = null;
            error = "Верфь изменилась после предпросмотра; проверьте чертёж заново.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public void ClearBlueprintImportPreview(Guid? token = null)
    {
        if (token is null || BlueprintImportPreview?.Token == token)
            BlueprintImportPreview = null;
    }

    public bool CancelBlueprintImport(long uploadRequestId, Guid? token)
    {
        bool cancelled = false;
        if (uploadRequestId > 0 && uploadRequestId == _blueprintUploadRequestId)
        {
            ClearBlueprintUpload();
            cancelled = true;
        }
        if (token is Guid previewToken && BlueprintImportPreview?.Token == previewToken)
        {
            BlueprintImportPreview = null;
            cancelled = true;
        }
        return cancelled;
    }

    public void ClearBlueprintImportState()
    {
        ClearBlueprintUpload();
        BlueprintImportPreview = null;
    }

    private void ClearBlueprintUpload()
    {
        _blueprintUploadBuffer?.Dispose();
        _blueprintUploadBuffer = null;
        _blueprintUploadRequestId = 0;
        _blueprintUploadExpectedRevision = 0;
        _blueprintUploadTotalBytes = 0;
        _blueprintUploadChunkCount = 0;
        _blueprintUploadNextChunkIndex = 0;
        _blueprintUploadSha256 = null;
        _blueprintUploadExpiresAtUtc = default;
    }

    public sealed record PendingBlueprintImport(
        Guid Token,
        long ExpectedRevision,
        BlockStructure Structure,
        string Name,
        int BlockCount,
        float Mass,
        Vector3 BoundsSize,
        DateTimeOffset ExpiresAtUtc);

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

        ClearBlueprintImportState();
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
