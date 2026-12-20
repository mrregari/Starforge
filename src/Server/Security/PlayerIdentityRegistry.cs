using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starforge.Server.Security;

/// <summary>Стабильная серверная идентичность игрока. Не связана с временным TCP clientId.</summary>
public readonly record struct PlayerIdentity(Guid PlayerId);

/// <summary>Одноразовый challenge для доказательства владения закрытым ECDSA-ключом P-256.</summary>
public sealed record PlayerAuthenticationChallenge(
    Guid ChallengeId,
    string Nonce,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Серверный реестр ключей игроков. Регистрация возможна только после подписи одноразового challenge.
/// Проверка вызывается сервером только после установления TLS; сам реестр не управляет сетевым соединением.
/// </summary>
public sealed class PlayerIdentityRegistry
{
    private const int FileVersion = 1;
    private const int MaximumRegistryBytes = 16 * 1024 * 1024;
    private const int MaximumIdentities = 100_000;
    private const int MaximumPendingChallenges = 4_096;
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(30);
    private static readonly byte[] SignatureDomain = Encoding.UTF8.GetBytes("Starforge.PlayerAuth.v1\n");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object _sync = new();
    private readonly string _registryPath;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, Guid> _playersByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, PendingChallenge> _pending = [];

    public PlayerIdentityRegistry(string registryPath, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryPath);
        _registryPath = Path.GetFullPath(registryPath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        Load();
    }

    /// <summary>Создаёт challenge. Публичный ключ принимается как SubjectPublicKeyInfo (ECDSA P-256).</summary>
    public PlayerAuthenticationChallenge BeginChallenge(ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        byte[] publicKey = NormalizePublicKey(subjectPublicKeyInfo);
        bool ownershipTransferred = false;
        try
        {
            lock (_sync)
            {
                RemoveExpiredChallenges();
                if (_pending.Count >= MaximumPendingChallenges)
                    throw new InvalidOperationException("Слишком много незавершённых запросов аутентификации.");

                Guid challengeId;
                do challengeId = Guid.NewGuid();
                while (_pending.ContainsKey(challengeId));

                byte[] nonce = RandomNumberGenerator.GetBytes(32);
                DateTimeOffset expiresAt = _timeProvider.GetUtcNow() + ChallengeLifetime;
                _pending.Add(challengeId, new PendingChallenge(publicKey, nonce, expiresAt));
                ownershipTransferred = true;
                return new PlayerAuthenticationChallenge(challengeId, Convert.ToBase64String(nonce), expiresAt);
            }
        }
        finally
        {
            if (!ownershipTransferred)
                CryptographicOperations.ZeroMemory(publicKey);
        }
    }

    /// <summary>Отменяет challenge при закрытии TCP-соединения до получения доказательства.</summary>
    public bool CancelChallenge(Guid challengeId)
    {
        if (challengeId == Guid.Empty)
            return false;

        lock (_sync)
        {
            if (!_pending.Remove(challengeId, out PendingChallenge? pending))
                return false;

            Zero(pending);
            return true;
        }
    }

    /// <summary>
    /// Проверяет подпись challenge и только после успеха создаёт/возвращает постоянный PlayerId.
    /// Challenge сгорает при первой попытке завершения, в том числе при неверной подписи.
    /// </summary>
    public PlayerIdentity CompleteChallenge(
        Guid challengeId,
        ReadOnlySpan<byte> signature,
        Guid? accountPlayerId = null)
    {
        PendingChallenge pending;
        lock (_sync)
        {
            if (!_pending.Remove(challengeId, out pending!))
                throw new CryptographicException("Challenge отсутствует, уже использован или истёк.");

            if (_timeProvider.GetUtcNow() >= pending.ExpiresAtUtc)
            {
                Zero(pending);
                throw new CryptographicException("Срок действия challenge истёк.");
            }
        }

        try
        {
            if (signature.Length != 64)
                throw new CryptographicException("Подпись ECDSA P-256 должна содержать 64 байта.");

            byte[] signedPayload = BuildSignedPayload(challengeId, pending.Nonce);
            bool valid;
            try
            {
                using ECDsa verifier = ECDsa.Create();
                verifier.ImportSubjectPublicKeyInfo(pending.PublicKey, out int bytesRead);
                if (bytesRead != pending.PublicKey.Length)
                    throw new CryptographicException("Публичный ключ содержит лишние данные.");

                valid = verifier.VerifyData(
                    signedPayload,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(signedPayload);
            }

            if (!valid)
                throw new CryptographicException("Подпись challenge недействительна.");

            lock (_sync)
            {
                string key = Convert.ToBase64String(pending.PublicKey);
                if (accountPlayerId == Guid.Empty)
                    throw new CryptographicException("PlayerId учётной записи пуст.");

                if (_playersByKey.TryGetValue(key, out Guid existingPlayerId))
                {
                    if (accountPlayerId.HasValue && existingPlayerId != accountPlayerId.Value)
                        throw new CryptographicException("Ключ устройства уже привязан к другой учётной записи.");
                    return new PlayerIdentity(existingPlayerId);
                }

                if (_playersByKey.Count >= MaximumIdentities)
                    throw new InvalidOperationException("Достигнут лимит зарегистрированных ключей устройств.");

                Guid playerId = accountPlayerId ?? Guid.NewGuid();
                var entry = new IdentityEntry(playerId, key);
                PersistWith(entry);
                _playersByKey.Add(key, playerId);
                return new PlayerIdentity(playerId);
            }
        }
        finally
        {
            Zero(pending);
        }
    }

    public bool TryGetPlayerId(ReadOnlySpan<byte> subjectPublicKeyInfo, out Guid playerId)
    {
        byte[] publicKey = NormalizePublicKey(subjectPublicKeyInfo);
        try
        {
            string key = Convert.ToBase64String(publicKey);
            lock (_sync)
                return _playersByKey.TryGetValue(key, out playerId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
        }
    }

    private static byte[] NormalizePublicKey(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty || encoded.Length > 512)
            throw new CryptographicException("Некорректный размер публичного ключа.");

        using ECDsa key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(encoded, out int bytesRead);
        if (bytesRead != encoded.Length || key.KeySize != 256
            || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
        {
            throw new CryptographicException("Ожидается публичный ключ ECDSA на кривой NIST P-256.");
        }

        return key.ExportSubjectPublicKeyInfo();
    }

    private static byte[] BuildSignedPayload(Guid challengeId, byte[] nonce)
    {
        byte[] id = Encoding.ASCII.GetBytes(challengeId.ToString("D"));
        byte[] payload = new byte[SignatureDomain.Length + id.Length + 1 + nonce.Length];
        SignatureDomain.CopyTo(payload, 0);
        id.CopyTo(payload, SignatureDomain.Length);
        payload[SignatureDomain.Length + id.Length] = (byte)'\n';
        nonce.CopyTo(payload, SignatureDomain.Length + id.Length + 1);
        CryptographicOperations.ZeroMemory(id);
        return payload;
    }

    private void RemoveExpiredChallenges()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (Guid id in _pending.Where(pair => pair.Value.ExpiresAtUtc <= now).Select(pair => pair.Key).ToArray())
        {
            PendingChallenge expired = _pending[id];
            _pending.Remove(id);
            Zero(expired);
        }
    }

    private void Load()
    {
        if (!File.Exists(_registryPath))
            return;

        var info = new FileInfo(_registryPath);
        if (info.Length <= 0 || info.Length > MaximumRegistryBytes)
            throw new InvalidDataException("Размер реестра игроков недопустим.");

        byte[] bytes = File.ReadAllBytes(_registryPath);
        try
        {
            RegistryDocument document = JsonSerializer.Deserialize<RegistryDocument>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Реестр игроков пуст.");
            if (document.Version != FileVersion || document.Identities is null
                || document.Identities.Count > MaximumIdentities)
                throw new InvalidDataException("Версия или размер реестра игроков недопустимы.");

            foreach (IdentityEntry entry in document.Identities)
            {
                if (entry.PlayerId == Guid.Empty || string.IsNullOrWhiteSpace(entry.PublicKey))
                    throw new InvalidDataException("В реестре найдена некорректная запись игрока.");

                byte[] encoded;
                try { encoded = Convert.FromBase64String(entry.PublicKey); }
                catch (FormatException exception) { throw new InvalidDataException("Публичный ключ в реестре повреждён.", exception); }

                byte[] normalized;
                try { normalized = NormalizePublicKey(encoded); }
                finally { CryptographicOperations.ZeroMemory(encoded); }

                string canonical = Convert.ToBase64String(normalized);
                if (!string.Equals(canonical, entry.PublicKey, StringComparison.Ordinal)
                    || _playersByKey.ContainsKey(canonical))
                {
                    CryptographicOperations.ZeroMemory(normalized);
                    throw new InvalidDataException("В реестре обнаружены дублирующиеся или некорректные ключи.");
                }

                CryptographicOperations.ZeroMemory(normalized);
                _playersByKey.Add(canonical, entry.PlayerId);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void PersistWith(IdentityEntry newEntry)
    {
        string? directory = Path.GetDirectoryName(_registryPath);
        if (string.IsNullOrEmpty(directory))
            throw new InvalidOperationException("Не удалось определить каталог реестра игроков.");

        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var document = new RegistryDocument(
            FileVersion,
            _playersByKey.Select(pair => new IdentityEntry(pair.Value, pair.Key))
                .Append(newEntry)
                .OrderBy(entry => entry.PlayerId)
                .ThenBy(entry => entry.PublicKey, StringComparer.Ordinal)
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
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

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

    private static void Zero(PendingChallenge challenge)
    {
        CryptographicOperations.ZeroMemory(challenge.PublicKey);
        CryptographicOperations.ZeroMemory(challenge.Nonce);
    }

    private sealed record PendingChallenge(byte[] PublicKey, byte[] Nonce, DateTimeOffset ExpiresAtUtc);
    public sealed record IdentityEntry(Guid PlayerId, string PublicKey);
    public sealed record RegistryDocument(int Version, List<IdentityEntry>? Identities);
}
