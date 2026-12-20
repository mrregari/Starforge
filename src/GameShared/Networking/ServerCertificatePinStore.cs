using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameShared.Networking;

/// <summary>
/// Локальное хранилище отпечатков TLS-серверов (TOFU после ручной сверки).
/// Первый сертификат и плановая смена сертификата требуют сверки отпечатка
/// с доверенным каналом — например, с консолью самого сервера.
/// </summary>
public sealed class ServerCertificatePinStore
{
    private const int StoreVersion = 1;
    private const int MaximumStoreBytes = 1024 * 1024;

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 8
    };

    private readonly string _path;
    private readonly object _sync = new();

    public ServerCertificatePinStore(string? path = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            path = GetDefaultPath();
        _path = Path.GetFullPath(path);
    }

    public static string GetDefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
                throw new InvalidOperationException("Не удалось определить каталог профиля пользователя для TLS pin store.");
            root = Path.Combine(profile, ".local", "share");
        }

        return Path.Combine(root, "Starforge", "server-pins.json");
    }

    /// <summary>
    /// Сохраняет отпечаток, который пользователь уже сверил с консолью сервера
    /// через независимый доверенный канал. Не вызывается автоматически при TLS handshake.
    /// </summary>
    public string TrustFromTrustedChannel(string host, int port, string expectedSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        string normalizedHost = NormalizeHost(host);
        string normalizedPin = NormalizePin(expectedSha256)
            ?? throw new AuthenticationException("Введите корректный SHA-256 отпечаток сертификата сервера.");

        lock (_sync)
        {
            List<PinEntry> entries = LoadEntries();
            int existingIndex = entries.FindIndex(entry =>
                string.Equals(entry.Host, normalizedHost, StringComparison.Ordinal)
                && entry.Port == port);
            var replacement = new PinEntry(normalizedHost, port, normalizedPin);
            if (existingIndex >= 0)
                entries[existingIndex] = replacement;
            else
                entries.Add(replacement);

            SaveEntries(entries);
            return normalizedPin;
        }
    }

    /// <summary>
    /// Возвращает сохранённый pin. При первом подключении или смене сертификата требует
    /// ввести показанный отпечаток после сверки с серверной консолью.
    /// </summary>
    public string GetOrTrust(
        string host,
        int port,
        string presentedSha256,
        TextReader? input = null,
        TextWriter? output = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        string normalizedHost = NormalizeHost(host);
        string normalizedPin = NormalizePin(presentedSha256)
            ?? throw new AuthenticationException("Сервер прислал некорректный SHA-256 отпечаток сертификата.");

        input ??= Console.In;
        output ??= Console.Out;

        lock (_sync)
        {
            List<PinEntry> entries = LoadEntries();
            int existingIndex = entries.FindIndex(entry =>
                string.Equals(entry.Host, normalizedHost, StringComparison.Ordinal)
                && entry.Port == port);

            if (existingIndex >= 0
                && FixedTimePinEquals(entries[existingIndex].Sha256, normalizedPin))
            {
                return normalizedPin;
            }

            bool isCertificateRotation = existingIndex >= 0;
            output.WriteLine();
            output.WriteLine(isCertificateRotation
                ? $"ВНИМАНИЕ: TLS-сертификат сервера {normalizedHost}:{port} изменился."
                : $"Первое TLS-подключение к серверу {normalizedHost}:{port}.");
            if (isCertificateRotation)
                output.WriteLine($"Сохранённый отпечаток: {entries[existingIndex].Sha256}");
            output.WriteLine($"Новый SHA-256: {normalizedPin}");
            output.WriteLine("Сверьте новый отпечаток с консолью сервера через доверенный канал.");
            output.Write("Введите новый SHA-256 отпечаток для подтверждения доверия: ");
            output.Flush();

            string? confirmation = input.ReadLine();
            if (!FixedTimePinEquals(confirmation, normalizedPin))
                throw new AuthenticationException(
                    "TLS-сертификат не подтверждён. Подключение отклонено, сохранённый pin не изменён.");

            var replacement = new PinEntry(normalizedHost, port, normalizedPin);
            if (existingIndex >= 0)
                entries[existingIndex] = replacement;
            else
                entries.Add(replacement);

            SaveEntries(entries);
            output.WriteLine("Отпечаток сохранён. При следующих подключениях повторное подтверждение не потребуется.");
            return normalizedPin;
        }
    }

    private List<PinEntry> LoadEntries()
    {
        if (!File.Exists(_path))
            return [];

        string directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("Не удалось определить каталог TLS pin store.");
        RestrictDirectory(directory);
        RestrictFile(_path);

        var info = new FileInfo(_path);
        if (info.Length is <= 0 or > MaximumStoreBytes)
            throw new InvalidDataException("Файл TLS pin store имеет недопустимый размер.");

        byte[] json = File.ReadAllBytes(_path);
        try
        {
            PinFile? file = JsonSerializer.Deserialize<PinFile>(json, JsonOptions);
            if (file is null || file.Version != StoreVersion || file.Pins is null)
                throw new InvalidDataException("Файл TLS pin store имеет неизвестную версию или пустое содержимое.");

            var result = new List<PinEntry>(file.Pins.Length);
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (PinEntry entry in file.Pins)
            {
                string host = NormalizeHost(entry.Host);
                string? pin = NormalizePin(entry.Sha256);
                if (entry.Port is < 1 or > 65535 || pin is null
                    || !unique.Add($"{host}\n{entry.Port}"))
                    throw new InvalidDataException("Файл TLS pin store содержит некорректную или повторную запись.");

                result.Add(new PinEntry(host, entry.Port, pin));
            }

            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Файл TLS pin store содержит некорректный JSON.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    private void SaveEntries(List<PinEntry> entries)
    {
        string directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("Не удалось определить каталог TLS pin store.");
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new PinFile(StoreVersion, entries.ToArray()),
            JsonOptions);
        string temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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

            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static string NormalizeHost(string host)
    {
        string value = host.Trim();
        if (IPAddress.TryParse(value, out IPAddress? address))
            return address.ToString();
        return value.TrimEnd('.').ToLowerInvariant();
    }

    private static string? NormalizePin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            return null;

        string normalized = pin.Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim();
        if (normalized.Length != 64)
            return null;

        try
        {
            byte[] decoded = Convert.FromHexString(normalized);
            CryptographicOperations.ZeroMemory(decoded);
            return normalized.ToUpperInvariant();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool FixedTimePinEquals(string? left, string? right)
    {
        string? normalizedLeft = NormalizePin(left);
        string? normalizedRight = NormalizePin(right);
        if (normalizedLeft is null || normalizedRight is null)
            return false;

        byte[] a = Convert.FromHexString(normalizedLeft);
        byte[] b = Convert.FromHexString(normalizedRight);
        try { return CryptographicOperations.FixedTimeEquals(a, b); }
        finally
        {
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(b);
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

    private sealed record PinFile(int Version, PinEntry[] Pins);
    private sealed record PinEntry(string Host, int Port, string Sha256);
}
