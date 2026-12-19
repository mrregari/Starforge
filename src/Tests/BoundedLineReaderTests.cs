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
    public async Task ReturnsFinalUnterminatedLineAtEndOfStream()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("final"));
        using var reader = new BoundedLineReader(stream);

        Assert.Equal("final", await reader.ReadLineAsync(16));
        Assert.Null(await reader.ReadLineAsync(16));
    }
}
