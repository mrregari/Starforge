using System.Security.Cryptography;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class AesGcmRecordStreamTests
{
    [Fact]
    public async Task Records_RoundTripAcrossMultipleFramesAndSmallReads()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] payload = RandomNumberGenerator.GetBytes(180_000);
        byte[] packet;

        try
        {
            using (var backing = new MemoryStream())
            {
                await using (var writer = new AesGcmRecordStream(backing, key, isServer: false, leaveOpen: true))
                    await writer.WriteAsync(payload);
                packet = backing.ToArray();
            }

            Assert.NotEqual(payload, packet);

            using var incoming = new MemoryStream(packet);
            await using var reader = new AesGcmRecordStream(incoming, key, isServer: true, leaveOpen: true);
            using var output = new MemoryStream();
            byte[] buffer = new byte[733];
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
                output.Write(buffer, 0, read);

            Assert.Equal(payload, output.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    [Fact]
    public async Task Records_RejectTampering()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] packet;
            using (var backing = new MemoryStream())
            {
                await using (var writer = new AesGcmRecordStream(backing, key, isServer: false, leaveOpen: true))
                    await writer.WriteAsync("private payload"u8.ToArray());
                packet = backing.ToArray();
            }

            packet[^1] ^= 0x40;
            using var incoming = new MemoryStream(packet);
            await using var reader = new AesGcmRecordStream(incoming, key, isServer: true, leaveOpen: true);
            await Assert.ThrowsAsync<AuthenticationTagMismatchException>(async () =>
            {
                _ = await reader.ReadAsync(new byte[64]);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Fact]
    public async Task BothDirections_UseIndependentNonceSpaces()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] packet;
            using (var backing = new MemoryStream())
            {
                await using (var writer = new AesGcmRecordStream(backing, key, isServer: true, leaveOpen: true))
                    await writer.WriteAsync("server-to-client"u8.ToArray());
                packet = backing.ToArray();
            }

            using var incoming = new MemoryStream(packet);
            await using var reader = new AesGcmRecordStream(incoming, key, isServer: false, leaveOpen: true);
            byte[] buffer = new byte[64];
            int count = await reader.ReadAsync(buffer);
            Assert.Equal("server-to-client", System.Text.Encoding.UTF8.GetString(buffer, 0, count));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
