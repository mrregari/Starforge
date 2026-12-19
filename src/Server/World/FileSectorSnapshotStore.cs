using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Файловое хранилище зашифрованных снимков. Без 256-битного ключа открыть или изменить
/// содержимое файла невозможно; незашифрованный режим отсутствует.
/// </summary>
public sealed class FileSectorSnapshotStore : IDisposable
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SFGSAVE1");
    private const int EnvelopeVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 8 + 4 + 16 + NonceSize + 4;
    private const int MaximumFileSize = HeaderSize + SectorSnapshotBinaryCodec.MaximumPayloadBytes + TagSize;
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _rootDirectory;
    private readonly object _keyLock = new();
    private readonly byte[] _key;
    private readonly ConcurrentDictionary<SectorId, SemaphoreSlim> _saveLocks = new();
    private readonly ConcurrentDictionary<SectorId, long> _latestSavedAtUtcMilliseconds = new();
    private bool _disposed;

    public FileSectorSnapshotStore(string rootDirectory, byte[] encryptionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != SectorSaveKey.KeySizeBytes)
            throw new ArgumentException("Для AES-256-GCM требуется ключ длиной ровно 32 байта.", nameof(encryptionKey));

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _key = encryptionKey.ToArray();
    }

    /// <summary>Создаёт хранилище, считывая ключ из внешней переменной окружения.</summary>
    public static FileSectorSnapshotStore FromEnvironment(
        string rootDirectory,
        string variableName = SectorSaveKey.EnvironmentVariableName)
    {
        byte[] key = SectorSaveKey.LoadFromEnvironment(variableName);
        try
        {
            return new FileSectorSnapshotStore(rootDirectory, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task SaveAsync(SectorSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SectorSnapshotService.Validate(snapshot);

        SemaphoreSlim saveLock = _saveLocks.GetOrAdd(snapshot.SectorId, static _ => new SemaphoreSlim(1, 1));
        await saveLock.WaitAsync(cancellationToken);
        try
        {
            long savedAtMilliseconds = snapshot.SavedAtUtc.ToUnixTimeMilliseconds();
            if (!_latestSavedAtUtcMilliseconds.TryGetValue(snapshot.SectorId, out long latestSavedAtMilliseconds))
            {
                // На первом сохранении в процессе учитываем файл, оставшийся от предыдущего запуска.
                SectorSnapshot? persisted = await LoadAsync(snapshot.SectorId, cancellationToken);
                if (persisted is not null)
                {
                    latestSavedAtMilliseconds = persisted.SavedAtUtc.ToUnixTimeMilliseconds();
                    _latestSavedAtUtcMilliseconds[snapshot.SectorId] = latestSavedAtMilliseconds;
                }
            }

            if (_latestSavedAtUtcMilliseconds.TryGetValue(snapshot.SectorId, out latestSavedAtMilliseconds)
                && savedAtMilliseconds <= latestSavedAtMilliseconds)
            {
                return;
            }

            byte[] plaintext = SectorSnapshotBinaryCodec.Serialize(snapshot);
            byte[]? encryptedFile = null;
            try
            {
                encryptedFile = Encrypt(snapshot.SectorId, plaintext);
                EnsurePrivateDirectory();
                string destination = GetPath(snapshot.SectorId);
                string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";

                try
                {
                    await using (FileStream stream = OpenPrivateTemporaryFile(temporary))
                    {
                        await stream.WriteAsync(encryptedFile, cancellationToken);
                        await stream.FlushAsync(cancellationToken);
                        stream.Flush(flushToDisk: true);
                    }

                    File.Move(temporary, destination, overwrite: true);
                    _latestSavedAtUtcMilliseconds[snapshot.SectorId] = savedAtMilliseconds;
                }
                finally
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (encryptedFile is not null)
                    CryptographicOperations.ZeroMemory(encryptedFile);
            }
        }
        finally
        {
            saveLock.Release();
        }
    }

    public async Task<SectorSnapshot?> LoadAsync(
        SectorId sectorId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!sectorId.IsValid)
            throw new ArgumentException("Требуется действительный SectorId.", nameof(sectorId));

        string path = GetPath(sectorId);
        if (!File.Exists(path))
            return null;

        byte[] encryptedFile = await ReadBoundedFileAsync(path, cancellationToken);
        byte[]? plaintext = null;
        try
        {
            plaintext = Decrypt(sectorId, encryptedFile);
            SectorSnapshot snapshot = SectorSnapshotBinaryCodec.Deserialize(plaintext);
            if (snapshot.SectorId != sectorId)
                throw new InvalidDataException("SectorId внутри снимка не совпадает с запрошенным сектором.");
            return snapshot;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptedFile);
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task<bool> DeleteAsync(SectorId sectorId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!sectorId.IsValid)
            throw new ArgumentException("Требуется действительный SectorId.", nameof(sectorId));

        SemaphoreSlim saveLock = _saveLocks.GetOrAdd(sectorId, static _ => new SemaphoreSlim(1, 1));
        await saveLock.WaitAsync();
        try
        {
            string path = GetPath(sectorId);
            bool existed = File.Exists(path);
            if (existed)
                File.Delete(path);

            _latestSavedAtUtcMilliseconds.TryRemove(sectorId, out _);
            return existed;
        }
        finally
        {
            saveLock.Release();
        }
    }

    public void Dispose()
    {
        lock (_keyLock)
        {
            if (_disposed)
                return;

            CryptographicOperations.ZeroMemory(_key);
            foreach (SemaphoreSlim saveLock in _saveLocks.Values)
                saveLock.Dispose();
            _saveLocks.Clear();
            _latestSavedAtUtcMilliseconds.Clear();
            _disposed = true;
        }
    }

    private byte[] Encrypt(SectorId sectorId, byte[] plaintext)
    {
        byte[] key = CopyKey();
        try
        {
            byte[] header = CreateHeader(sectorId, plaintext.Length);
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[TagSize];
            ReadOnlySpan<byte> nonce = header.AsSpan(28, NonceSize);

            try
            {
                using (var aes = new AesGcm(key, TagSize))
                    aes.Encrypt(nonce, plaintext, ciphertext, tag, header);

                var result = new byte[header.Length + ciphertext.Length + tag.Length];
                header.CopyTo(result, 0);
                ciphertext.CopyTo(result, header.Length);
                tag.CopyTo(result, header.Length + ciphertext.Length);
                return result;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ciphertext);
                CryptographicOperations.ZeroMemory(tag);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private byte[] Decrypt(SectorId expectedSectorId, byte[] encryptedFile)
    {
        ReadOnlySpan<byte> header = encryptedFile.AsSpan(0, HeaderSize);
        if (!header[..Magic.Length].SequenceEqual(Magic))
            throw new InvalidDataException("Неизвестный формат файла сохранения.");

        int envelopeVersion = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
        if (envelopeVersion != EnvelopeVersion)
            throw new InvalidDataException($"Неподдерживаемая версия контейнера сохранения: {envelopeVersion}.");

        var storedSectorId = new SectorId(new Guid(header.Slice(12, 16)));
        if (storedSectorId != expectedSectorId)
            throw new InvalidDataException("Файл сохранения принадлежит другому сектору.");

        int ciphertextLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(40, 4));
        if (ciphertextLength < 0
            || ciphertextLength > SectorSnapshotBinaryCodec.MaximumPayloadBytes
            || (long)HeaderSize + ciphertextLength + TagSize != encryptedFile.Length)
        {
            throw new InvalidDataException("Длина зашифрованного снимка некорректна.");
        }

        ReadOnlySpan<byte> nonce = header.Slice(28, NonceSize);
        ReadOnlySpan<byte> ciphertext = encryptedFile.AsSpan(HeaderSize, ciphertextLength);
        ReadOnlySpan<byte> tag = encryptedFile.AsSpan(HeaderSize + ciphertextLength, TagSize);
        byte[] plaintext = new byte[ciphertextLength];
        byte[] key = CopyKey();

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, header);
            return plaintext;
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException(
                "Не удалось проверить подлинность сохранения. Возможны неверный ключ или изменение файла.",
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
        if (length < HeaderSize + TagSize || length > MaximumFileSize)
            throw new InvalidDataException("Размер файла сохранения сектора недопустим.");

        var contents = new byte[(int)length];
        await stream.ReadExactlyAsync(contents.AsMemory(), cancellationToken);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Файл сохранения изменился во время чтения.");

        return contents;
    }

    private static byte[] CreateHeader(SectorId sectorId, int ciphertextLength)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), EnvelopeVersion);
        sectorId.Value.TryWriteBytes(header.AsSpan(12, 16));
        RandomNumberGenerator.Fill(header.AsSpan(28, NonceSize));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40, 4), ciphertextLength);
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

    private void EnsurePrivateDirectory()
    {
        Directory.CreateDirectory(_rootDirectory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(_rootDirectory, PrivateDirectoryMode);
    }

    private static FileStream OpenPrivateTemporaryFile(string path)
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

        return new FileStream(path, options);
    }

    private string GetPath(SectorId sectorId) =>
        Path.Combine(_rootDirectory, $"sector-{sectorId.Value:N}.sfsave");
}
