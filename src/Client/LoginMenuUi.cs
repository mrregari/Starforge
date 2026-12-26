using Brutal.ImGuiApi;
using Brutal.Numerics;
using GameShared.Security;
using System.Security.Cryptography;

namespace Starforge.Client;

/// <summary>Данные запроса входа, передаваемые основному циклу клиента.</summary>
public sealed record ClientLoginRequest(
    string Host,
    int Port,
    Guid ProfileId,
    string AccountName,
    string AccountPassword,
    bool RegisterAccount,
    string ServerAccessPassword,
    bool RememberSession = true);

public sealed record LocalServerLaunchRequest(ClientLoginRequest Login, string ServerPassword);

/// <summary>Экран авторизации внутри основного окна клиента Starforge.</summary>
public static class LoginMenuUi
{
    private static readonly PlayerProfileStore Profiles = new();
    private static readonly RememberedLoginStore RememberedSessions = new(Profiles);
    private static readonly ImInputString Host = new(256, "127.0.0.1"u8);
    private static readonly ImInputString AccountName = new(128, ""u8);
    private static readonly ImInputString AccountPassword = new(512, ""u8);
    private static readonly ImInputString ServerAccessPassword = new(512, ""u8);
    private static readonly ImInputString NewProfileName = new(128, "Новый пилот"u8);
    private static readonly ImInputString LocalServerPassword = new(512, ""u8);

    private static readonly byte[] HostLabel = "АДРЕС СЕРВЕРА\0"u8.ToArray();
    private static readonly byte[] HostHint = "127.0.0.1 или game.example.net\0"u8.ToArray();
    private static readonly byte[] AccountNameLabel = "ИМЯ АККАУНТА\0"u8.ToArray();
    private static readonly byte[] AccountNameHint = "Например, pilot_01\0"u8.ToArray();
    private static readonly byte[] AccountPasswordLabel = "ПАРОЛЬ\0"u8.ToArray();
    private static readonly byte[] AccountPasswordHint = "Пароль учётной записи\0"u8.ToArray();
    private static readonly byte[] ServerAccessPasswordLabel = "ПАРОЛЬ ДОСТУПА К СЕРВЕРУ (ЕСЛИ ТРЕБУЕТСЯ)\0"u8.ToArray();
    private static readonly byte[] ServerAccessPasswordHint = "Пароль доступа к закрытому серверу\0"u8.ToArray();
    private static readonly byte[] ProfileNameLabel = "ИМЯ ЛОКАЛЬНОГО ПРОФИЛЯ\0"u8.ToArray();
    private static readonly byte[] ProfileNameHint = "Например, Основной пилот\0"u8.ToArray();

    private static Guid _selectedProfileId;
    private static int _port = 7777;
    private static bool _registerAccount;
    private static bool _rememberSession = true;
    private static bool _hasRememberedSession;
    private static bool _rememberedSessionStartsLocalServer;
    private static ClientLoginRequest? _activeLoginRequest;
    private static bool _initialized;
    private static bool _isConnecting;
    private static ClientLoginRequest? _pendingLoginRequest;
    private static LocalServerLaunchRequest? _pendingLocalServerRequest;
    private static bool _showLocalServerWindow;
    private static string _status = "Введите учётную запись сервера. Локальный профиль хранит ключ устройства, но не заменяет пароль.";

