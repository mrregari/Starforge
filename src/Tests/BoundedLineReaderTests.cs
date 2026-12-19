using System.Text;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BoundedLineReaderTests
{
    [Fact]
    public async Task ReadsMultipleUtf8LinesAndPreservesBufferedRemainder()
    {
        byte[] payload = Encoding.UTF8.GetBytes("первый\r\nsecond\n");
        using var stream = new MemoryStream(payload);
        using var reader = new BoundedLineReader(stream);

        Assert.Equal("первый", await reader.ReadLineAsync(64));
        Assert.Equal("second", await reader.ReadLineAsync(64));
        Assert.Null(await reader.ReadLineAsync(64));
    }

    [Fact]
    public async Task RejectsLineThatExceedsByteLimit()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("12345\n"));
        using var reader = new BoundedLineReader(stream);

        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await reader.ReadLineAsync(4));
    }

    [Fact]
    public async Task EnforcesLimitUsingUtf8BytesRatherThanCharacterCount()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ёж\n"));
        using var reader = new BoundedLineReader(stream);

        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await reader.ReadLineAsync(3));
    }

    [Fact]
    public async Task RejectsInvalidUtf8InsteadOfSilentlyReplacingBytes()
    {
        using var stream = new MemoryStream([0xC3, 0x28, 0x0A]);
        using var reader = new BoundedLineReader(stream);

        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await reader.ReadLineAsync(16));
    }

    [Fact]
    public async Task TimesOutWhenPeerStartsButDoesNotCompleteAFrame()
    {
        await using var stream = new PartialThenStalledStream();
        using var reader = new BoundedLineReader(stream, TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<TimeoutException>(
            async () => await reader.ReadLineAsync(64));
    }

    [Fact]
    public async Task DoesNotApplyFrameTimeoutBeforeTheFirstByteArrives()
    {
        await using var stream = new DelayedCompleteLineStream(TimeSpan.FromMilliseconds(200));
        using var reader = new BoundedLineReader(stream, TimeSpan.FromMilliseconds(100));

        Assert.Equal("ready", await reader.ReadLineAsync(64));
    }

    [Fact]
    public async Task ReturnsFinalUnterminatedLineAtEndOfStream()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("final"));
        using var reader = new BoundedLineReader(stream);

        Assert.Equal("final", await reader.ReadLineAsync(16));
        Assert.Null(await reader.ReadLineAsync(16));
    }

    private sealed class PartialThenStalledStream : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                byte[] partial = Encoding.UTF8.GetBytes("partial");
                partial.AsMemory().CopyTo(buffer);
                return partial.Length;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelayedCompleteLineStream(TimeSpan delay) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
                return 0;

            await Task.Delay(delay, cancellationToken);
            _sent = true;
            byte[] line = Encoding.UTF8.GetBytes("ready\n");
            line.AsMemory().CopyTo(buffer);
            return line.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
