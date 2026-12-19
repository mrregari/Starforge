using System.Security.Cryptography;

namespace GameShared.Security;

/// <summary>
/// Локальное хранилище постоянного ключа игрока. Закрытый ключ не покидает клиент.
/// На Unix файл и каталог ограничиваются правами текущего пользователя; на Windows
/// используется каталог профиля пользователя и его стандартные ACL.
/// </summary>
public static class PlayerKeyPairStore
{
    private const int MaximumKeyFileBytes = 4096;
    public const string EnvironmentVariableName = "STARFORGE_PLAYER_KEY_PATH";

    public static ECDsa LoadOrCreate(string? path = null)
    {
        path ??= Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(path))
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            path = Path.Combine(root, "Starforge", "player-key.pk8");
        }

        path = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог ключа игрока.");
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        if (File.Exists(path))
            return Load(path);

        using ECDsa generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] privateKey = generated.ExportPkcs8PrivateKey();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(privateKey);
                stream.Flush(flushToDisk: true);
            }

            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        return Load(path);
    }

    /// <summary>Загружает существующий профильный ключ и никогда не создаёт замену при его потере.</summary>
    public static ECDsa LoadExisting(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Закрытый ключ профиля отсутствует.", fullPath);
        return Load(fullPath);
    }

    private static ECDsa Load(string path)
    {
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaximumKeyFileBytes)
            throw new InvalidDataException("Файл ключа игрока имеет недопустимый размер.");

        byte[] encoded = File.ReadAllBytes(path);
        try
        {
            ECDsa key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(encoded, out int bytesRead);
                if (bytesRead != encoded.Length || key.KeySize != 256
                    || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                    throw new CryptographicException("Ожидается закрытый ключ ECDSA P-256 в формате PKCS#8.");

                RestrictFile(path);
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
