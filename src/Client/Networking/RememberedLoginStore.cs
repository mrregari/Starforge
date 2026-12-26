using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameShared.Security;

namespace Starforge.Client;

/// <summary>Device-local credentials used to restore a previously successful login.</summary>
public sealed record RememberedLogin(
    string Host,
    int Port,
    string UserName,
    string AccountPassword,
    string ServerAccessPassword,
    bool StartLocalServer);

/// <summary>
/// Stores remembered credentials as an authenticated AES-GCM envelope under the selected
/// local player profile. The encryption key is derived from that profile's existing device key.
/// This protects against plaintext disclosure, but not compromise of the same OS user/profile.
/// </summary>
public sealed class RememberedLoginStore
{
    private const int FileVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int MaximumFileBytes = 16 * 1024;
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8
    };

    private readonly PlayerProfileStore _profiles;

    public RememberedLoginStore(PlayerProfileStore profiles) =>
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));

    public void Save(Guid profileId, RememberedLogin login)
    {
        ArgumentNullException.ThrowIfNull(login);
        Validate(login);

        string path = GetPath(profileId);
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог локального профиля.");
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        byte[] key = DeriveKey(profileId);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(login, JsonOptions);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagLength];
        byte[] associatedData = CreateAssociatedData(profileId);
        byte[]? envelopeBytes = null;
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var aes = new AesGcm(key, TagLength))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

            var envelope = new EncryptedEnvelope(
                FileVersion, nonce, ciphertext, tag);
            envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
            if (envelopeBytes.Length > MaximumFileBytes)
                throw new InvalidDataException("Сохранённая сессия превышает допустимый размер.");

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
                stream.Write(envelopeBytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
            RestrictFile(path);
            SaveLastUsedProfileId(profileId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(associatedData);
            if (envelopeBytes is not null)
                CryptographicOperations.ZeroMemory(envelopeBytes);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public RememberedLogin? Load(Guid profileId)
    {
        string path;
        try
        {
            path = GetPath(profileId);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        if (!File.Exists(path))
            return null;

        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaximumFileBytes)
                throw new InvalidDataException("Файл сохранённой сессии имеет недопустимый размер.");

            byte[] envelopeBytes = File.ReadAllBytes(path);
            byte[] key = DeriveKey(profileId);
            byte[]? plaintext = null;
            byte[] associatedData = CreateAssociatedData(profileId);
            try
            {
                EncryptedEnvelope envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(
                    envelopeBytes, JsonOptions)
                    ?? throw new InvalidDataException("Файл сохранённой сессии пуст.");

                if (envelope.Version != FileVersion
                    || envelope.Nonce is null || envelope.Nonce.Length != NonceLength
                    || envelope.Tag is null || envelope.Tag.Length != TagLength
                    || envelope.Ciphertext is null
                    || envelope.Ciphertext.Length is <= 0 or > MaximumFileBytes)
                    throw new InvalidDataException("Файл сохранённой сессии имеет неподдерживаемый формат.");

                plaintext = new byte[envelope.Ciphertext.Length];
                using (var aes = new AesGcm(key, TagLength))
                    aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, associatedData);

                RememberedLogin login = JsonSerializer.Deserialize<RememberedLogin>(
                    plaintext, JsonOptions)
                    ?? throw new InvalidDataException("Содержимое сохранённой сессии пусто.");
                Validate(login);
                RestrictFile(path);
                return login;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(envelopeBytes);
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(associatedData);
                if (plaintext is not null)
                    CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or CryptographicException
                or FormatException
                or ArgumentException)
        {
            TryDelete(path);
            try
            {
                string markerPath = GetLastUsedProfilePath(profileId);
                if (Guid.TryParseExact(File.ReadAllText(markerPath).Trim(), "N", out Guid lastProfileId)
                    && lastProfileId == profileId)
                    TryDelete(markerPath);
            }
            catch (Exception markerException) when (
                markerException is IOException or UnauthorizedAccessException)
            {
                // The invalid encrypted entry has already been removed.
            }
            return null;
        }
    }

    public void Clear(Guid profileId)
    {
        TryDelete(GetPath(profileId));
        string markerPath = GetLastUsedProfilePath(profileId);
        try
        {
            if (Guid.TryParseExact(File.ReadAllText(markerPath).Trim(), "N", out Guid lastProfileId)
                && lastProfileId == profileId)
            {
                TryDelete(markerPath);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Removing the encrypted login remains successful even if the profile marker is unavailable.
        }
    }

    /// <summary>Returns the profile used for the last successful remembered login, if it still exists.</summary>
    public Guid? GetLastUsedProfileId()
    {
        IReadOnlyList<PlayerProfile> profiles = _profiles.GetProfiles();
        if (profiles.Count == 0)
            return null;

        string? markerPath = null;
        foreach (PlayerProfile profile in profiles)
        {
            try
            {
                markerPath = GetLastUsedProfilePath(profile.Id);
                break;
            }
            catch (FileNotFoundException)
            {
                // A missing key on one profile must not prevent another profile from restoring.
            }
        }

        if (markerPath is null || !File.Exists(markerPath))
            return null;

        try
        {
            if (Guid.TryParseExact(File.ReadAllText(markerPath).Trim(), "N", out Guid profileId)
                && profiles.Any(profile => profile.Id == profileId))
                return profileId;

            TryDelete(markerPath);
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SaveLastUsedProfileId(Guid profileId)
    {
        string path = GetLastUsedProfilePath(profileId);
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог профилей.");
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] data = Encoding.ASCII.GetBytes(profileId.ToString("N"));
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
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
            RestrictFile(path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private string GetLastUsedProfilePath(Guid profileId)
    {
        string profileDirectory = Path.GetDirectoryName(_profiles.GetPrivateKeyPath(profileId))
            ?? throw new InvalidOperationException("Не удалось определить каталог локального профиля.");
        string profilesDirectory = Directory.GetParent(profileDirectory)?.FullName
            ?? throw new InvalidOperationException("Не удалось определить корневой каталог профилей.");
        return Path.Combine(profilesDirectory, "last-session-profile");
    }

    private byte[] DeriveKey(Guid profileId)
    {
        string keyPath = _profiles.GetPrivateKeyPath(profileId);
        using ECDsa deviceKey = PlayerKeyPairStore.LoadExisting(keyPath);
        byte[] privateKey = deviceKey.ExportPkcs8PrivateKey();
        byte[] context = Encoding.UTF8.GetBytes(
            "Starforge.RememberedLogin.v1\n" + profileId.ToString("D"));
        try
        {
            return HMACSHA256.HashData(privateKey, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            CryptographicOperations.ZeroMemory(context);
        }
    }

    private string GetPath(Guid profileId)
    {
        string keyPath = _profiles.GetPrivateKeyPath(profileId);
        string directory = Path.GetDirectoryName(keyPath)
            ?? throw new InvalidOperationException("Не удалось определить каталог локального профиля.");
        return Path.Combine(directory, "remembered-login.json");
    }

    private static byte[] CreateAssociatedData(Guid profileId) =>
        Encoding.UTF8.GetBytes("Starforge.RememberedLogin.v1\n" + profileId.ToString("D"));

    private static void Validate(RememberedLogin login)
    {
        if (string.IsNullOrWhiteSpace(login.Host)
            || login.Host.Length > 253
            || login.Host.Any(char.IsWhiteSpace)
            || login.Port is < 1 or > 65535)
            throw new ArgumentException("Сохранённая сессия содержит некорректный адрес сервера.", nameof(login));

        if (string.IsNullOrWhiteSpace(login.UserName)
            || login.UserName.Length is < 3 or > 24
            || string.IsNullOrEmpty(login.AccountPassword)
            || login.AccountPassword.Length is < 4 or > 128
            || login.AccountPassword.Any(char.IsControl))
            throw new ArgumentException("Сохранённая сессия содержит некорректные данные аккаунта.", nameof(login));

        if (login.ServerAccessPassword is null
            || login.ServerAccessPassword.Length > 128
            || (login.ServerAccessPassword.Length > 0
                && (login.ServerAccessPassword.Length < 10
                    || login.ServerAccessPassword.Any(char.IsControl)))
            || (login.StartLocalServer && login.ServerAccessPassword.Length < 10))
            throw new ArgumentException("Сохранённая сессия содержит некорректный пароль доступа к серверу.", nameof(login));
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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // A stale/corrupt session must never prevent the login screen from opening.
        }
    }

    private sealed record EncryptedEnvelope(
        int Version,
        byte[] Nonce,
        byte[] Ciphertext,
        byte[] Tag);
}
