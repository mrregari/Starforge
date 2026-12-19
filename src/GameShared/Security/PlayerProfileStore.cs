using System.Security.Cryptography;
using System.Text.Json;

namespace GameShared.Security;

/// <summary>Локальный профиль запуска Starforge с отдельной криптографической личностью.</summary>
public sealed record PlayerProfile(Guid Id, string Name, DateTimeOffset CreatedAtUtc);

/// <summary>
/// Хранит несколько независимых идентичностей на одном устройстве.
/// Закрытые ключи остаются локальными; сервер получает только открытый ключ.
/// </summary>
public sealed class PlayerProfileStore
{
    private const int FileVersion = 1;
    private const int MaximumProfiles = 64;
    private const int MaximumManifestBytes = 256 * 1024;

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 8
    };

    private readonly object _sync = new();
    private readonly string _rootDirectory;
    private readonly string _manifestPath;
    private readonly string _legacyKeyPath;
    private List<PlayerProfile> _profiles;

    public PlayerProfileStore(string? rootDirectory = null, string? legacyKeyPath = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory ?? GetDefaultRootDirectory());
        _manifestPath = Path.Combine(_rootDirectory, "profiles.json");
        _legacyKeyPath = Path.GetFullPath(legacyKeyPath ?? GetLegacyKeyPath());

        Directory.CreateDirectory(_rootDirectory);
        RestrictDirectory(_rootDirectory);
        _profiles = LoadOrMigrate();
    }

    public IReadOnlyList<PlayerProfile> GetProfiles()
    {
        lock (_sync)
            return _profiles.ToArray();
    }

    /// <summary>Возвращает существующий профиль либо создаёт первый профиль устройства.</summary>
    public PlayerProfile GetOrCreatePrimaryProfile()
    {
        lock (_sync)
        {
            if (_profiles.Count > 0)
                return _profiles[0];
        }

        return CreateProfile("Основной профиль");
    }

    public PlayerProfile CreateProfile(string name)
    {
        string normalizedName = ValidateName(name);
        lock (_sync)
        {
            if (_profiles.Count >= MaximumProfiles)
                throw new InvalidOperationException($"На устройстве разрешено не более {MaximumProfiles} профилей.");

            if (_profiles.Any(profile => string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Профиль с таким именем уже существует.");

            Guid id = Guid.NewGuid();
            string profileDirectory = GetProfileDirectory(id);
            string keyPath = Path.Combine(profileDirectory, "player-key.pk8");
            Directory.CreateDirectory(profileDirectory);
            RestrictDirectory(profileDirectory);

            try
            {
                // Каждый профиль получает собственную P-256 пару ключей.
                using (ECDsa key = PlayerKeyPairStore.LoadOrCreate(keyPath))
                {
                }

                var profile = new PlayerProfile(id, normalizedName, DateTimeOffset.UtcNow);
                _profiles.Add(profile);
                Save();
                return profile;
            }
            catch
            {
                _profiles.RemoveAll(existing => existing.Id == id);
                if (Directory.Exists(profileDirectory))
                    Directory.Delete(profileDirectory, recursive: true);
                throw;
            }
        }
    }

    public PlayerProfile RenameProfile(Guid profileId, string name)
    {
        string normalizedName = ValidateName(name);
        lock (_sync)
        {
            int index = _profiles.FindIndex(profile => profile.Id == profileId);
            if (index < 0)
                throw new KeyNotFoundException("Профиль не найден.");

            if (_profiles.Any(profile => profile.Id != profileId
                && string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Профиль с таким именем уже существует.");

            PlayerProfile renamed = _profiles[index] with { Name = normalizedName };
            _profiles[index] = renamed;
            Save();
            return renamed;
        }
    }

    public void DeleteProfile(Guid profileId)
    {
        lock (_sync)
        {
            int index = _profiles.FindIndex(profile => profile.Id == profileId);
            if (index < 0)
                throw new KeyNotFoundException("Профиль не найден.");

            PlayerProfile removed = _profiles[index];
            _profiles.RemoveAt(index);
            try
            {
                Save();
            }
            catch
            {
                _profiles.Insert(index, removed);
                throw;
            }

            string directory = GetProfileDirectory(profileId);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Возвращает путь только для существующего профиля. Отсутствующий ключ не генерируется:
    /// потеря ключа не должна незаметно создавать другую личность и новый PlayerId.
    /// </summary>
    public string GetPrivateKeyPath(Guid profileId)
    {
        lock (_sync)
        {
            if (!_profiles.Any(profile => profile.Id == profileId))
                throw new KeyNotFoundException("Профиль не найден.");

            string path = Path.Combine(GetProfileDirectory(profileId), "player-key.pk8");
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    "Закрытый ключ профиля отсутствует. Автоматическое создание нового ключа запрещено.",
                    path);

            return path;
        }
    }

    private List<PlayerProfile> LoadOrMigrate()
    {
        if (!File.Exists(_manifestPath))
        {
            var migrated = new List<PlayerProfile>();

            // Переносим старую единственную личность в основной профиль, не создавая новый PlayerId.
            if (File.Exists(_legacyKeyPath))
            {
                using (ECDsa existingKey = PlayerKeyPairStore.LoadOrCreate(_legacyKeyPath))
                {
                }

                Guid id = Guid.NewGuid();
                string directory = GetProfileDirectory(id);
                Directory.CreateDirectory(directory);
                RestrictDirectory(directory);

                string destination = Path.Combine(directory, "player-key.pk8");
                File.Move(_legacyKeyPath, destination);
                RestrictFile(destination);
                migrated.Add(new PlayerProfile(id, "Основной профиль", DateTimeOffset.UtcNow));
            }

            _profiles = migrated;
            Save();
            return migrated;
        }

        var info = new FileInfo(_manifestPath);
        if (info.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException("Файл профилей имеет недопустимый размер.");

        RestrictFile(_manifestPath);
        byte[] bytes = File.ReadAllBytes(_manifestPath);
        try
        {
            ProfileManifest manifest = JsonSerializer.Deserialize<ProfileManifest>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Файл профилей пуст.");

            if (manifest.Version != FileVersion || manifest.Profiles is null
                || manifest.Profiles.Length > MaximumProfiles)
                throw new InvalidDataException("Версия или число профилей недопустимы.");

            var result = new List<PlayerProfile>(manifest.Profiles.Length);
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PlayerProfile profile in manifest.Profiles)
            {
                string name = ValidateName(profile.Name);
                if (profile.Id == Guid.Empty || !ids.Add(profile.Id) || !names.Add(name))
                    throw new InvalidDataException("Файл профилей содержит повторную или некорректную запись.");

                string keyPath = Path.Combine(GetProfileDirectory(profile.Id), "player-key.pk8");
                if (!File.Exists(keyPath))
                    throw new InvalidDataException(
                        $"Профиль «{name}» не имеет закрытого ключа. Восстановите резервную копию; новый ключ автоматически не создаётся.");

                result.Add(profile with { Name = name });
            }

            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Файл профилей содержит некорректный JSON.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(_rootDirectory);
        RestrictDirectory(_rootDirectory);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new ProfileManifest(FileVersion, _profiles.ToArray()),
            JsonOptions);
        string temporaryPath = _manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                options.UnixCreateMode = PrivateFileMode;

            using (var stream = new FileStream(temporaryPath, options))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _manifestPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private string GetProfileDirectory(Guid profileId) =>
        Path.Combine(_rootDirectory, profileId.ToString("N"));

    private static string ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string normalized = name.Trim();
        if (normalized.Length is < 2 or > 32 || normalized.Any(char.IsControl))
            throw new ArgumentException("Имя профиля должно содержать от 2 до 32 символов без управляющих символов.", nameof(name));
        return normalized;
    }

    private static string GetDefaultRootDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
                throw new InvalidOperationException("Не удалось определить каталог данных пользователя.");
            local = Path.Combine(profile, ".local", "share");
        }

        return Path.Combine(local, "Starforge", "profiles");
    }

    private static string GetLegacyKeyPath()
    {
        string? configured = Environment.GetEnvironmentVariable(PlayerKeyPairStore.EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
                throw new InvalidOperationException("Не удалось определить каталог данных пользователя.");
            local = Path.Combine(profile, ".local", "share");
        }

        return Path.Combine(local, "Starforge", "player-key.pk8");
    }

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, PrivateDirectoryMode);
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, PrivateFileMode);
    }

    private sealed record ProfileManifest(int Version, PlayerProfile[] Profiles);
}
