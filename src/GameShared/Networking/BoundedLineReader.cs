using System.Buffers;
using System.Text;

namespace GameShared.Networking;

/// <summary>
/// Reads newline-delimited UTF-8 frames without allowing an unbounded line allocation.
/// Bytes after one line remain buffered for the next call.
/// </summary>
public sealed class BoundedLineReader : IDisposable
{
    private const int BufferSize = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[BufferSize];
    private int _offset;
    private int _count;
    private bool _disposed;

    public BoundedLineReader(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (!stream.CanRead)
            throw new ArgumentException("The stream must be readable.", nameof(stream));
    }

    /// <summary>
    /// Reads one LF-terminated frame, allowing an optional preceding CR.
    /// The byte limit is enforced before data is appended to the line buffer.
    /// A final unterminated frame is returned when the stream reaches EOF.
    /// </summary>
    public async ValueTask<string?> ReadLineAsync(
        int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);

        var line = new ArrayBufferWriter<byte>(Math.Min(maximumBytes, BufferSize));
        bool reachedEnd = false;

        while (true)
        {
            if (_offset >= _count)
            {
                _count = await _stream.ReadAsync(_buffer.AsMemory(0, BufferSize), cancellationToken)
                    .ConfigureAwait(false);
                _offset = 0;
                if (_count == 0)
                {
                    reachedEnd = true;
                    break;
                }
            }

            int available = _count - _offset;
            int newlineOffset = Array.IndexOf(_buffer, (byte)'\n', _offset, available);
            int segmentLength = newlineOffset >= 0 ? newlineOffset - _offset : available;

            if (segmentLength > maximumBytes - line.WrittenCount)
                throw new InvalidDataException($"Network frame exceeds the {maximumBytes}-byte limit.");

            if (segmentLength > 0)
            {
                line.Write(_buffer.AsSpan(_offset, segmentLength));
                _offset += segmentLength;
            }

            if (newlineOffset >= 0)
            {
                _offset++; // consume LF; bytes from the next frame stay buffered.
                break;
            }
        }

        if (reachedEnd && line.WrittenCount == 0)
            return null;

        byte[] payload = line.WrittenMemory.ToArray();
        if (payload.Length > 0 && payload[^1] == (byte)'\r')
            Array.Resize(ref payload, payload.Length - 1);

        try
        {
            return StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Network frame is not valid UTF-8.", exception);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        // The small buffer is owned by this reader and will be reclaimed with it.
        // Do not return it to a pool while an in-flight asynchronous read may still use it.
    }
}
