using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using OPAQUE.Net;

namespace GameShared.Networking;

/// <summary>
/// Server-side shared access password. The password itself is never persisted.
/// OPAQUE derives a mutually authenticated session key before game credentials are sent.
/// </summary>
public sealed class ServerAccessPasswordService
{
    private const string UserIdentifier = "starforge-server-access";
    internal const string ClientIdentifier = "starforge-client-v1";
    internal const string ServerIdentifier = "starforge-server-v1";

    private readonly string _serverSetup;
    private readonly string _registrationRecord;

    private ServerAccessPasswordService(string serverSetup, string registrationRecord)
    {
        _serverSetup = serverSetup;
        _registrationRecord = registrationRecord;
    }

    /// <summary>
    /// Loads or creates the persistent OPAQUE server key and creates an in-memory
    /// password registration record. Changing the environment password takes effect
    /// on the next server start; the plaintext password is not written to disk.
    /// </summary>
    public static ServerAccessPasswordService CreateOrLoad(string dataDirectory, string password)
    {
        ValidatePassword(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        string securityDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "security");
        Directory.CreateDirectory(securityDirectory);
        RestrictDirectory(securityDirectory);

        string setupPath = Path.Combine(securityDirectory, "server-access-opaque-setup.txt");
        string serverSetup = LoadOrCreateSetup(setupPath);

        var server = new OpaqueServer();
        var client = new OpaqueClient();

        if (!client.StartRegistration(password, out var registrationStart) || registrationStart is null)
            throw new CryptographicException("Не удалось начать создание OPAQUE-регистрации пароля сервера.");

        if (!server.CreateRegistrationResponse(
                serverSetup,
                UserIdentifier,
                registrationStart.RegistrationRequest,
                out string? registrationResponse)
            || string.IsNullOrWhiteSpace(registrationResponse))
            throw new CryptographicException("Не удалось подготовить OPAQUE-регистрацию пароля сервера.");

        if (!client.FinishRegistration(
                password,
                registrationResponse,
                registrationStart.ClientRegistrationState,
                ServerAccessPasswordProtocol.ClientIdentifier,
                ServerAccessPasswordProtocol.ServerIdentifier,
                null,
                out var registrationFinish)
            || registrationFinish is null
            || string.IsNullOrWhiteSpace(registrationFinish.RegistrationRecord))
            throw new CryptographicException("Не удалось завершить OPAQUE-регистрацию пароля сервера.");

        return new ServerAccessPasswordService(serverSetup, registrationFinish.RegistrationRecord);
    }

    public bool TryStartServerLogin(
        string loginRequest,
        out string serverLoginState,
        out string loginResponse)
    {
        serverLoginState = string.Empty;
        loginResponse = string.Empty;
        if (string.IsNullOrWhiteSpace(loginRequest) || loginRequest.Length > 16_384)
            return false;

        var server = new OpaqueServer();
        if (!server.StartLogin(
                _serverSetup,
                loginRequest,
                UserIdentifier,
                _registrationRecord,
                ServerAccessPasswordProtocol.ClientIdentifier,
                ServerAccessPasswordProtocol.ServerIdentifier,
                out var result,
                out _)
            || result is null)
            return false;

        serverLoginState = result.ServerLoginState;
        loginResponse = result.LoginResponse;
        return !string.IsNullOrWhiteSpace(serverLoginState) && !string.IsNullOrWhiteSpace(loginResponse);
    }

    public bool TryFinishServerLogin(
        string serverLoginState,
        string finishLoginRequest,
        out byte[] transportKey)
    {
        transportKey = [];
        if (string.IsNullOrWhiteSpace(serverLoginState) || string.IsNullOrWhiteSpace(finishLoginRequest))
            return false;

        var server = new OpaqueServer();
        if (!server.FinishLogin(serverLoginState, finishLoginRequest, out string? sessionKey)
            || string.IsNullOrWhiteSpace(sessionKey))
            return false;

        transportKey = ServerAccessPasswordProtocol.DeriveTransportKey(sessionKey);
        return true;
    }

    private static string LoadOrCreateSetup(string path)
    {
        if (File.Exists(path))
        {
            RestrictFile(path);
            var info = new FileInfo(path);
            if (info.Length is < 32 or > 4096)
                throw new InvalidDataException("Файл OPAQUE-ключа сервера имеет недопустимый размер.");

            string existing = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (existing.Length is < 32 or > 4096 || existing.Any(char.IsControl))
                throw new InvalidDataException("Файл OPAQUE-ключа сервера повреждён.");
            return existing;
        }

        var server = new OpaqueServer();
        if (!server.CreateSetup(out string? created) || string.IsNullOrWhiteSpace(created))
            throw new CryptographicException("Не удалось создать закрытый OPAQUE-ключ сервера.");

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
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temporaryPath, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: false))
            {
                writer.Write(created);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A second local server process won the create race; use its key.
                string winner = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (winner.Length is < 32 or > 4096 || winner.Any(char.IsControl))
                    throw new InvalidDataException("Файл OPAQUE-ключа сервера повреждён.");
                RestrictFile(path);
                return winner;
            }

            return created;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static void ValidatePassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length is < 10 or > 128 || password.Any(char.IsControl))
            throw new ArgumentException(
                "Пароль доступа к серверу должен содержать 10–128 символов без управляющих символов.",
                nameof(password));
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

/// <summary>Short-lived client state returned by the first OPAQUE login step.</summary>
public sealed record ServerAccessClientLoginState(string ClientLoginState, string LoginRequest);

/// <summary>Client-side OPAQUE login helpers shared by the launcher client and server tests.</summary>
public static class ServerAccessPasswordProtocol
{
    internal const string ClientIdentifier = "starforge-client-v1";
    internal const string ServerIdentifier = "starforge-server-v1";

    public static ServerAccessClientLoginState StartClientLogin(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length is < 10 or > 128 || password.Any(char.IsControl))
            throw new ArgumentException("Введите корректный пароль доступа к серверу.", nameof(password));

        var client = new OpaqueClient();
        if (!client.StartLogin(password, out var result) || result is null)
            throw new AuthenticationException("Не удалось начать проверку пароля доступа к серверу.");

        return new ServerAccessClientLoginState(result.ClientLoginState, result.StartLoginRequest);
    }

    public static bool TryFinishClientLogin(
        ServerAccessClientLoginState loginState,
        string loginResponse,
        string password,
        out string finishLoginRequest,
        out byte[] transportKey)
    {
        finishLoginRequest = string.Empty;
        transportKey = [];
        if (loginState is null || string.IsNullOrWhiteSpace(loginResponse))
            return false;

        var client = new OpaqueClient();
        if (!client.FinishLogin(
                loginState.ClientLoginState,
                loginResponse,
                password,
                ClientIdentifier,
                ServerIdentifier,
                null,
                out var result)
            || result is null
            || string.IsNullOrWhiteSpace(result.FinishLoginRequest)
            || string.IsNullOrWhiteSpace(result.SessionKey))
            return false;

        finishLoginRequest = result.FinishLoginRequest;
        transportKey = DeriveTransportKey(result.SessionKey);
        return true;
    }

    /// <summary>
    /// Derives a fixed-size record-protection key from the OPAQUE session key.
    /// Domain separation prevents reuse as an application or account key.
    /// </summary>
    public static byte[] DeriveTransportKey(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        byte[] material = Encoding.UTF8.GetBytes("Starforge.AuthenticatedTransport.v1\n" + sessionKey);
        try { return SHA256.HashData(material); }
        finally { CryptographicOperations.ZeroMemory(material); }
    }
}
