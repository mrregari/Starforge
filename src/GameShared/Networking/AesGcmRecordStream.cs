using System.Buffers.Binary;
using System.Security.Cryptography;

namespace GameShared.Networking;

/// <summary>
/// Length-prefixed AES-256-GCM record stream used after successful OPAQUE authentication.
/// Client-to-server and server-to-client records use distinct nonce prefixes and
/// monotonically increasing sequence numbers. The wrapped stream is not a TLS replacement;
/// it protects application traffic when the outer TLS certificate is intentionally untrusted.
/// </summary>
public sealed class AesGcmRecordStream : Stream
{
    private const int HeaderSize = sizeof(int);
    private const int TagSize = 16;
    private const int MaximumRecordSize = 64 * 1024;

    private const uint ClientDirection = 0x434C4E54; // "CLNT"
    private const uint ServerDirection = 0x53525652; // "SRVR"

    private readonly Stream _inner;
    // AesGcm хранит изменяемое состояние OpenSSL/CNG и не потокобезопасен.
    // Чтение и запись идут одновременно, поэтому каждому направлению нужен свой экземпляр.
    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;
    private readonly bool _leaveOpen;
    private readonly uint _writeDirection;
    private readonly uint _readDirection;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private byte[] _pendingPlaintext = [];
    private int _pendingOffset;
    private ulong _writeSequence;
    private ulong _readSequence;
    private bool _disposed;

    public AesGcmRecordStream(Stream inner, ReadOnlySpan<byte> key, bool isServer, bool leaveOpen = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (!inner.CanRead || !inner.CanWrite)
            throw new ArgumentException("Внутренний поток должен поддерживать чтение и запись.", nameof(inner));
        if (key.Length != 32)
            throw new ArgumentException("Для AES-256-GCM требуется ключ длиной 32 байта.", nameof(key));

        AesGcm encryptor = new(key, TagSize);
        try
        {
            _decryptor = new AesGcm(key, TagSize);
            _encryptor = encryptor;
        }
        catch
        {
            encryptor.Dispose();
            throw;
        }
        _leaveOpen = leaveOpen;
        _writeDirection = isServer ? ServerDirection : ClientDirection;
        _readDirection = isServer ? ClientDirection : ServerDirection;
    }

    public override bool CanRead => !_disposed && _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed && _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
            return 0;

        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pendingOffset >= _pendingPlaintext.Length)
            {
                CryptographicOperations.ZeroMemory(_pendingPlaintext);
                _pendingPlaintext = [];
                _pendingOffset = 0;
                if (!await ReadNextRecordAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
            }

            int count = Math.Min(buffer.Length, _pendingPlaintext.Length - _pendingOffset);
            _pendingPlaintext.AsMemory(_pendingOffset, count).CopyTo(buffer);
            _pendingOffset += count;
            return count;
        }
        finally
        {
            _readGate.Release();
        }
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
            return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = Math.Min(MaximumRecordSize, buffer.Length - offset);
                if (_writeSequence == ulong.MaxValue)
                    throw new CryptographicException("Исчерпан счётчик защищённого сетевого потока.");
                ulong sequence = ++_writeSequence;

                byte[] header = new byte[HeaderSize];
                BinaryPrimitives.WriteInt32BigEndian(header, count);
                byte[] nonce = CreateNonce(_writeDirection, sequence);
                byte[] ciphertext = new byte[count];
                byte[] tag = new byte[TagSize];
                byte[] packet = new byte[HeaderSize + count + TagSize];
                header.CopyTo(packet, 0);

                try
                {
                    _encryptor.Encrypt(
                        nonce,
                        buffer.Span.Slice(offset, count),
                        ciphertext,
                        tag,
                        header);
                    ciphertext.CopyTo(packet, HeaderSize);
                    tag.CopyTo(packet, HeaderSize + count);
                    await _inner.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(nonce);
                    CryptographicOperations.ZeroMemory(ciphertext);
                    CryptographicOperations.ZeroMemory(tag);
                    CryptographicOperations.ZeroMemory(packet);
                }

                offset += count;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private async ValueTask<bool> ReadNextRecordAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderSize];
        int headerBytes = await ReadAtLeastAsync(header, allowCleanEnd: true, cancellationToken).ConfigureAwait(false);
        if (headerBytes == 0)
            return false;
        if (headerBytes != HeaderSize)
            throw new EndOfStreamException("Оборван заголовок защищённого сетевого пакета.");

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 1 or > MaximumRecordSize)
            throw new InvalidDataException("Защищённый сетевой пакет имеет недопустимый размер.");
        if (_readSequence == ulong.MaxValue)
            throw new CryptographicException("Исчерпан счётчик защищённого сетевого потока.");

        byte[] ciphertext = new byte[length];
        byte[] tag = new byte[TagSize];
        byte[] plaintext = new byte[length];
        byte[] nonce = CreateNonce(_readDirection, ++_readSequence);
        try
        {
            await ReadExactlyFromInnerAsync(ciphertext, cancellationToken).ConfigureAwait(false);
            await ReadExactlyFromInnerAsync(tag, cancellationToken).ConfigureAwait(false);
            _decryptor.Decrypt(nonce, ciphertext, tag, plaintext, header);
            _pendingPlaintext = plaintext;
            _pendingOffset = 0;
            plaintext = [];
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(header);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async ValueTask<int> ReadAtLeastAsync(
        Memory<byte> destination,
        bool allowCleanEnd,
        CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = await _inner.ReadAsync(destination[total..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (total == 0 && allowCleanEnd)
                    return 0;
                break;
            }
            total += read;
        }
        return total;
    }

    private async ValueTask ReadExactlyFromInnerAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        int read = await ReadAtLeastAsync(destination, allowCleanEnd: false, cancellationToken).ConfigureAwait(false);
        if (read != destination.Length)
            throw new EndOfStreamException("Оборван защищённый сетевой пакет.");
    }

    private static byte[] CreateNonce(uint direction, ulong sequence)
    {
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(0, 4), direction);
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4, 8), sequence);
        return nonce;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _encryptor.Dispose();
            _decryptor.Dispose();
            CryptographicOperations.ZeroMemory(_pendingPlaintext);
            _pendingPlaintext = [];
            if (!_leaveOpen)
                _inner.Dispose();
            _readGate.Dispose();
            _writeGate.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _encryptor.Dispose();
            _decryptor.Dispose();
            CryptographicOperations.ZeroMemory(_pendingPlaintext);
            _pendingPlaintext = [];
            if (!_leaveOpen)
                await _inner.DisposeAsync().ConfigureAwait(false);
            _readGate.Dispose();
            _writeGate.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
