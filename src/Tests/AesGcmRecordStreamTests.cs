using System.Net;
using System.Net.Sockets;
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
    [Fact]
    public async Task Records_SupportConcurrentFullDuplexTraffic()
    {
        const int frameCount = 192;
        const int frameSize = 512;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clientPayload = RandomNumberGenerator.GetBytes(frameCount * frameSize);
        byte[] serverPayload = RandomNumberGenerator.GetBytes(frameCount * frameSize);
        byte[] receivedByServer = new byte[clientPayload.Length];
        byte[] receivedByClient = new byte[serverPayload.Length];

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var clientSocket = new TcpClient { NoDelay = true };
            Task connectTask = clientSocket.ConnectAsync(IPAddress.Loopback, port);
            using TcpClient serverSocket = await listener.AcceptTcpClientAsync();
            await connectTask;
            serverSocket.NoDelay = true;

            await using var client = new AesGcmRecordStream(
                clientSocket.GetStream(), key, isServer: false, leaveOpen: true);
            await using var server = new AesGcmRecordStream(
                serverSocket.GetStream(), key, isServer: true, leaveOpen: true);

            async Task SendFramesAsync(Stream stream, byte[] payload)
            {
                for (int offset = 0; offset < payload.Length; offset += frameSize)
                    await stream.WriteAsync(payload.AsMemory(offset, frameSize));
            }

            static async Task ReceivePayloadAsync(Stream stream, byte[] destination)
            {
                byte[] buffer = new byte[2048];
                int offset = 0;
                while (offset < destination.Length)
                {
                    int requested = Math.Min(buffer.Length, destination.Length - offset);
                    int read = await stream.ReadAsync(buffer.AsMemory(0, requested));
                    Assert.True(read > 0, "Защищённый поток завершился до получения всех записей.");
                    buffer.AsMemory(0, read).CopyTo(destination.AsMemory(offset));
                    offset += read;
                }
            }

            await Task.WhenAll(
                SendFramesAsync(client, clientPayload),
                ReceivePayloadAsync(server, receivedByServer),
                SendFramesAsync(server, serverPayload),
                ReceivePayloadAsync(client, receivedByClient))
                .WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(clientPayload, receivedByServer);
            Assert.Equal(serverPayload, receivedByClient);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clientPayload);
            CryptographicOperations.ZeroMemory(serverPayload);
        }
    }

}
