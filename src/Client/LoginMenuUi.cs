using System.Security.Cryptography;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using GameShared.Security;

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
    bool StartLocalServer = false);

/// <summary>Экран авторизации внутри основного окна клиента Starforge.</summary>
public static class LoginMenuUi
{
    private static readonly PlayerProfileStore Profiles = new();
    private static readonly ImInputString Host = new(256, "127.0.0.1"u8);
    private static readonly ImInputString AccountName = new(128, ""u8);
    private static readonly ImInputString AccountPassword = new(512, ""u8);
    private static readonly ImInputString ServerAccessPassword = new(512, ""u8);
    private static readonly ImInputString LocalServerAccessPassword = new(512, ""u8);
    private static readonly ImInputString NewProfileName = new(128, "Новый пилот"u8);

    private static readonly byte[] HostLabel = "АДРЕС СЕРВЕРА\0"u8.ToArray();
    private static readonly byte[] HostHint = "127.0.0.1 или game.example.net\0"u8.ToArray();
    private static readonly byte[] AccountNameLabel = "ИМЯ АККАУНТА\0"u8.ToArray();
    private static readonly byte[] AccountNameHint = "Например, pilot_01\0"u8.ToArray();
    private static readonly byte[] AccountPasswordLabel = "ПАРОЛЬ\0"u8.ToArray();
    private static readonly byte[] AccountPasswordHint = "Пароль учётной записи\0"u8.ToArray();
    private static readonly byte[] ServerAccessPasswordLabel = "ПАРОЛЬ ДОСТУПА К СЕРВЕРУ (ЕСЛИ ТРЕБУЕТСЯ)\0"u8.ToArray();
    private static readonly byte[] ServerAccessPasswordHint = "Пароль доступа к закрытому серверу\0"u8.ToArray();
    private static readonly byte[] LocalServerAccessPasswordLabel = "ПАРОЛЬ ЛОКАЛЬНОГО СЕРВЕРА\0"u8.ToArray();
    private static readonly byte[] LocalServerAccessPasswordHint = "10–128 символов; можно оставить сгенерированный\0"u8.ToArray();
    private static readonly byte[] ProfileNameLabel = "ИМЯ ЛОКАЛЬНОГО ПРОФИЛЯ\0"u8.ToArray();
    private static readonly byte[] ProfileNameHint = "Например, Основной пилот\0"u8.ToArray();

    private static Guid _selectedProfileId;
    private static int _port = 7777;
    private static bool _registerAccount;
    private static bool _initialized;
    private static bool _isConnecting;
    private static bool _showLocalServerSetup;
    private static ClientLoginRequest? _pendingLoginRequest;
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
            ImGui.Checkbox("РЕГИСТРАЦИЯ НОВОЙ УЧЁТНОЙ ЗАПИСИ"u8, ref _registerAccount);
            ImGui.TextWrapped("Для регистрации нужен пароль от 10 до 128 символов. При обычном входе выберите существующий аккаунт.");
            ImGui.TextWrapped("Пароль доступа к серверу нужен только для закрытых серверов. Публичные серверы без него должны использовать доверенный TLS-сертификат.");

            ImGui.Separator();
            ImGui.Text($"ЛОКАЛЬНЫЕ ПРОФИЛИ ({Profiles.GetProfiles().Count})");
            ImGui.TextWrapped(
                "Локальный профиль хранит отдельный закрытый ключ устройства. Серверный аккаунт и пароль определяют игровую личность PlayerId.");

            PlayerProfile[] profiles = Profiles.GetProfiles().ToArray();
            if (profiles.Length == 0)
                ImGui.Text("Профилей пока нет. Создайте первый профиль ниже.");

            foreach (PlayerProfile profile in profiles)
            {
                bool selected = profile.Id == _selectedProfileId;
                string marker = selected ? "> " : "  ";
                if (ImGui.Button($"{marker}{profile.Name}##profile-{profile.Id:N}"))
                    _selectedProfileId = profile.Id;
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
                        _pendingLoginRequest = request;
                        _isConnecting = true;
                        AccountPassword.SetValue(string.Empty.AsSpan());
                        ServerAccessPassword.SetValue(string.Empty.AsSpan());
                        _status = $"Подключение к {request.Host}:{request.Port}...";
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                    {
                        _status = $"Не удалось начать вход: {exception.Message}";
                    }
                }

