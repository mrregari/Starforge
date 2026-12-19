using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starforge.Server.World;

/// <summary>
/// Зашифрованное файловое хранилище приватных Builder-комнат.
/// Каждый PlayerId имеет отдельный файл; идентификатор включён в AAD AES-256-GCM.
/// </summary>
public sealed class FileBuilderRoomStore : IDisposable
{
    public const string EnvironmentVariableName = "STARFORGE_BUILDER_SAVE_KEY";

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SFGBLD01");
    private const int EnvelopeVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 8 + 4 + 16 + NonceSize + 4;
    private const int MaximumPayloadBytes = SectorSnapshotBinaryCodec.MaximumPayloadBytes;
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        // AdaptiveVoxelBlockSnapshot stores System.Numerics.Vector3 as public fields.
        // Without IncludeFields, JSON would silently write empty objects and lose geometry.
        IncludeFields = true,
        MaxDepth = 128
    };

    private readonly string _rootDirectory;
    private readonly byte[] _key;
    private readonly object _keyLock = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _playerLocks = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _latestSavedAt = new();
    private bool _disposed;

    public FileBuilderRoomStore(string rootDirectory, byte[] encryptionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != SectorSaveKey.KeySizeBytes)
            throw new ArgumentException("Для AES-256-GCM требуется ключ длиной ровно 32 байта.", nameof(encryptionKey));

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _key = encryptionKey.ToArray();
    }

    public static FileBuilderRoomStore FromEnvironment(
        string rootDirectory,
        string variableName = EnvironmentVariableName)
    {
        byte[] key = SectorSaveKey.LoadFromEnvironment(variableName);
        try
        {
            return new FileBuilderRoomStore(rootDirectory, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<BuilderRoomSnapshot?> LoadAsync(
        Guid playerId,
        CancellationToken cancellationToken = default)
    {
        ValidatePlayerId(playerId);
        SemaphoreSlim gate = _playerLocks.GetOrAdd(playerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            string path = GetPath(playerId);
            if (!File.Exists(path))
                return null;

            byte[] envelope = await ReadBoundedFileAsync(path, cancellationToken);
            byte[] plaintext;
            try
            {
                plaintext = Decrypt(envelope, playerId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(envelope);
            }

            try
            {
                BuilderRoomSnapshot snapshot;
                try
                {
                    snapshot = JsonSerializer.Deserialize<BuilderRoomSnapshot>(plaintext, JsonOptions)
                        ?? throw new InvalidDataException("Файл Builder-сохранения пуст.");
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("Файл Builder-сохранения содержит некорректные данные.", exception);
                }

                BuilderRoomSnapshotService.Validate(snapshot);
                if (snapshot.PlayerId != playerId)
                    throw new InvalidDataException("PlayerId внутри Builder-сохранения не совпадает с владельцем файла.");

                _latestSavedAt.AddOrUpdate(playerId, snapshot.SavedAtUtc,
                    (_, current) => snapshot.SavedAtUtc > current ? snapshot.SavedAtUtc : current);
                return snapshot;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(
        BuilderRoomSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        BuilderRoomSnapshotService.Validate(snapshot);
        Guid playerId = snapshot.PlayerId;
        SemaphoreSlim gate = _playerLocks.GetOrAdd(playerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (_latestSavedAt.TryGetValue(playerId, out DateTimeOffset latest)
                && snapshot.SavedAtUtc < latest)
            {
                // Более старый snapshot мог быть захвачен до более свежей команды,
                // но завершить запись позже из-за планирования задач.
                return;
            }

            byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            if (plaintext.Length == 0 || plaintext.Length > MaximumPayloadBytes)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                throw new InvalidDataException("Builder-сохранение превышает допустимый размер.");
            }

            byte[] envelope;
            try
            {
                envelope = Encrypt(plaintext, playerId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            string? temporaryPath = null;
            try
            {
                EnsurePrivateDirectory();
                string path = GetPath(playerId);
                temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
                await WritePrivateFileAsync(temporaryPath, envelope, cancellationToken);
                File.Move(temporaryPath, path, overwrite: true);
                temporaryPath = null;
                _latestSavedAt.AddOrUpdate(playerId, snapshot.SavedAtUtc,
                    (_, current) => snapshot.SavedAtUtc > current ? snapshot.SavedAtUtc : current);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(envelope);
                if (temporaryPath is not null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private byte[] Encrypt(ReadOnlySpan<byte> plaintext, Guid playerId)
    {
        byte[] key = CopyKey();
        byte[] header = CreateHeader(playerId, plaintext.Length);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(header.AsSpan(28, NonceSize), plaintext, ciphertext, tag, header);

            byte[] envelope = new byte[HeaderSize + ciphertext.Length + TagSize];
            header.CopyTo(envelope, 0);
            ciphertext.CopyTo(envelope, HeaderSize);
            tag.CopyTo(envelope, HeaderSize + ciphertext.Length);
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(header);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private byte[] Decrypt(ReadOnlySpan<byte> envelope, Guid expectedPlayerId)
    {
        if (envelope.Length < HeaderSize + TagSize
            || envelope.Length > HeaderSize + MaximumPayloadBytes + TagSize)
            throw new InvalidDataException("Размер Builder-сохранения недопустим.");

        ReadOnlySpan<byte> header = envelope[..HeaderSize];
        if (!CryptographicOperations.FixedTimeEquals(header[..8], Magic)
            || BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4)) != EnvelopeVersion)
            throw new InvalidDataException("Неизвестный формат Builder-сохранения.");

        var storedPlayerId = new Guid(header.Slice(12, 16));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(40, 4));
        if (storedPlayerId != expectedPlayerId)
            throw new InvalidDataException("Файл Builder-сохранения не принадлежит запрошенному PlayerId.");
        if (payloadLength <= 0 || payloadLength > MaximumPayloadBytes
            || envelope.Length != HeaderSize + payloadLength + TagSize)
            throw new InvalidDataException("Длина зашифрованного Builder-снимка некорректна.");

        byte[] plaintext = new byte[payloadLength];
        byte[] key = CopyKey();
        try
        {
            ReadOnlySpan<byte> ciphertext = envelope.Slice(HeaderSize, payloadLength);
            ReadOnlySpan<byte> tag = envelope.Slice(HeaderSize + payloadLength, TagSize);
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(header.Slice(28, NonceSize), ciphertext, tag, plaintext, header);
            return plaintext;
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException(
                "Не удалось проверить Builder-сохранение. Возможны неверный ключ или изменение файла.",
                exception);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<byte[]> ReadBoundedFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16_384,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length < HeaderSize + TagSize || length > HeaderSize + MaximumPayloadBytes + TagSize)
            throw new InvalidDataException("Размер Builder-сохранения недопустим.");

        byte[] contents = new byte[(int)length];
        await stream.ReadExactlyAsync(contents.AsMemory(), cancellationToken);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Файл Builder-сохранения изменился во время чтения.");
        return contents;
    }

    private static async Task WritePrivateFileAsync(
        string path,
        byte[] contents,
        CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 16_384,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            options.UnixCreateMode = PrivateFileMode;

        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(contents.AsMemory(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private void EnsurePrivateDirectory()
    {
        Directory.CreateDirectory(_rootDirectory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(_rootDirectory, PrivateDirectoryMode);
    }

    private static byte[] CreateHeader(Guid playerId, int payloadLength)
    {
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), EnvelopeVersion);
        playerId.TryWriteBytes(header.AsSpan(12, 16));
        RandomNumberGenerator.Fill(header.AsSpan(28, NonceSize));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40, 4), payloadLength);
        return header;
    }

    private byte[] CopyKey()
    {
        lock (_keyLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _key.ToArray();
        }
    }

    private string GetPath(Guid playerId) =>
        Path.Combine(_rootDirectory, $"builder-{playerId:N}.sfbuilder");

    private static void ValidatePlayerId(Guid playerId)
    {
        if (playerId == Guid.Empty)
            throw new ArgumentException("PlayerId не может быть пустым.", nameof(playerId));
    }

    private void ThrowIfDisposed()
    {
        lock (_keyLock)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_keyLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_key);
        }

        foreach (SemaphoreSlim gate in _playerLocks.Values)
            gate.Dispose();
        _playerLocks.Clear();
    }
}