    public static void Draw(int viewportWidth, int viewportHeight)
    {
        EnsureInitialized();

        float width = Math.Min(760, Math.Max(520, viewportWidth - 48));
        float height = Math.Min(700, Math.Max(520, viewportHeight - 48));
        ImGui.SetNextWindowPos(
            new float2(Math.Max(12, (viewportWidth - width) * 0.5f), Math.Max(12, (viewportHeight - height) * 0.5f)),
            ImGuiCond.Always);
        ImGui.SetNextWindowSize(new float2(width, height), ImGuiCond.Always);

        if (ImGui.Begin("STARFORGE / AUTHENTICATION"u8))
        {
            ImGui.Text("STARFORGE"u8);
            ImGui.Text("ЛОКАЛЬНЫЕ ПРОФИЛИ И ПОДКЛЮЧЕНИЕ К СЕРВЕРУ"u8);
            ImGui.Separator();

            ImGui.Text("СЕРВЕР"u8);
            DrawInput(HostLabel, HostHint, Host);
            ImGui.SetNextItemWidth(160);
            ImGui.InputInt("ПОРТ"u8, ref _port);
            _port = Math.Clamp(_port, 1, 65535);

            ImGui.Separator();
            ImGui.Text("УЧЁТНАЯ ЗАПИСЬ СЕРВЕРА"u8);
            DrawInput(AccountNameLabel, AccountNameHint, AccountName);
            DrawInput(AccountPasswordLabel, AccountPasswordHint, AccountPassword, ImGuiInputTextFlags.Password);
            DrawInput(ServerAccessPasswordLabel, ServerAccessPasswordHint, ServerAccessPassword, ImGuiInputTextFlags.Password);
            ImGui.Checkbox("ЗАПОМНИТЬ СЕССИЮ НА ЭТОМ УСТРОЙСТВЕ"u8, ref _rememberSession);
            ImGui.Checkbox("РЕГИСТРАЦИЯ НОВОЙ УЧЁТНОЙ ЗАПИСИ"u8, ref _registerAccount);
            ImGui.TextWrapped("Пароль аккаунта: от 4 до 128 символов. При включённом сохранении вход будет восстановлен при следующем запуске."u8);
            ImGui.TextWrapped("Пароль доступа к серверу нужен только для закрытых серверов. Публичные серверы без него должны использовать доверенный TLS-сертификат."u8);

            ImGui.Separator();
            ImGui.Text($"ЛОКАЛЬНЫЕ ПРОФИЛИ ({Profiles.GetProfiles().Count})");
            ImGui.TextWrapped(
                "Локальный профиль хранит отдельный закрытый ключ устройства. Серверный аккаунт и пароль определяют игровую личность PlayerId."u8);

            PlayerProfile[] profiles = Profiles.GetProfiles().ToArray();
            if (profiles.Length == 0)
                ImGui.Text("Профилей пока нет. Создайте первый профиль ниже."u8);

            foreach (PlayerProfile profile in profiles)
            {
                bool selected = profile.Id == _selectedProfileId;
                string marker = selected ? "> " : "  ";
                if (ImGui.Button($"{marker}{profile.Name}##profile-{profile.Id:N}"))
                {
                    _selectedProfileId = profile.Id;
                    LoadRememberedLogin(profile);
                }
            }

            PlayerProfile? selectedProfile = profiles.FirstOrDefault(profile => profile.Id == _selectedProfileId);
            ImGui.Separator();
            ImGui.Text("СОЗДАНИЕ ПРОФИЛЯ"u8);
            DrawInput(ProfileNameLabel, ProfileNameHint, NewProfileName);
            if (!_isConnecting && ImGui.Button("СОЗДАТЬ ПРОФИЛЬ"u8))
            {
                try
                {
                    PlayerProfile created = Profiles.CreateProfile(NewProfileName.ToString());
                    _selectedProfileId = created.Id;
                    NewProfileName.SetValue("Новый пилот".AsSpan());
                    _status = $"Профиль «{created.Name}» создан. Для него сгенерирован отдельный ключ ECDSA P-256.";
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
                {
                    _status = $"Не удалось создать профиль: {exception.Message}";
                }
            }

            ImGui.Separator();
            if (selectedProfile is not null)
            {
                ImGui.Text($"ВЫБРАН: {selectedProfile.Name}");
                ImGui.Text($"Локальный ID: {selectedProfile.Id:D}");

                if (_isConnecting)
                {
                    ImGui.Text("ПОДКЛЮЧЕНИЕ К СЕРВЕРУ..."u8);
                }
                else if (ImGui.Button("ВОЙТИ В ИГРУ"u8))
                {
                    try
                    {
                        ClientLoginRequest request = CreateLoginRequest(selectedProfile);
                        bool restoreLocalServer = _rememberedSessionStartsLocalServer
                            && string.Equals(request.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                            && request.Port == 7777;
                        if (restoreLocalServer)
                            _pendingLocalServerRequest = new LocalServerLaunchRequest(
                                request, request.ServerAccessPassword);
                        else
                            _pendingLoginRequest = request;
                        _isConnecting = true;
                        AccountPassword.SetValue(string.Empty.AsSpan());
                        ServerAccessPassword.SetValue(string.Empty.AsSpan());
                        _status = restoreLocalServer
                            ? "Восстановление локальной игры..."
                            : $"Подключение к {request.Host}:{request.Port}...";
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                    {
                        _status = $"Не удалось начать вход: {exception.Message}";
                    }
                }

                if (!_isConnecting && _hasRememberedSession
                    && ImGui.Button("УДАЛИТЬ СОХРАНЁННУЮ СЕССИЮ"u8))
                {
                    try
                    {
                        RememberedSessions.Clear(selectedProfile.Id);
                        ClearRememberedFields();
                        _status = "Сохранённая сессия удалена с этого устройства.";
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _status = $"Не удалось удалить сохранённую сессию: {exception.Message}";
                    }
                }

                if (!_isConnecting && profiles.Length > 1 && ImGui.Button("УДАЛИТЬ ПРОФИЛЬ"u8))
                {
                    try
                    {
                        Profiles.DeleteProfile(selectedProfile.Id);
                        PlayerProfile? next = Profiles.GetProfiles().FirstOrDefault();
                        _selectedProfileId = next?.Id ?? Guid.Empty;
                        _status = $"Профиль «{selectedProfile.Name}» удалён с этого устройства.";
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException)
                    {
                        _status = $"Не удалось удалить профиль: {exception.Message}";
                    }
                }
            }

            ImGui.Separator();
            if (!_isConnecting && ImGui.Button("ОДИНОЧНАЯ ИГРА / ЗАПУСТИТЬ СЕРВЕР"u8))
                _showLocalServerWindow = true;
            ImGui.TextWrapped(_status);
            ImGui.TextWrapped(
                "Пароль аккаунта передаётся только внутри защищённого канала; сервер хранит PBKDF2-хэш и соль. " +
                "Закрытый ключ устройства не покидает устройство. На другом устройстве используйте тот же аккаунт.");
        }
        ImGui.End();
        DrawLocalServerWindow(viewportWidth, viewportHeight);
    }

    private static void DrawLocalServerWindow(int viewportWidth, int viewportHeight)
    {
        if (!_showLocalServerWindow)
            return;

        float width = Math.Min(520, Math.Max(420, viewportWidth - 48));
        ImGui.SetNextWindowPos(new float2(Math.Max(12, (viewportWidth - width) * 0.5f), Math.Max(12, (viewportHeight - 260) * 0.5f)), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new float2(width, 260), ImGuiCond.Always);
        if (ImGui.Begin("STARFORGE / LOCAL SERVER"u8))
        {
            ImGui.Text("ОДИНОЧНАЯ ИГРА"u8);
            ImGui.TextWrapped("Клиент запустит локальный серверный процесс и подключится к нему через 127.0.0.1. При первом запуске отметьте регистрацию аккаунта на основном экране."u8);
            DrawInput(ServerAccessPasswordLabel, "Пароль локального сервера"u8.ToArray(), LocalServerPassword, ImGuiInputTextFlags.Password);
            if (_isConnecting)
                ImGui.Text("ЗАПУСК СЕРВЕРА И ПОДКЛЮЧЕНИЕ..."u8);
            else if (ImGui.Button("СОЗДАТЬ ЛОКАЛЬНУЮ ИГРУ"u8))
            {
                try
                {
                    PlayerProfile? profile = Profiles.GetProfiles().FirstOrDefault(candidate => candidate.Id == _selectedProfileId);
                    if (profile is null)
                        throw new InvalidOperationException("Сначала создайте локальный профиль.");
                    string serverPassword = LocalServerPassword.ToString();
                    if (serverPassword.Length is < 10 or > 128 || serverPassword.Any(char.IsControl))
                        throw new InvalidOperationException("Пароль локального сервера должен содержать 10–128 символов без управляющих символов.");
                    ClientLoginRequest request = CreateLoginRequest(profile, hostOverride: "127.0.0.1", portOverride: 7777) with
                    {
                        ServerAccessPassword = serverPassword
                    };
                    _pendingLocalServerRequest = new LocalServerLaunchRequest(request, serverPassword);
                    _isConnecting = true;
                    AccountPassword.SetValue(string.Empty.AsSpan());
                    LocalServerPassword.SetValue(string.Empty.AsSpan());
                    _showLocalServerWindow = false;
                    _status = "Запуск локального сервера...";
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    _status = $"Не удалось запустить одиночную игру: {exception.Message}";
                }
            }
            ImGui.SameLine();
            if (!_isConnecting && ImGui.Button("ОТМЕНА"u8))
                _showLocalServerWindow = false;
        }
        ImGui.End();
    }

    public static bool TryCloseTopmostPanel()
    {
        if (!_showLocalServerWindow)
            return false;
        _showLocalServerWindow = false;
        return true;
    }

    public static bool TryTakeLocalServerRequest(out LocalServerLaunchRequest? request)
    {
        request = _pendingLocalServerRequest;
        _pendingLocalServerRequest = null;
        if (request is not null)
            _activeLoginRequest = request.Login;
        return request is not null;
    }

    public static bool TryTakeLoginRequest(out ClientLoginRequest? request)
    {
        request = _pendingLoginRequest;
        _pendingLoginRequest = null;
        if (request is not null)
            _activeLoginRequest = request;
        return request is not null;
    }

    public static void ReportLoginSucceeded(ClientLoginRequest request, bool isLocalServer)
    {
        _isConnecting = false;
        _activeLoginRequest = null;
        bool saved = false;
        try
        {
            if (request.RememberSession)
            {
                RememberedSessions.Save(request.ProfileId, new RememberedLogin(
                    request.Host,
                    request.Port,
                    request.AccountName,
                    request.AccountPassword,
                    request.ServerAccessPassword,
                    isLocalServer));
                saved = true;
                _status = $"Вход в аккаунт «{request.AccountName}» выполнен. Сессия сохранена на этом устройстве.";
            }
            else
            {
                RememberedSessions.Clear(request.ProfileId);
                _status = $"Вход в аккаунт «{request.AccountName}» выполнен.";
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or CryptographicException
                or InvalidDataException or ArgumentException)
        {
            _status = $"Вход выполнен, но не удалось сохранить сессию: {exception.Message}";
        }

        _hasRememberedSession = saved;
        _rememberedSessionStartsLocalServer = saved && isLocalServer;
    }

    public static void ReportLoginFailure(string message)
    {
        _isConnecting = false;
        _activeLoginRequest = null;
        _status = $"Ошибка входа: {message}";
    }

    private static ClientLoginRequest CreateLoginRequest(
        PlayerProfile profile,
        string? hostOverride = null,
        int? portOverride = null)
    {
        string host = (hostOverride ?? Host.ToString()).Trim();
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Введите корректное DNS-имя или IP-адрес сервера.");

        string accountName = AccountName.ToString().Trim();
        string accountPassword = AccountPassword.ToString();
        string serverAccessPassword = ServerAccessPassword.ToString();

        if (accountName.Length is < 3 or > 24
            || accountName[0] is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            || accountName[^1] is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            || accountName.Any(character =>
                !(character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.')))
            throw new InvalidOperationException("Имя аккаунта: 3–24 латинских буквы, цифры, точка, дефис или подчёркивание.");
        if (string.IsNullOrEmpty(accountPassword))
            throw new InvalidOperationException("Введите пароль учётной записи.");
        if (_registerAccount && (accountPassword.Length is < 4 or > 128))
            throw new InvalidOperationException("Пароль при регистрации должен содержать от 4 до 128 символов.");

        return new ClientLoginRequest(
            host,
            portOverride ?? _port,
            profile.Id,
            accountName,
            accountPassword,
            _registerAccount,
            serverAccessPassword,
            _rememberSession);
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        PlayerProfile primary = Profiles.GetOrCreatePrimaryProfile();
        Guid? lastProfileId = RememberedSessions.GetLastUsedProfileId();
        PlayerProfile selected = Profiles.GetProfiles()
            .FirstOrDefault(profile => profile.Id == lastProfileId) ?? primary;
        _selectedProfileId = selected.Id;
        _initialized = true;
        LoadRememberedLogin(selected);
    }

    private static void LoadRememberedLogin(PlayerProfile profile)
    {
        RememberedLogin? saved = RememberedSessions.Load(profile.Id);
        if (saved is null)
        {
            ClearRememberedFields();
            _rememberSession = true;
            _status = "Выбран локальный профиль. Сохранённой сессии нет.";
            return;
        }

        Host.SetValue(saved.Host.AsSpan());
        _port = saved.Port;
        AccountName.SetValue(saved.UserName.AsSpan());
        AccountPassword.SetValue(saved.AccountPassword.AsSpan());
        ServerAccessPassword.SetValue(saved.ServerAccessPassword.AsSpan());
        LocalServerPassword.SetValue(saved.ServerAccessPassword.AsSpan());
        _registerAccount = false;
        _rememberSession = true;
        _hasRememberedSession = true;
        _rememberedSessionStartsLocalServer = saved.StartLocalServer;
        _status = $"Сессия «{saved.UserName}» восстановлена. Нажмите «Войти в игру».";
    }

    private static void ClearRememberedFields()
    {
        AccountName.SetValue(string.Empty.AsSpan());
        AccountPassword.SetValue(string.Empty.AsSpan());
        ServerAccessPassword.SetValue(string.Empty.AsSpan());
        LocalServerPassword.SetValue(string.Empty.AsSpan());
        _hasRememberedSession = false;
        _rememberedSessionStartsLocalServer = false;
    }

    private static unsafe void DrawInput(
        byte[] label,
        byte[] hint,
        ImInputString value,
        ImGuiInputTextFlags flags = default)
    {
        fixed (byte* labelPointer = label)
        fixed (byte* hintPointer = hint)
        fixed (byte* bufferPointer = value.Buffer)
        {
            if (ImGui.PInvoke.InputTextWithHint(
                labelPointer,
                hintPointer,
                bufferPointer,
                (nuint)value.Capacity,
                flags,
                0,
                null))
            {
                value.EvaluateLength();
            }
        }
    }
}
