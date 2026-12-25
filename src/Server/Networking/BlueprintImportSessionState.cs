using System.IO;
using Engine.Structures;
using GameShared.Networking;

namespace Starforge.Server.Networking;

/// <summary>
/// Состояние одной blueprint upload/preview сессии.
/// Global upload semaphore и транспорт принадлежат Server/TcpGameServer и ClientConnection.
/// Все переходы памяти upload/preview синхронизированы одним lock.
/// </summary>
internal sealed class BlueprintImportSessionState
{
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;

    internal BlueprintImportSessionState(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }
    private MemoryStream? _uploadBuffer;
    private long _uploadRequestId;
    private long _uploadExpectedRevision;
    private int _uploadTotalBytes;
    private int _uploadChunkCount;
    private int _uploadNextChunkIndex;
    private string? _uploadSha256;
    private DateTimeOffset _uploadExpiresAtUtc;
    private PendingBlueprintImport? _preview;

    internal sealed record PendingBlueprintImport(
        Guid Token,
        long ExpectedRevision,
        BlockStructure Structure,
        string Name,
        int BlockCount,
        float Mass,
        System.Numerics.Vector3 BoundsSize,
        DateTimeOffset ExpiresAtUtc);

    internal bool HasActiveUpload
    {
        get
        {
            lock (_gate)
                return _uploadBuffer is not null;
        }
    }

    internal PendingBlueprintImport? Preview
    {
        get
        {
            lock (_gate)
                return _preview;
        }
    }

    internal bool TryExpire(long requestId)
    {
        lock (_gate)
        {
            if (_uploadBuffer is null
                || requestId != _uploadRequestId
                || _timeProvider.GetUtcNow() <= _uploadExpiresAtUtc)
            {
                return false;
            }

            ClearUploadUnderLock();
            return true;
        }
    }

    internal bool TryBegin(
        ClientBlueprintImportBegin command,
        bool isBuilderMode,
        long currentRevision,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_gate)
        {
            error = "Передача чертежа доступна только в личной строительной комнате.";
            if (!isBuilderMode || !command.IsValid)
                return false;

            if (_preview is { } existingPreview
                && _timeProvider.GetUtcNow() > existingPreview.ExpiresAtUtc)
            {
                _preview = null;
            }

            if (_preview is not null)
            {
                error = "Сначала подтвердите или отмените уже проверенный чертёж.";
                return false;
            }

            if (command.ExpectedRevision != currentRevision)
            {
                error = $"Верфь уже изменилась (revision {currentRevision}); обновите предпросмотр.";
                return false;
            }

            if (_uploadBuffer is not null)
            {
                error = "Другая передача чертежа уже выполняется.";
                return false;
            }

            _uploadBuffer = new MemoryStream(command.TotalBytes);
            _uploadRequestId = command.RequestId;
            _uploadExpectedRevision = command.ExpectedRevision;
            _uploadTotalBytes = command.TotalBytes;
            _uploadChunkCount = command.ChunkCount;
            _uploadSha256 = command.Sha256;
            _uploadNextChunkIndex = 0;
            _uploadExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(45);
            error = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Принимает только следующий чанк. Payload передаётся наружу лишь после точного совпадения длины.
    /// </summary>
    internal bool TryAppend(
        ClientBlueprintImportChunk command,
        out byte[]? completedPayload,
        out long expectedRevision,
        out string expectedSha256,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(command);
        completedPayload = null;
        expectedRevision = 0;
        expectedSha256 = string.Empty;
        error = "Неожиданный фрагмент передачи чертежа.";

        lock (_gate)
        {
            if (!command.IsValid
                || _uploadBuffer is null
                || command.RequestId != _uploadRequestId)
            {
                ClearUploadUnderLock();
                return false;
            }

            if (_timeProvider.GetUtcNow() > _uploadExpiresAtUtc)
            {
                ClearUploadUnderLock();
                error = "Передача чертежа просрочена. Начните предпросмотр заново.";
                return false;
            }

            int expectedChunkLength = command.Index == _uploadChunkCount - 1
                ? _uploadTotalBytes - command.Index * ClientBlueprintImportBegin.ChunkBytes
                : ClientBlueprintImportBegin.ChunkBytes;
            if (command.Index != _uploadNextChunkIndex
                || command.Index >= _uploadChunkCount
                || command.Data is null
                || command.Data.Length != expectedChunkLength
                || command.Data.Length > _uploadTotalBytes - _uploadBuffer.Length)
            {
                ClearUploadUnderLock();
                error = "Чанки чертежа пришли не по порядку или превышают заявленный размер.";
                return false;
            }

            _uploadBuffer.Write(command.Data);
            _uploadNextChunkIndex++;
            if (_uploadNextChunkIndex < _uploadChunkCount)
            {
                error = string.Empty;
                return true;
            }

            if (_uploadBuffer.Length != _uploadTotalBytes)
            {
                ClearUploadUnderLock();
                error = "Фактический размер чертежа не совпадает с заявленным.";
                return false;
            }

            completedPayload = _uploadBuffer.ToArray();
            expectedRevision = _uploadExpectedRevision;
            expectedSha256 = _uploadSha256 ?? string.Empty;
            ClearUploadUnderLock();
            error = string.Empty;
            return true;
        }
    }

    internal void SetPreview(PendingBlueprintImport preview, bool isBuilderMode)
    {
        ArgumentNullException.ThrowIfNull(preview);
        lock (_gate)
        {
            if (!isBuilderMode || preview.Token == Guid.Empty)
                throw new InvalidOperationException("Предпросмотр чертежа нельзя закрепить вне личной верфи.");
            _preview = preview;
        }
    }

    internal bool TryGetPreview(
        Guid token,
        long expectedRevision,
        bool isBuilderMode,
        long currentRevision,
        out PendingBlueprintImport? preview,
        out string error)
    {
        lock (_gate)
        {
            preview = _preview;
            error = "Предпросмотр чертежа не найден или уже истёк.";
            if (preview is null || token == Guid.Empty || preview.Token != token)
                return false;

            if (_timeProvider.GetUtcNow() > preview.ExpiresAtUtc)
            {
                _preview = null;
                preview = null;
                return false;
            }

            if (!isBuilderMode || expectedRevision != currentRevision
                || preview.ExpectedRevision != expectedRevision)
            {
                _preview = null;
                preview = null;
                error = "Верфь изменилась после предпросмотра; проверьте чертёж заново.";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }

    internal void ClearPreview(Guid? token = null)
    {
        lock (_gate)
        {
            if (token is null || _preview?.Token == token)
                _preview = null;
        }
    }

    internal bool Cancel(long uploadRequestId, Guid? token)
    {
        lock (_gate)
        {
            bool cancelled = false;
            if (uploadRequestId > 0 && uploadRequestId == _uploadRequestId)
            {
                ClearUploadUnderLock();
                cancelled = true;
            }

            if (token is Guid previewToken && _preview?.Token == previewToken)
            {
                _preview = null;
                cancelled = true;
            }

            return cancelled;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            ClearUploadUnderLock();
            _preview = null;
        }
    }

    private void ClearUploadUnderLock()
    {
        _uploadBuffer?.Dispose();
        _uploadBuffer = null;
        _uploadRequestId = 0;
        _uploadExpectedRevision = 0;
        _uploadTotalBytes = 0;
        _uploadChunkCount = 0;
        _uploadNextChunkIndex = 0;
        _uploadSha256 = null;
        _uploadExpiresAtUtc = default;
    }
}
