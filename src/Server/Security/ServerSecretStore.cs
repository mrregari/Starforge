using System.Security.Cryptography;

namespace Starforge.Server.Security;

/// <summary>
/// Создаёт и хранит независимые ключи шифрования сервера вне каталога проекта.
/// На Unix ограничивает доступ к каталогу до 0700, а к файлам ключей — до 0600.
/// </summary>
public sealed class ServerSecretStore
{
    public const int KeySizeBytes = 32;

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _keyDirectory;
    private readonly Func<string, string?> _environmentReader;
    private readonly object _sync = new();

    public ServerSecretStore(
        string dataDirectory,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _keyDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "keys");
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
    }

    /// <summary>
    /// Загружает существующий ключ или создаёт новый. Старый env-секрет при первом запуске
    /// переносится в файл без изменения байтов. Если зашифрованные данные уже существуют,
    /// а ключа нет, операция завершается ошибкой вместо создания несовместимого ключа.
    /// </summary>
    public byte[] LoadOrCreateKey(
        string keyFileName,
        string? legacyEnvironmentVariableName,
        string purpose,
        bool encryptedDataExists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (Path.GetFileName(keyFileName) != keyFileName
            || keyFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Ожидается имя файла ключа без каталога.", nameof(keyFileName));

        lock (_sync)
        {
            EnsurePrivateDirectory();
            string keyPath = Path.Combine(_keyDirectory, keyFileName);
            string? legacyEncoded = string.IsNullOrWhiteSpace(legacyEnvironmentVariableName)
                ? null
                : _environmentReader(legacyEnvironmentVariableName);
            byte[]? legacyKey = string.IsNullOrWhiteSpace(legacyEncoded)
                ? null
                : ParseLegacyKey(legacyEncoded, legacyEnvironmentVariableName!);

            if (File.Exists(keyPath))
            {
                byte[] storedKey = ReadKeyFile(keyPath);
                if (legacyKey is not null)
                {
                    bool matches = CryptographicOperations.FixedTimeEquals(storedKey, legacyKey);
                    CryptographicOperations.ZeroMemory(legacyKey);
                    if (!matches)
                    {
                        CryptographicOperations.ZeroMemory(storedKey);
                        throw new InvalidOperationException(
                            $"Сохранённый ключ для «{purpose}» отличается от {legacyEnvironmentVariableName}. " +
                            "Сервер остановлен, чтобы не использовать неверный ключ и не повредить сохранения.");
                    }
                }

                return storedKey;
            }

            if (legacyKey is not null)
            {
                try
                {
                    PersistKeyFile(keyPath, legacyKey);
                    byte[] persistedKey = ReadKeyFile(keyPath);
                    if (!CryptographicOperations.FixedTimeEquals(persistedKey, legacyKey))
                    {
                        CryptographicOperations.ZeroMemory(persistedKey);
                        throw new InvalidOperationException(
                            $"В параллельном процессе для «{purpose}» был сохранён другой ключ. Сервер остановлен.");
                    }

                    Console.WriteLine(
                        $"Старый ключ «{purpose}» перенесён из {legacyEnvironmentVariableName} в локальное хранилище.");
                    return persistedKey;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(legacyKey);
                }
            }

            if (encryptedDataExists)
            {
                throw new InvalidOperationException(
                    $"Найдено зашифрованное содержимое ({purpose}), но файл ключа «{keyFileName}» отсутствует. " +
                    "Новый ключ не создан, чтобы не сделать старые сохранения нечитаемыми. " +
                    "Восстановите прежний ключ или его резервную копию.");
            }

            byte[] generatedKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
            try
            {
                PersistKeyFile(keyPath, generatedKey);
                Console.WriteLine($"Создан новый независимый ключ «{purpose}»: {keyPath}");
                return ReadKeyFile(keyPath);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generatedKey);
            }
        }
    }

    public static bool HasEncryptedFiles(string directory, string searchPattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(searchPattern);
        return Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly).Any();
    }

    private static byte[] ParseLegacyKey(string encoded, string variableName)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                $"Старый ключ {variableName} имеет некорректный формат Base64.", exception);
        }

        if (key.Length != KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException(
                $"Старый ключ {variableName} должен содержать ровно {KeySizeBytes} байта после Base64-декодирования.");
        }

        return key;
    }

    private static byte[] ReadKeyFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length != KeySizeBytes)
            throw new InvalidDataException($"Файл ключа «{path}» должен содержать ровно {KeySizeBytes} байта.");

        RestrictFile(path);
        byte[] key = File.ReadAllBytes(path);
        if (key.Length != KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException($"Файл ключа «{path}» изменился во время чтения.");
        }

        return key;
    }

    private void PersistKeyFile(string path, byte[] key)
    {
        EnsurePrivateDirectory();
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporaryPath, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Другой процесс успел создать ключ. Читающая сторона сравнит его
                // с legacy-значением или использует уже сохранённую версию.
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private void EnsurePrivateDirectory()
    {
        Directory.CreateDirectory(_keyDirectory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(_keyDirectory, PrivateDirectoryMode);
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, PrivateFileMode);
    }
}
