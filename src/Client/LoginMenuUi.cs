using System.Globalization;
using System.Net;
using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace Starforge.Client;

/// <summary>Запрос продолжения локального сохранения или запуска общего лобби.</summary>
public sealed record LocalServerLaunchRequest(string PlayerName, bool HostLobby);

/// <summary>Запрос подключения к локальному endpoint друга, открытому через Porthole.</summary>
public sealed record LobbyJoinRequest(string PlayerName, string Host, int Port);

/// <summary>Стартовое меню локальной игры и экспериментального кооператива через Porthole.</summary>
public static class LoginMenuUi
{
    private static readonly ImInputString PlayerName = new(128, "Пилот"u8);
    private static readonly ImInputString JoinAddress = new(64, "127.0.0.1"u8);
    private static readonly ImInputString JoinPort = new(16, "7777"u8);
    private static readonly byte[] PlayerNameLabel = "НИК ИГРОКА\0"u8.ToArray();
    private static readonly byte[] PlayerNameHint = "Введите ник пилота\0"u8.ToArray();
    private static readonly byte[] JoinAddressLabel = "АДРЕС PORTHOLE\0"u8.ToArray();
    private static readonly byte[] JoinAddressHint = "127.0.0.1\0"u8.ToArray();
    private static readonly byte[] JoinPortLabel = "ЛОКАЛЬНЫЙ ПОРТ\0"u8.ToArray();
    private static readonly byte[] JoinPortHint = "7777\0"u8.ToArray();

    private static LocalServerLaunchRequest? _pendingLocalServerRequest;
    private static LobbyJoinRequest? _pendingLobbyJoinRequest;
    private static bool _isStarting;
    private static bool _initialized;
    private static string _status = "Локальное сохранение хранится на этом устройстве и загружается автоматически.";

    public static void Draw(int viewportWidth, int viewportHeight)
    {
        EnsureInitialized();
        float width = Math.Min(760, Math.Max(540, viewportWidth - 48));
        float height = Math.Min(760, Math.Max(600, viewportHeight - 24));
        ImGui.SetNextWindowPos(
            new float2(Math.Max(12, (viewportWidth - width) * 0.5f), Math.Max(12, (viewportHeight - height) * 0.5f)),
            ImGuiCond.Always);
        ImGui.SetNextWindowSize(new float2(width, height), ImGuiCond.Always);

        if (ImGui.Begin("STARFORGE"u8))
        {
            ImGui.Text("STARFORGE"u8);
            ImGui.Text("ЛОКАЛЬНАЯ ИГРА"u8);
            ImGui.Separator();
            ImGui.TextWrapped(
                "Продолжить личное сохранение. Сервер работает только на этом компьютере; " +
                "аккаунт, пароль и Steam для одиночной игры не нужны.");
            DrawInput(PlayerNameLabel, PlayerNameHint, PlayerName);

            if (_isStarting)
            {
                ImGui.Text("ПОДКЛЮЧЕНИЕ... "u8);
            }
            else
            {
                if (ImGui.Button("ПРОДОЛЖИТЬ ЛОКАЛЬНОЕ СОХРАНЕНИЕ"u8))
                    QueueLocalServer(hostLobby: false);

                if (ImGui.Button("СОЗДАТЬ ЛОББИ ДЛЯ ДРУЗЕЙ"u8))
                    QueueLocalServer(hostLobby: true);
            }

            ImGui.Separator();
            ImGui.Text("СОВМЕСТНАЯ ИГРА ЧЕРЕЗ PORTHOLE"u8);
            ImGui.TextWrapped(
                "Хост запускает лобби Starforge, затем в Porthole создаёт комнату и предлагает друзьям TCP-порт 7777. " +
                "Каждый друг должен присоединиться к комнате Porthole и одобрить порт. Интернет-порт на роутере открывать не нужно.");
            ImGui.TextWrapped(
                "Для подключения запусти Porthole, дождись одобренного порта и введи локальный адрес, который показывает Porthole. " +
                "Обычно это 127.0.0.1:7777; при переназначении порта укажи новый номер.");
            DrawInput(JoinAddressLabel, JoinAddressHint, JoinAddress);
            DrawInput(JoinPortLabel, JoinPortHint, JoinPort);

            if (_isStarting)
            {
                ImGui.Text("ПОДКЛЮЧЕНИЕ... "u8);
            }
            else if (ImGui.Button("ПОДКЛЮЧИТЬСЯ К ЛОББИ ДРУГА"u8))
            {
                QueueLobbyJoin();
            }

            ImGui.Separator();
            ImGui.Text("ПУБЛИЧНЫЙ ОНЛАЙН"u8);
            ImGui.TextWrapped(
                "Это не публичный сервер и не Steam-аутентификация Starforge. Доступ к совместной комнате контролирует Porthole: " +
                "одобряй подключения только от знакомых игроков. Публичный онлайн и перенос сохранений в него пока отключены.");
            ImGui.Separator();
            ImGui.TextWrapped(_status);
        }
        ImGui.End();
    }

