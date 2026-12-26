using System.Diagnostics;
using System.Net;

namespace Starforge.Client;

/// <summary>Локальный dedicated server для одиночного сохранения без сетевой авторизации.</summary>
public sealed class LocalServerProcess : IDisposable
{
    private readonly Process _process;
    private int _disposed;

    private LocalServerProcess(Process process) => _process = process;
    public bool HasExited => _process.HasExited;

    public static LocalServerProcess Start()
    {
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

        // Каждый слот сохранения хранит свой постоянный локальный PlayerId.
        // Он нужен только внутренним системам сохранения и никогда не считается онлайн-авторизацией.
        string dataDirectory = Path.Combine(localData, "Starforge", "Saves", "Main");
        Directory.CreateDirectory(dataDirectory);
        string localPlayerId = LoadOrCreateLocalPlayerId(dataDirectory);

        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(directory, executableName),
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        // Не позволяем настройкам родительского процесса включить парольный/публичный серверный режим.
        info.Environment.Remove("STARFORGE_SERVER_ACCESS_PASSWORD");
        info.Environment.Remove("STARFORGE_ACME_DOMAIN");
        info.Environment.Remove("STARFORGE_ACME_EMAIL");
        info.Environment.Remove("STARFORGE_ACME_STAGING");
        info.Environment.Remove("STARFORGE_ACME_WEBROOT");
        info.Environment.Remove("STARFORGE_TLS_CERT_PATH");
        info.Environment.Remove("STARFORGE_TLS_CERT_PASSWORD");
        info.Environment["STARFORGE_DATA_DIR"] = dataDirectory;
        info.Environment["STARFORGE_BIND_ADDRESS"] = IPAddress.Loopback.ToString();
        info.Environment["STARFORGE_LOCAL_OFFLINE"] = "1";
        info.Environment["STARFORGE_LOCAL_PLAYER_ID"] = localPlayerId;
        info.Environment["STARFORGE_ALLOW_LOCAL_ARENA_TOGGLE"] = "1";
        info.Environment["STARFORGE_PARENT_CONTROL"] = "1";

        Process process = Process.Start(info)
            ?? throw new InvalidOperationException("Не удалось запустить локальный сервер.");
        return new LocalServerProcess(process);
    }

    private static string LoadOrCreateLocalPlayerId(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "local-player-id");
        if (File.Exists(path))
        {
            string stored = File.ReadAllText(path).Trim();
            if (Guid.TryParseExact(stored, "D", out Guid existing) && existing != Guid.Empty)
                return existing.ToString("D");

            throw new InvalidDataException(
                "Файл идентификатора локального сохранения повреждён. Он не будет автоматически заменён, чтобы не потерять привязку сохранённых кораблей.");
        }

        Guid created = Guid.NewGuid();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
                UnixCreateMode = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : null
            }))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(created.ToString("D"));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                string winner = File.ReadAllText(path).Trim();
                if (!Guid.TryParseExact(winner, "D", out Guid winnerId) || winnerId == Guid.Empty)
                    throw new InvalidDataException("Файл идентификатора локального сохранения повреждён.");
                return winnerId.ToString("D");
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        return created.ToString("D");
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

    public LocalServerProcess Start()
    {
        Stop();
        LocalServerProcess process = LocalServerProcess.Start();
        Volatile.Write(ref _process, process);
        return process;
    }

    public void Stop() => Interlocked.Exchange(ref _process, null)?.Dispose();

    public void Dispose() => Stop();
}
