using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using GameShared.Content;
using GameShared.Networking;
using Starforge.Client.Networking;
using Xunit;

namespace Starforge.Tests;

/// <summary>
/// Exercises the production Server entry point as a separate OS process, rather than
/// hosting TcpGameServer inside the test process.
/// </summary>
[Collection("ServerIntegration")]
public sealed class DedicatedServerProcessIntegrationTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ServerProcess_AcceptsHostAndSevenGuestsOverRealTcp()
    {
        string dataDirectory = Path.Combine(
            Path.GetTempPath(),
            "Starforge.DedicatedProcessTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDirectory);

        Guid saveOwner = Guid.NewGuid();
        int port = FindAvailableTcpPort();
        Process? server = null;
        bool serverStarted = false;
        var output = new ConcurrentQueue<string>();
        Task? stdoutPump = null;
        Task? stderrPump = null;

        try
        {
            string repositoryRoot = FindRepositoryRoot();
            string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
                ?? "Release";
            string serverDirectory = Path.Combine(
                repositoryRoot, "src", "Server", "bin", configuration, "net10.0");
            string serverAssembly = Path.Combine(serverDirectory, "Server.dll");
            Assert.True(
                File.Exists(serverAssembly),
                $"Server assembly was not built at '{serverAssembly}'. Build the solution before running process integration tests.");

            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = serverDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(serverAssembly);

            // Do not allow the test runner's STARFORGE_* variables to silently alter
            // the production entry point's security or data-directory configuration.
            foreach (string key in startInfo.Environment.Keys
                         .Where(key => key.StartsWith("STARFORGE_", StringComparison.Ordinal))
                         .ToArray())
            {
                startInfo.Environment.Remove(key);
            }

            startInfo.Environment["STARFORGE_LOCAL_OFFLINE"] = "1";
            startInfo.Environment["STARFORGE_LOCAL_GUESTS"] = "1";
            startInfo.Environment["STARFORGE_BIND_ADDRESS"] = IPAddress.Loopback.ToString();
            startInfo.Environment["STARFORGE_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["STARFORGE_LOCAL_PLAYER_ID"] = saveOwner.ToString("D");
            startInfo.Environment["STARFORGE_DATA_DIR"] = dataDirectory;
            startInfo.Environment["STARFORGE_PARENT_CONTROL"] = "1";

            server = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            serverStarted = server.Start();
            Assert.True(serverStarted, "Could not start the production Server process.");
            stdoutPump = DrainAsync(server.StandardOutput, output, "stdout");
            stderrPump = DrainAsync(server.StandardError, output, "stderr");

            GameContent content = ContentLoader.Load();
            using TcpGameClient host = await ConnectWhenReadyAsync(
                server,
                IPAddress.Loopback.ToString(),
                port,
                content.Hash,
                "Process Host",
                output);

            Assert.Equal(saveOwner, host.PlayerId);

            var guests = new TcpGameClient?[7];
            try
            {
                // Start every guest handshake together against the separate production
                // server process. Each task records its client immediately for safe cleanup
                // even if another handshake fails.
                await Task.WhenAll(Enumerable.Range(0, guests.Length).Select(async index =>
                {
                    TcpGameClient guest = await TcpGameClient.ConnectLocalGuestAsync(
                        IPAddress.Loopback.ToString(),
                        port,
                        content.Hash,
                        $"Process Guest {index + 1}");
                    guests[index] = guest;
                }));

                TcpGameClient[] connectedGuests = guests
                    .Select(guest => guest ?? throw new InvalidOperationException("Guest handshake did not return a client."))
                    .ToArray();
                Assert.Equal(7, connectedGuests.Length);
                Assert.Equal(8, connectedGuests.Select(guest => guest.PlayerId).Append(host.PlayerId).Distinct().Count());
                Assert.All(connectedGuests, guest => Assert.NotEqual(saveOwner, guest.PlayerId));

                ServerMessage world = await ReadMessageAsync(
                    host, NetworkMessageTypes.WorldSnapshot, server, output);
                Assert.NotNull(world.Blocks);
                Assert.NotEmpty(world.Blocks!);

                ServerMessage entities = await ReadMessageAsync(
                    host, NetworkMessageTypes.EntitySnapshot, server, output);
                Assert.NotNull(entities.Entities);
                Assert.NotEmpty(entities.Entities!);

                // At least one invited client must also receive the production server's
                // private Builder/world snapshots, not only an accepted handshake.
                ServerMessage guestWorld = await ReadMessageAsync(
                    connectedGuests[0], NetworkMessageTypes.WorldSnapshot, server, output);
                Assert.NotNull(guestWorld.Blocks);
                Assert.NotEmpty(guestWorld.Blocks!);
                ServerMessage guestEntities = await ReadMessageAsync(
                    connectedGuests[0], NetworkMessageTypes.EntitySnapshot, server, output);
                Assert.NotNull(guestEntities.Entities);
                Assert.NotEmpty(guestEntities.Entities!);
            }
            finally
            {
                foreach (TcpGameClient? guest in guests)
                    guest?.Dispose();
            }

            // Closing the host first exercises the normal disconnect-save path.
            host.Dispose();
            await server.StandardInput.WriteLineAsync("shutdown");
            using var shutdownTimeout = new CancellationTokenSource(ShutdownTimeout);
            await server.WaitForExitAsync(shutdownTimeout.Token);
            Assert.Equal(0, server.ExitCode);

            Assert.True(
                Directory.Exists(Path.Combine(dataDirectory, "builders")),
                "The production server did not create its Builder persistence directory.");
            Assert.True(
                Directory.Exists(Path.Combine(dataDirectory, "sectors")),
                "The production server did not create its sector persistence directory.");
        }
        catch (Exception exception) when (serverStarted && server is not null && server.HasExited)
        {
            throw new InvalidOperationException(
                $"Dedicated Server process exited with code {server.ExitCode}. Output:\n{string.Join(Environment.NewLine, output)}",
                exception);
        }
        finally
        {
            if (server is not null)
            {
                try
                {
                    if (serverStarted && !server.HasExited)
                    {
                        try
                        {
                            await server.StandardInput.WriteLineAsync("shutdown");
                            using var timeout = new CancellationTokenSource(ShutdownTimeout);
                            await server.WaitForExitAsync(timeout.Token);
                        }
                        catch
                        {
                            if (!server.HasExited)
                                server.Kill(entireProcessTree: true);
                        }
                    }
                }
                finally
                {
                    server.Dispose();
                }
            }

            if (stdoutPump is not null)
                await stdoutPump;
            if (stderrPump is not null)
                await stderrPump;

            if (Directory.Exists(dataDirectory))
                Directory.Delete(dataDirectory, recursive: true);
        }
    }

    private static async Task<TcpGameClient> ConnectWhenReadyAsync(
        Process server,
        string host,
        int port,
        string contentHash,
        string playerName,
        ConcurrentQueue<string> output)
    {
        using var timeout = new CancellationTokenSource(StartupTimeout);
        Exception? lastConnectionError = null;

        while (!timeout.IsCancellationRequested)
        {
            if (server.HasExited)
                throw new InvalidOperationException(
                    $"Dedicated Server exited before accepting a client. Exit code: {server.ExitCode}. Output:\n{string.Join(Environment.NewLine, output)}");

            try
            {
                return await TcpGameClient.ConnectLocalOfflineAsync(
                    host, port, contentHash, playerName);
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                lastConnectionError = exception;
                await Task.Delay(100);
            }
        }

        throw new TimeoutException(
            $"Dedicated Server did not accept a local client within {StartupTimeout}. Last connection error: {lastConnectionError?.Message}. Output:\n{string.Join(Environment.NewLine, output)}",
            lastConnectionError);
    }

    private static async Task<ServerMessage> ReadMessageAsync(
        TcpGameClient client,
        string expectedType,
        Process server,
        ConcurrentQueue<string> output)
    {
        using var timeout = new CancellationTokenSource(MessageTimeout);
        while (!timeout.IsCancellationRequested)
        {
            while (client.TryDequeueMessage(out ServerMessage message))
            {
                if (message.Type == expectedType)
                    return message;
            }

            if (server.HasExited)
                throw new InvalidOperationException(
                    $"Dedicated Server exited while waiting for '{expectedType}'. Exit code: {server.ExitCode}. Output:\n{string.Join(Environment.NewLine, output)}");

            await Task.Delay(10);
        }

        throw new TimeoutException(
            $"Timed out waiting for '{expectedType}' from the separate Server process. Output:\n{string.Join(Environment.NewLine, output)}");
    }

    private static async Task DrainAsync(
        StreamReader reader,
        ConcurrentQueue<string> output,
        string streamName)
    {
        while (await reader.ReadLineAsync() is { } line)
            output.Enqueue($"[{streamName}] {line}");
    }

    private static int FindAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AbyssalStarForge.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate AbyssalStarForge.slnx from '{AppContext.BaseDirectory}'.");
    }
}
