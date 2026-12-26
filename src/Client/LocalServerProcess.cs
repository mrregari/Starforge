using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameShared.Security;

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
        string starforgeDirectory = Path.Combine(GetLocalDataDirectory(), "Starforge");
        // Сохраняем старое расположение SinglePlayer, чтобы не потерять уже созданные snapshots.
        string dataDirectory = GetLocalSaveDirectory();
        Directory.CreateDirectory(dataDirectory);
        RestrictLocalSaveDirectory(dataDirectory);

        // Постоянный PlayerId — только внутренний владелец локального слота.
        // Мигрируем прежний ID только когда на диске действительно есть состояние мира.
        string legacyProfilesDirectory = Path.Combine(starforgeDirectory, "profiles");
        string localPlayerId = LoadOrCreateLocalPlayerId(dataDirectory, legacyProfilesDirectory);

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

    public static string GetLocalSaveDirectory() =>
        Path.Combine(GetLocalDataDirectory(), "Starforge", "SinglePlayer");

    private static void RestrictLocalSaveDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string GetLocalDataDirectory()
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localData))
            return localData;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            throw new InvalidOperationException("Не удалось определить каталог данных пользователя.");
        return Path.Combine(home, ".local", "share");
    }

    private static string LoadOrCreateLocalPlayerId(string dataDirectory, string legacyProfilesDirectory)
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

        bool hasExistingSaveData = HasExistingSaveData(dataDirectory);
        Guid? migratedPlayerId = hasExistingSaveData
            ? TryResolveLegacyPlayerId(dataDirectory, legacyProfilesDirectory)
            : null;
        if (hasExistingSaveData && !migratedPlayerId.HasValue)
        {
            throw new InvalidDataException(
                "В старом локальном сохранении есть данные, но не удалось определить прежнего владельца. Сохранение не изменено. Восстановите резервную копию account/identity registry и старого профиля из предыдущей установки.");
        }

        Guid playerId = migratedPlayerId ?? Guid.NewGuid();
        WriteLocalPlayerId(path, playerId);
        return playerId.ToString("D");
    }

    private static Guid? TryResolveLegacyPlayerId(string dataDirectory, string legacyProfilesDirectory)
    {
        string accountsPath = Path.Combine(dataDirectory, "players", "accounts.json");
        if (File.Exists(accountsPath))
        {
            var info = new FileInfo(accountsPath);
            if (info.Length is <= 0 or > 32 * 1024 * 1024)
                throw new InvalidDataException("Старый файл учётных записей имеет недопустимый размер.");

            byte[] accountBytes = File.ReadAllBytes(accountsPath);
            try
            {
                using JsonDocument document = JsonDocument.Parse(accountBytes);
                if (!document.RootElement.TryGetProperty("accounts", out JsonElement accounts)
                    || accounts.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Старый файл учётных записей имеет неподдерживаемый формат.");

                JsonElement[] entries = accounts.EnumerateArray().ToArray();
                if (entries.Length == 1)
                    return ReadLegacyAccountPlayerId(entries[0]);

                if (entries.Length > 1)
                {
                    string? lastUserName = TryLoadLegacyRememberedUserName(legacyProfilesDirectory);
                    if (string.IsNullOrWhiteSpace(lastUserName))
                    {
                        throw new InvalidDataException(
                            $"В старом локальном сохранении найдено несколько аккаунтов ({entries.Length}), но не удалось прочитать последнюю сохранённую сессию. Сохранения оставлены без изменений; восстановите каталог profiles из резервной копии.");
                    }

                    JsonElement[] matches = entries
                        .Where(entry => entry.ValueKind == JsonValueKind.Object
                            && entry.TryGetProperty("userName", out JsonElement value)
                            && string.Equals(value.GetString(), lastUserName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (matches.Length != 1)
                        throw new InvalidDataException(
                            "Последняя сохранённая сессия не совпадает с аккаунтами старого локального мира. Сохранения оставлены без изменений.");

                    return ReadLegacyAccountPlayerId(matches[0]);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(accountBytes);
            }
        }

        // Старые версии до Starforge-аккаунтов хранили только реестр ECDSA-ключей.
        // Переносим PlayerId по открытому ключу выбранного legacy-профиля, не создавая новый.
        return TryResolveLegacyDevicePlayerId(dataDirectory, legacyProfilesDirectory);
    }

    private static Guid ReadLegacyAccountPlayerId(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("playerId", out JsonElement playerIdElement)
            || !Guid.TryParse(playerIdElement.GetString(), out Guid playerId)
            || playerId == Guid.Empty)
        {
            throw new InvalidDataException("В старом локальном аккаунте отсутствует корректный PlayerId.");
        }

        return playerId;
    }

    private static Guid? TryResolveLegacyDevicePlayerId(
        string dataDirectory,
        string legacyProfilesDirectory)
    {
        string identityRegistryPath = Environment.GetEnvironmentVariable("STARFORGE_PLAYER_REGISTRY_PATH")
            ?? Path.Combine(dataDirectory, "players", "identity-registry.json");
        identityRegistryPath = Path.GetFullPath(identityRegistryPath);
        if (!File.Exists(identityRegistryPath))
            return null;

        string? keyPath = ResolveLegacyDeviceKeyPath(legacyProfilesDirectory);
        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
            return null;

        using ECDsa deviceKey = PlayerKeyPairStore.LoadExisting(keyPath);
        byte[] publicKey = deviceKey.ExportSubjectPublicKeyInfo();
        byte[] registryBytes = [];
        try
        {
            string encodedPublicKey = Convert.ToBase64String(publicKey);
            var info = new FileInfo(identityRegistryPath);
            if (info.Length is <= 0 or > 16 * 1024 * 1024)
                throw new InvalidDataException("Старый реестр ключей устройств имеет недопустимый размер.");

            registryBytes = File.ReadAllBytes(identityRegistryPath);
            using JsonDocument document = JsonDocument.Parse(registryBytes);
            if (!document.RootElement.TryGetProperty("identities", out JsonElement identities)
                || identities.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Старый реестр ключей устройств имеет неподдерживаемый формат.");
            }

            Guid? resolvedPlayerId = null;
            foreach (JsonElement identity in identities.EnumerateArray())
            {
                if (identity.ValueKind != JsonValueKind.Object
                    || !identity.TryGetProperty("publicKey", out JsonElement keyElement)
                    || keyElement.ValueKind != JsonValueKind.String
                    || !string.Equals(keyElement.GetString(), encodedPublicKey, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!identity.TryGetProperty("playerId", out JsonElement idElement)
                    || !Guid.TryParse(idElement.GetString(), out Guid playerId)
                    || playerId == Guid.Empty)
                {
                    throw new InvalidDataException("Старый реестр ключей устройств содержит некорректный PlayerId.");
                }

                if (resolvedPlayerId.HasValue && resolvedPlayerId.Value != playerId)
                    throw new InvalidDataException("Один закрытый ключ привязан к нескольким PlayerId в старом реестре.");

                resolvedPlayerId = playerId;
            }

            return resolvedPlayerId;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (registryBytes.Length > 0)
                CryptographicOperations.ZeroMemory(registryBytes);
        }
    }

    private static string? ResolveLegacyDeviceKeyPath(string legacyProfilesDirectory)
    {
        string manifestPath = Path.Combine(legacyProfilesDirectory, "profiles.json");
        Guid[] profileIds = [];

        if (File.Exists(manifestPath))
        {
            var info = new FileInfo(manifestPath);
            if (info.Length is <= 0 or > 256 * 1024)
                throw new InvalidDataException("Старый манифест профилей имеет недопустимый размер.");

            byte[] manifestBytes = File.ReadAllBytes(manifestPath);
            try
            {
                using JsonDocument document = JsonDocument.Parse(manifestBytes);
                if (!document.RootElement.TryGetProperty("profiles", out JsonElement profiles)
                    || profiles.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException("Старый манифест профилей имеет неподдерживаемый формат.");
                }

                profileIds = profiles.EnumerateArray()
                    .Where(profile => profile.ValueKind == JsonValueKind.Object
                        && profile.TryGetProperty("id", out JsonElement id)
                        && id.ValueKind == JsonValueKind.String
                        && Guid.TryParse(id.GetString(), out Guid parsedId)
                        && parsedId != Guid.Empty)
                    .Select(profile => Guid.Parse(profile.GetProperty("id").GetString()!))
                    .ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(manifestBytes);
            }
        }

        // If several old profiles existed, prefer the unique one whose encrypted remembered
        // session actually launched this local server. A more recent remote login is not enough.
        Guid? selectedProfileId = TryGetUniqueLegacyLocalSessionProfileId(legacyProfilesDirectory);
        if (profileIds.Length == 1)
        {
            selectedProfileId ??= profileIds[0];
        }
        else if (profileIds.Length > 1)
        {
            if (!selectedProfileId.HasValue || !profileIds.Contains(selectedProfileId.Value))
            {
                throw new InvalidDataException(
                    "В старой установке несколько профилей, но нет единственной локальной сессии, чтобы безопасно определить владельца сохранения.");
            }
        }

        if (selectedProfileId.HasValue)
        {
            string profileKeyPath = Path.Combine(
                legacyProfilesDirectory,
                selectedProfileId.Value.ToString("N"),
                "player-key.pk8");
            if (File.Exists(profileKeyPath))
                return profileKeyPath;

            throw new FileNotFoundException(
                "Закрытый ключ выбранного старого профиля отсутствует; миграция не будет создавать новый PlayerId.",
                profileKeyPath);
        }

        string? configuredLegacyKey = Environment.GetEnvironmentVariable(PlayerKeyPairStore.EnvironmentVariableName);
        string legacyKeyPath = string.IsNullOrWhiteSpace(configuredLegacyKey)
            ? Path.Combine(GetLocalDataDirectory(), "Starforge", "player-key.pk8")
            : Path.GetFullPath(configuredLegacyKey);

        return File.Exists(legacyKeyPath) ? legacyKeyPath : null;
    }

    private static Guid? TryGetUniqueLegacyLocalSessionProfileId(string legacyProfilesDirectory)
    {
        if (!Directory.Exists(legacyProfilesDirectory))
            return null;

        string[] profileDirectories = Directory.GetDirectories(legacyProfilesDirectory);
        if (profileDirectories.Length > 64)
            throw new InvalidDataException("Старый каталог локальных профилей превышает допустимое число записей.");

        var localProfileIds = new List<Guid>();
        foreach (string profileDirectory in profileDirectories)
        {
            string directoryName = Path.GetFileName(profileDirectory);
            if (!Guid.TryParseExact(directoryName, "N", out Guid profileId) || profileId == Guid.Empty)
                continue;

            if (TryDecryptLegacyLocalRememberedUserName(profileId, profileDirectory) is not null)
                localProfileIds.Add(profileId);
        }

        if (localProfileIds.Count > 1)
        {
            throw new InvalidDataException(
                "Найдено несколько старых локальных сессий на разных профилях. Невозможно безопасно выбрать единственный ключ владельца сохранения.");
        }

        return localProfileIds.Count == 1 ? localProfileIds[0] : null;
    }

    private static string? TryLoadLegacyRememberedUserName(string legacyProfilesDirectory)
    {
        if (!Directory.Exists(legacyProfilesDirectory))
            return null;

        string[] profileDirectories = Directory.GetDirectories(legacyProfilesDirectory);
        if (profileDirectories.Length > 64)
            throw new InvalidDataException("Старый каталог локальных профилей превышает допустимое число записей.");

        var localAccountNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string profileDirectory in profileDirectories)
        {
            string directoryName = Path.GetFileName(profileDirectory);
            if (!Guid.TryParseExact(directoryName, "N", out Guid profileId) || profileId == Guid.Empty)
                continue;

            string? userName = TryDecryptLegacyLocalRememberedUserName(profileId, profileDirectory);
            if (!string.IsNullOrWhiteSpace(userName))
                localAccountNames.Add(userName);
        }

        if (localAccountNames.Count > 1)
        {
            throw new InvalidDataException(
                "Найдено несколько прежних локальных игровых сессий с разными аккаунтами. Невозможно безопасно выбрать владельца одного локального сохранения.");
        }

        return localAccountNames.SingleOrDefault();
    }

    private static string? TryDecryptLegacyLocalRememberedUserName(Guid profileId, string profileDirectory)
    {
        string keyPath = Path.Combine(profileDirectory, "player-key.pk8");
        string rememberedPath = Path.Combine(profileDirectory, "remembered-login.json");
        if (!File.Exists(keyPath) || !File.Exists(rememberedPath))
            return null;

        var info = new FileInfo(rememberedPath);
        if (info.Length is <= 0 or > 16 * 1024)
            return null;

        byte[] envelopeBytes = File.ReadAllBytes(rememberedPath);
        byte[]? keyBytes = null;
        byte[]? privateKey = null;
        byte[]? context = null;
        byte[]? plaintext = null;
        LegacyRememberedEnvelope? envelope = null;
        try
        {
            envelope = JsonSerializer.Deserialize<LegacyRememberedEnvelope>(
                envelopeBytes, JsonOptions) ?? throw new InvalidDataException("Старая сохранённая сессия пуста.");

            if (envelope.Version != 1
                || envelope.Nonce is null || envelope.Nonce.Length != 12
                || envelope.Tag is null || envelope.Tag.Length != 16
                || envelope.Ciphertext is null || envelope.Ciphertext.Length is <= 0 or > 16 * 1024)
                return null;

            using ECDsa deviceKey = PlayerKeyPairStore.LoadExisting(keyPath);
            privateKey = deviceKey.ExportPkcs8PrivateKey();
            context = Encoding.UTF8.GetBytes("Starforge.RememberedLogin.v1\n" + profileId.ToString("D"));
            keyBytes = HMACSHA256.HashData(privateKey, context);
            plaintext = new byte[envelope.Ciphertext.Length];

            using (var aes = new AesGcm(keyBytes, 16))
                aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, context);

            using JsonDocument rememberedDocument = JsonDocument.Parse(plaintext);
            JsonElement root = rememberedDocument.RootElement;
            if (!root.TryGetProperty("startLocalServer", out JsonElement localServerElement)
                || localServerElement.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("host", out JsonElement hostElement)
                || hostElement.ValueKind != JsonValueKind.String
                || !IsLoopbackHost(hostElement.GetString())
                || !root.TryGetProperty("port", out JsonElement portElement)
                || !portElement.TryGetInt32(out int port)
                || port != 7777
                || !root.TryGetProperty("userName", out JsonElement userNameElement)
                || userNameElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? userName = userNameElement.GetString()?.Trim();
            return userName is { Length: >= 3 and <= 24 } && !userName.Any(char.IsControl)
                ? userName
                : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException
                or CryptographicException or FormatException or ArgumentException or InvalidDataException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelopeBytes);
            if (privateKey is not null)
                CryptographicOperations.ZeroMemory(privateKey);
            if (context is not null)
                CryptographicOperations.ZeroMemory(context);
            if (keyBytes is not null)
                CryptographicOperations.ZeroMemory(keyBytes);
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
            if (envelope?.Nonce is not null)
                CryptographicOperations.ZeroMemory(envelope.Nonce);
            if (envelope?.Ciphertext is not null)
                CryptographicOperations.ZeroMemory(envelope.Ciphertext);
            if (envelope?.Tag is not null)
                CryptographicOperations.ZeroMemory(envelope.Tag);
        }
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        return string.Equals(host.Trim(), "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim(), out IPAddress? address) && IPAddress.IsLoopback(address));
    }

    private static bool HasExistingSaveData(string dataDirectory)
    {
        string[] saveDirectories =
        [
            Path.Combine(dataDirectory, "sectors"),
            Path.Combine(dataDirectory, "builders")
        ];

        return saveDirectories.Any(directory =>
            Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any());
    }

    private static void WriteLocalPlayerId(string path, Guid playerId)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог локального сохранения.");
        Directory.CreateDirectory(directory);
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
                writer.Write(playerId.ToString("D"));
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
                if (winnerId != playerId)
                    throw new InvalidOperationException("Параллельный запуск создал другой PlayerId локального сохранения.");
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8
    };

    private sealed record LegacyRememberedEnvelope(
        int Version,
        byte[] Nonce,
        byte[] Ciphertext,
        byte[] Tag);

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