    private static void QueueLocalServer(bool hostLobby)
    {
        string playerName = PlayerName.ToString().Trim();
        if (!IsValidPlayerName(playerName))
        {
            _status = "Имя пилота должно содержать от 2 до 24 символов.";
            return;
        }

        try
        {
            SaveNickname(playerName);
            _pendingLocalServerRequest = new LocalServerLaunchRequest(playerName, hostLobby);
            _pendingLobbyJoinRequest = null;
            _isStarting = true;
            _status = hostLobby
                ? "Запуск локального лобби. Затем открой Porthole и предложи друзьям TCP 7777."
                : "Запуск локального сохранения...";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _status = $"Не удалось сохранить ник игрока: {exception.Message}";
        }
    }

    private static void QueueLobbyJoin()
    {
        string playerName = PlayerName.ToString().Trim();
        string host = JoinAddress.ToString().Trim();
        string portText = JoinPort.ToString().Trim();
        if (!IsValidPlayerName(playerName))
        {
            _status = "Имя пилота должно содержать от 2 до 24 символов.";
            return;
        }
        if (!IPAddress.TryParse(host, out IPAddress? address) || !IPAddress.IsLoopback(address))
        {
            _status = "Porthole должен предоставить локальный адрес, обычно 127.0.0.1.";
            return;
        }
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535)
        {
            _status = "Укажи корректный локальный TCP-порт от 1 до 65535.";
            return;
        }

        try
        {
            SaveNickname(playerName);
            _pendingLobbyJoinRequest = new LobbyJoinRequest(playerName, address.ToString(), port);
            _pendingLocalServerRequest = null;
            _isStarting = true;
            _status = $"Подключение к Porthole: {address}:{port}...";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _status = $"Не удалось сохранить ник игрока: {exception.Message}";
        }
    }

    private static bool IsValidPlayerName(string playerName) =>
        playerName.Length is >= 2 and <= 24 && !playerName.Any(char.IsControl);

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        _initialized = true;
        try
        {
            string nicknamePath = Path.Combine(
                LocalServerProcess.GetLocalSaveDirectory(),
                "online-nickname.txt");
            if (!File.Exists(nicknamePath))
                return;

            string saved = File.ReadAllText(nicknamePath).Trim();
            if (IsValidPlayerName(saved))
                PlayerName.SetValue(saved.AsSpan());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _status = $"Не удалось загрузить сохранённый ник: {exception.Message}";
        }
    }

    private static void SaveNickname(string nickname)
    {
        if (!IsValidPlayerName(nickname))
            throw new ArgumentException("Ник должен содержать от 2 до 24 символов.", nameof(nickname));

        string directory = LocalServerProcess.GetLocalSaveDirectory();
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string path = Path.Combine(directory, "online-nickname.txt");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(nickname);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
                UnixCreateMode = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : null
            };

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static bool TryCloseTopmostPanel() => false;

    public static bool TryTakeLocalServerRequest(out LocalServerLaunchRequest? request)
    {
        request = _pendingLocalServerRequest;
        _pendingLocalServerRequest = null;
        return request is not null;
    }

    public static bool TryTakeLobbyJoinRequest(out LobbyJoinRequest? request)
    {
        request = _pendingLobbyJoinRequest;
        _pendingLobbyJoinRequest = null;
        return request is not null;
    }

    public static void ReportLocalGameStarted(string playerName, bool hostingLobby = false)
    {
        _isStarting = false;
        _status = hostingLobby
            ? $"Лобби Starforge запущено. В Porthole предложи друзьям TCP-порт 7777. Пилот: {playerName}."
            : $"Соединение установлено. Имя пилота: {playerName}.";
    }

    public static void ReportLoginFailure(string message)
    {
        _isStarting = false;
        _status = $"Не удалось подключиться: {message}";
    }

    private static unsafe void DrawInput(byte[] label, byte[] hint, ImInputString value)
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
                default,
                0,
                null))
            {
                value.EvaluateLength();
            }
        }
    }
}
