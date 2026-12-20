using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starforge.Server.Security;

/// <summary>Публичные данные учётной записи, не содержащие пароль или его производные.</summary>
public sealed record PlayerAccount(Guid PlayerId, string UserName);

/// <summary>
/// Серверный реестр игровых аккаунтов. Пароли не сохраняются: хранится только случайная соль
/// и PBKDF2-HMAC-SHA256 verifier. Учётная запись может иметь несколько ECDSA-ключей устройств.
/// </summary>
public sealed class PlayerAccountRegistry
{
    private const int FileVersion = 1;
    private const int MaximumAccounts = 100_000;
    private const int MaximumFileBytes = 32 * 1024 * 1024;
    private const int SaltLength = 16;
    private const int HashLength = 32;
    private const int PasswordIterations = 600_000;

    private static readonly byte[] DummySalt = Encoding.ASCII.GetBytes("Starforge-dummy-password-salt-v1");
    private static readonly byte[] DummyPassword = Encoding.ASCII.GetBytes("not-a-real-password");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 8
    };

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly object _sync = new();
    private readonly string _registryPath;
    private readonly Dictionary<string, AccountEntry> _accounts = new(StringComparer.Ordinal);

    public PlayerAccountRegistry(string registryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryPath);
        _registryPath = Path.GetFullPath(registryPath);
        Load();
    }

    /// <summary>Проверяет наличие имени для тестов, не раскрывая парольные verifier.</summary>
    public bool ContainsUserName(string userName)
    {
        if (!TryNormalizeUserName(userName, out string normalized))
            return false;
        lock (_sync)
            return _accounts.ContainsKey(normalized);
    }

    /// <summary>
    /// Создаёт аккаунт. Если ключ устройства уже был зарегистрирован старой версией,
    /// вызывающая сторона передаёт прежний PlayerId, сохраняя корабли и Builder-комнату.
    /// </summary>
    /// <summary>
    /// Регистрирует аккаунт после успешного вызова playerIdFactory. Фабрика вызывается
    /// только внутри блокировки и после проверки уникальности имени, чтобы не создавать
    /// связи с PlayerId для запросов без доказанного права регистрации.
    /// </summary>
    public PlayerAccount Register(string userName, string password, Guid playerId) =>
        Register(userName, password, () => playerId);

    /// <summary>Регистрирует аккаунт, получая PlayerId только после проверки уникальности имени.</summary>
    public PlayerAccount Register(string userName, string password, Func<Guid> playerIdFactory)
    {
        ArgumentNullException.ThrowIfNull(playerIdFactory);
        string normalized = NormalizeUserName(userName);

        byte[] passwordBytes = EncodeNewPassword(password);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] passwordHash = DerivePasswordHash(passwordBytes, salt);
        try
        {
            lock (_sync)
            {
                if (_accounts.ContainsKey(normalized))
                    throw new InvalidOperationException("Учётная запись с таким именем уже существует. Выберите обычный вход.");
                if (_accounts.Count >= MaximumAccounts)
                    throw new InvalidOperationException("На сервере достигнут лимит учётных записей.");

                // Вызов проверяет ECDSA challenge и только после успеха возвращает PlayerId.
                Guid playerId = playerIdFactory();
                if (playerId == Guid.Empty)
                    throw new ArgumentOutOfRangeException(nameof(playerId), "PlayerId не может быть пустым.");
                if (_accounts.Values.Any(account => account.PlayerId == playerId))
                    throw new InvalidOperationException("Эта игровая личность уже связана с другой учётной записью.");

                var entry = new AccountEntry(
                    playerId, userName.Trim(), normalized,
                    Convert.ToBase64String(salt), Convert.ToBase64String(passwordHash),
                    PasswordIterations, DateTimeOffset.UtcNow);

                PersistWith(entry);
                _accounts.Add(normalized, entry);
                return new PlayerAccount(playerId, entry.UserName);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(passwordHash);
        }
    }

    /// <summary>Проверяет пароль; для неизвестного имени также выполняется PBKDF2.</summary>
    public PlayerAccount? Authenticate(string userName, string password)
    {
        bool validName = TryNormalizeUserName(userName, out string normalized);
        byte[] passwordBytes = EncodeLoginPassword(password);
        AccountEntry? entry = null;
        lock (_sync)
        {
            if (validName)
                _accounts.TryGetValue(normalized, out entry);
        }

        try
        {
            if (entry is null)
            {
                byte[] dummyHash = DerivePasswordHash(passwordBytes, DummySalt);
                CryptographicOperations.ZeroMemory(dummyHash);
                return null;
            }

            byte[] salt = Convert.FromBase64String(entry.PasswordSalt);
            byte[] expected = Convert.FromBase64String(entry.PasswordHash);
            byte[] actual = DerivePasswordHash(passwordBytes, salt);
            try
            {
                return CryptographicOperations.FixedTimeEquals(actual, expected)
                    ? new PlayerAccount(entry.PlayerId, entry.UserName)
                    : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(salt);
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(actual);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static string NormalizeUserName(string userName)
    {
        if (!TryNormalizeUserName(userName, out string normalized))
            throw new ArgumentException(
                "Имя аккаунта должно содержать 3–24 символа: латинские буквы, цифры, точку, дефис или подчёркивание.",
                nameof(userName));
        return normalized;
    }

    private static bool TryNormalizeUserName(string? userName, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(userName))
            return false;

        string value = userName.Trim();
        if (value.Length is < 3 or > 24
            || !IsAsciiAlphaNumeric(value[0])
            || !IsAsciiAlphaNumeric(value[^1]))
            return false;

        foreach (char character in value)
        {
            if (!IsAsciiAlphaNumeric(character) && character is not ('_' or '-' or '.'))
                return false;
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9';

    private static byte[] EncodeNewPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length is < 10 or > 128)
            throw new ArgumentException("Пароль должен содержать от 10 до 128 символов.", nameof(password));

        byte[] bytes = Encoding.UTF8.GetBytes(password);
        if (bytes.Length > 256)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentException("Пароль слишком длинный в UTF-8.", nameof(password));
        }

        return bytes;
    }

    private static byte[] EncodeLoginPassword(string? password)
    {
        if (password is null)
            return DummyPassword.ToArray();

        byte[] bytes = Encoding.UTF8.GetBytes(password);
        if (bytes.Length > 256)
        {
            CryptographicOperations.ZeroMemory(bytes);
            return DummyPassword.ToArray();
        }

        return bytes;
    }

    private static byte[] DerivePasswordHash(byte[] password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            password, salt, PasswordIterations, HashAlgorithmName.SHA256, HashLength);

    private void Load()
    {
        if (!File.Exists(_registryPath))
            return;

        var info = new FileInfo(_registryPath);
        if (info.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("Файл учётных записей имеет недопустимый размер.");

        RestrictFile(_registryPath);
        byte[] bytes = File.ReadAllBytes(_registryPath);
        try
        {
            AccountDocument document = JsonSerializer.Deserialize<AccountDocument>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Файл учётных записей пуст.");
            if (document.Version != FileVersion
                || document.Accounts is null
                || document.Accounts.Count > MaximumAccounts)
                throw new InvalidDataException("Версия или размер файла учётных записей недопустимы.");

            var playerIds = new HashSet<Guid>();
            foreach (AccountEntry entry in document.Accounts)
            {
                if (entry.PlayerId == Guid.Empty
                    || !TryNormalizeUserName(entry.UserName, out string normalized)
                    || normalized != entry.NormalizedUserName
                    || entry.Iterations != PasswordIterations
                    || !playerIds.Add(entry.PlayerId)
                    || _accounts.ContainsKey(normalized))
                    throw new InvalidDataException("В файле найдена повторная или некорректная запись аккаунта.");

                byte[] salt;
                byte[] hash;
                try
                {
                    salt = Convert.FromBase64String(entry.PasswordSalt);
                    hash = Convert.FromBase64String(entry.PasswordHash);
                }
                catch (FormatException exception)
                {
                    throw new InvalidDataException("Verifier пароля в файле аккаунтов повреждён.", exception);
                }

                bool valid = salt.Length == SaltLength && hash.Length == HashLength;
                CryptographicOperations.ZeroMemory(salt);
                CryptographicOperations.ZeroMemory(hash);
                if (!valid)
                    throw new InvalidDataException("Соль или verifier пароля имеют недопустимую длину.");

                _accounts.Add(normalized, entry);
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Файл учётных записей содержит некорректный JSON.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void PersistWith(AccountEntry newEntry)
    {
        string? directory = Path.GetDirectoryName(_registryPath);
        if (string.IsNullOrEmpty(directory))
            throw new InvalidOperationException("Не удалось определить каталог учётных записей.");

        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        var document = new AccountDocument(
            FileVersion,
            _accounts.Values.Append(newEntry)
                .OrderBy(entry => entry.NormalizedUserName, StringComparer.Ordinal)
                .ToList());
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        string temporary = _registryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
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

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _registryPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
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

    private sealed record AccountEntry(
        Guid PlayerId, string UserName, string NormalizedUserName,
        string PasswordSalt, string PasswordHash, int Iterations, DateTimeOffset CreatedAtUtc);

    private sealed record AccountDocument(int Version, List<AccountEntry>? Accounts);
}