                if (!_isConnecting && ImGui.Button("ОДИНОЧНАЯ ИГРА"u8))
                {
                    if (LocalServerAccessPassword.ToString().Length < 10)
                        LocalServerAccessPassword.SetValue(Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).AsSpan());
                    _showLocalServerSetup = true;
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
            ImGui.TextWrapped(_status);
            ImGui.TextWrapped(
                "Пароль аккаунта передаётся только внутри защищённого канала; сервер хранит PBKDF2-хэш и соль. " +
                "Закрытый ключ устройства не покидает устройство. На другом устройстве используйте тот же аккаунт.");
        }
        ImGui.End();

        if (_showLocalServerSetup)
            DrawLocalServerSetup(viewportWidth, viewportHeight);
    }

    private static void DrawLocalServerSetup(int viewportWidth, int viewportHeight)
    {
        float width = Math.Min(520, Math.Max(420, viewportWidth - 48));
        float height = 270;
        ImGui.SetNextWindowPos(
            new float2(Math.Max(12, (viewportWidth - width) * 0.5f), Math.Max(12, (viewportHeight - height) * 0.5f)),
            ImGuiCond.Always);
        ImGui.SetNextWindowSize(new float2(width, height), ImGuiCond.Always);

        if (ImGui.Begin("STARFORGE / LOCAL SERVER SETUP"u8))
        {
            ImGui.Text("ОДИНОЧНАЯ ИГРА");
            ImGui.Separator();
            ImGui.TextWrapped(
                "Клиент запустит отдельный локальный сервер, подключится к нему и будет играть по тому же сетевому протоколу, что и в мультиплеере.");
            DrawInput(
                LocalServerAccessPasswordLabel,
                LocalServerAccessPasswordHint,
                LocalServerAccessPassword,
                ImGuiInputTextFlags.Password);
            ImGui.TextWrapped(
                "Это общий пароль доступа к вашему локальному серверу, а не пароль аккаунта. " +
                "Он будет передан дочернему серверному процессу через окружение, не через аргументы командной строки.");

            if (!_isConnecting && ImGui.Button("ЗАПУСТИТЬ ОДИНОЧНУЮ ИГРУ"u8))
            {
                PlayerProfile? profile = Profiles.GetProfiles()
                    .FirstOrDefault(candidate => candidate.Id == _selectedProfileId);
                if (profile is null)
                {
                    _status = "Сначала создайте или выберите локальный профиль.";
                }
                else
                {
                    try
                    {
                        string serverPassword = LocalServerAccessPassword.ToString();
                        if (serverPassword.Length is < 10 or > 128)
                            throw new InvalidOperationException("Пароль локального сервера должен содержать от 10 до 128 символов.");

                        ClientLoginRequest request = CreateLoginRequest(profile) with
                        {
                            Host = "127.0.0.1",
                            Port = 0,
                            ServerAccessPassword = serverPassword,
                            StartLocalServer = true
                        };

                        _pendingLoginRequest = request;
                        _isConnecting = true;
                        _showLocalServerSetup = false;
                        AccountPassword.SetValue(string.Empty.AsSpan());
                        LocalServerAccessPassword.SetValue(string.Empty.AsSpan());
                        _status = "Запуск локального сервера и подключение...";
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                    {
                        _status = $"Не удалось запустить одиночную игру: {exception.Message}";
                    }
                }
            }

            if (!_isConnecting && ImGui.Button("ОТМЕНА"u8))
                _showLocalServerSetup = false;
        }
        ImGui.End();
    }

    public static bool TryHandleCancel()
    {
        if (!_showLocalServerSetup)
            return false;

        _showLocalServerSetup = false;
        LocalServerAccessPassword.SetValue(string.Empty.AsSpan());
        return true;
    }

    public static bool TryTakeLoginRequest(out ClientLoginRequest? request)
    {
        request = _pendingLoginRequest;
        _pendingLoginRequest = null;
        return request is not null;
    }

    public static void ReportLoginSucceeded(string accountName)
    {
        _isConnecting = false;
        _status = $"Вход в аккаунт «{accountName}» выполнен.";
    }

    public static void ReportLoginFailure(string message)
    {
        _isConnecting = false;
        _status = $"Ошибка входа: {message}";
    }

    private static ClientLoginRequest CreateLoginRequest(PlayerProfile profile)
    {
        string host = Host.ToString().Trim();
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
        if (_registerAccount && (accountPassword.Length is < 10 or > 128))
            throw new InvalidOperationException("Пароль при регистрации должен содержать от 10 до 128 символов.");

        return new ClientLoginRequest(
            host,
            _port,
            profile.Id,
            accountName,
            accountPassword,
            _registerAccount,
            serverAccessPassword);
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        PlayerProfile primary = Profiles.GetOrCreatePrimaryProfile();
        _selectedProfileId = primary.Id;
        _initialized = true;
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
