using System.Diagnostics;

namespace Starforge.Client;

/// <summary>Локальный dedicated server, управляемый клиентом одиночной игры.</summary>
public sealed class LocalServerProcess : IDisposable
{
    private readonly Process _process;
    private int _disposed;

    private LocalServerProcess(Process process) => _process = process;
    public bool HasExited => _process.HasExited;

    public static LocalServerProcess Start(string serverPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverPassword);
        string executableName = OperatingSystem.IsWindows() ? "Server.exe" : "Server";
        string directory = FindServerDirectory(executableName);
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                throw new InvalidOperationException("Не удалось определить каталог данных пользователя.");
            localData = Path.Combine(home, ".local", "share");
        }

        string dataDirectory = Path.Combine(localData, "Starforge", "SinglePlayer");
        Directory.CreateDirectory(dataDirectory);
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(directory, executableName),
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        info.Environment["STARFORGE_SERVER_ACCESS_PASSWORD"] = serverPassword;
        info.Environment["STARFORGE_DATA_DIR"] = dataDirectory;
        info.Environment["STARFORGE_BIND_ADDRESS"] = "127.0.0.1";
        info.Environment["STARFORGE_ALLOW_LOCAL_ARENA_TOGGLE"] = "1";
        info.Environment["STARFORGE_PARENT_CONTROL"] = "1";

        Process process = Process.Start(info)
            ?? throw new InvalidOperationException("Не удалось запустить локальный сервер.");
        return new LocalServerProcess(process);
    }

    private static string FindServerDirectory(string executableName)
    {
        string root = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(root, "Server"),
            Path.Combine(root, "server"),
            root,
            Path.GetFullPath(Path.Combine(root, "../../../../Server/bin/Release/net10.0")),
            Path.GetFullPath(Path.Combine(root, "../../../../Server/bin/Debug/net10.0"))
        ];
        foreach (string candidate in candidates)
            if (File.Exists(Path.Combine(candidate, executableName)))
                return candidate;

        throw new FileNotFoundException(
            $"Не найдена сборка сервера ({executableName}). Для одиночной игры используйте пакет Starforge-Game.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    _process.StandardInput.WriteLine("shutdown");
                    _process.StandardInput.Flush();
                    if (!_process.WaitForExit(8000))
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(5000);
                    }
                }
                catch (InvalidOperationException)
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                }
                catch (IOException)
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception exception)
        {
            Console.Error.WriteLine($"Не удалось остановить локальный сервер: {exception.Message}");
        }
        finally
        {
            _process.Dispose();
        }
    }
}


/// <summary>Владелец локального сервера: гарантирует остановку при любом выходе из клиентского Run.</summary>
public sealed class LocalServerProcessOwner : IDisposable
{
    private LocalServerProcess? _process;

    public LocalServerProcess? Current => Volatile.Read(ref _process);

    public LocalServerProcess Start(string serverPassword)
    {
        Stop();
        LocalServerProcess process = LocalServerProcess.Start(serverPassword);
        Volatile.Write(ref _process, process);
        return process;
    }

    public void Stop() => Interlocked.Exchange(ref _process, null)?.Dispose();

    public void Dispose() => Stop();
}
