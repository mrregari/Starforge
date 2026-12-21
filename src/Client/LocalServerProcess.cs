using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Starforge.Client;

/// <summary>
/// Запускает локальный dedicated server для одиночной игры.
/// Сервер остаётся отдельным процессом и использует обычный сетевой протокол клиента.
/// </summary>
public sealed class LocalServerProcess : IDisposable
{
    private readonly Process _process;
    private int _disposed;

    private LocalServerProcess(Process process, int port, string dataDirectory)
    {
        _process = process;
        Port = port;
        DataDirectory = dataDirectory;
    }

    public int Port { get; }
    public string DataDirectory { get; }

    public static async Task<LocalServerProcess> StartAsync(
        string accessPassword,
        int requestedPort = 0,
        CancellationToken cancellationToken = default)
    {
        if (accessPassword.Length is < 10 or > 128)
            throw new ArgumentException("Пароль локального сервера должен содержать от 10 до 128 символов.", nameof(accessPassword));
        if (requestedPort is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(requestedPort));

        int port = requestedPort == 0 ? FindAvailablePort() : requestedPort;
        string dataDirectory = GetLocalDataDirectory();
        Directory.CreateDirectory(dataDirectory);

        (string executable, string? argument) = ResolveServerExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (argument is not null)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment["STARFORGE_DATA_DIR"] = dataDirectory;
        startInfo.Environment["STARFORGE_SERVER_ACCESS_PASSWORD"] = accessPassword;
        startInfo.Environment["STARFORGE_SERVER_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["STARFORGE_SERVER_BIND_ADDRESS"] = IPAddress.Loopback.ToString();
        startInfo.Environment["STARFORGE_DEVELOPER_ALLOW_ALL"] = "true";
        startInfo.Environment["STARFORGE_PARENT_PROCESS_ID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["STARFORGE_LOCAL_SERVER"] = "true";

        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить локальный сервер.");

        var localServer = new LocalServerProcess(process, port, dataDirectory);
        try
        {
            await localServer.WaitUntilReadyAsync(cancellationToken);
            return localServer;
        }
        catch
        {
            localServer.Kill();
            throw;
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));

        while (!timeout.IsCancellationRequested)
        {
            if (_process.HasExited)
                throw new InvalidOperationException(
                    $"Локальный сервер завершился при запуске (код {_process.ExitCode}). Проверьте Data и каталог сохранений.");

            using var probe = new TcpClient();
            try
            {
                await probe.ConnectAsync(IPAddress.Loopback, Port, timeout.Token);
                return;
            }
            catch (SocketException)
            {
                // Listener ещё не готов.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await Task.Delay(150, timeout.Token);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException("Локальный сервер не начал принимать подключения за отведённое время.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.WriteLine("shutdown");
                _process.StandardInput.Flush();
            }
        }
        catch (InvalidOperationException) { }
        catch (IOException) { }

        _ = StopAfterRequestAsync(_process);
    }

    private static async Task StopAfterRequestAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch (InvalidOperationException) { }
        }
        catch (InvalidOperationException) { }
        finally
        {
            process.Dispose();
        }
    }

    private void Kill()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.WaitForExit(3000);
        }
        catch (InvalidOperationException) { }
        finally
        {
            _process.Dispose();
        }
    }

    private static int FindAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string GetLocalDataDirectory()
    {
        string baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                throw new InvalidOperationException("Не удалось определить каталог данных пользователя.");
            baseDirectory = OperatingSystem.IsLinux()
                ? Path.Combine(home, ".local", "share")
                : home;
        }

        return Path.Combine(baseDirectory, "Starforge", "SinglePlayer", "Server");
    }

    private static (string Executable, string? Argument) ResolveServerExecutable()
    {
        string overridePath = Environment.GetEnvironmentVariable("STARFORGE_SERVER_EXECUTABLE") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string fullPath = Path.GetFullPath(overridePath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("STARFORGE_SERVER_EXECUTABLE указывает на отсутствующий файл.", fullPath);
            return fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? ("dotnet", fullPath)
                : (fullPath, null);
        }

        string appHost = OperatingSystem.IsWindows() ? "Server.exe" : "Server";
        string bundled = Path.Combine(AppContext.BaseDirectory, "Server", appHost);
        if (File.Exists(bundled))
            return (bundled, null);

        string bundledDll = Path.Combine(AppContext.BaseDirectory, "Server", "Server.dll");
        if (File.Exists(bundledDll))
            return ("dotnet", bundledDll);

        foreach (string root in EnumerateSearchRoots())
        foreach (string configuration in new[] { "Release", "Debug" })
        {
            string output = Path.Combine(root, "src", "Server", "bin", configuration, "net10.0");
            string candidate = Path.Combine(output, appHost);
            if (File.Exists(candidate))
                return (candidate, null);

            string dll = Path.Combine(output, "Server.dll");
            if (File.Exists(dll))
                return ("dotnet", dll);
        }

        throw new FileNotFoundException(
            "Не найден локальный сервер. Для разработки соберите src/Server/Server.csproj; " +
            "в релизном ClientServer-пакете каталог Server уже включён.");
    }

    private static IEnumerable<string> EnumerateSearchRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string initial in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? current = new(initial);
            while (current is not null)
            {
                string full = Path.GetFullPath(current.FullName);
                if (seen.Add(full))
                    yield return full;
                current = current.Parent;
            }
        }
    }
}
