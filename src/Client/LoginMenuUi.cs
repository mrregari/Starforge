using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace Starforge.Client;

/// <summary>Запрос продолжения локального сохранения.</summary>
public sealed record LocalServerLaunchRequest(string PlayerName, bool AllowInvitedPlayers = false);
public sealed record LocalGuestConnectRequest(string PlayerName, int Port);

/// <summary>Стартовое меню: локальное сохранение доступно без учётной записи.</summary>
public static class LoginMenuUi
{
    private static readonly ImInputString PlayerName = new(128, "Пилот"u8);
    private static readonly byte[] PlayerNameLabel = "НИК ИГРОКА\0"u8.ToArray();
    private static readonly byte[] PlayerNameHint = "Введите ник пилота\0"u8.ToArray();
    private static readonly byte[] PortholePortLabel = "ЛОКАЛЬНЫЙ TCP-ПОРТ PORTHOLE\0"u8.ToArray();
    private static readonly byte[] PortholePortHint = "например, 7777\0"u8.ToArray();
    private static readonly ImInputString PortholePort = new(8, "7777"u8);

    private static LocalServerLaunchRequest? _pendingLocalServerRequest;
    private static LocalGuestConnectRequest? _pendingGuestConnectRequest;
    private static bool _allowInvitedPlayers;
    private static bool _isStarting;
    private static bool _initialized;
    private static string _status = "Локальное сохранение хранится на этом устройстве и загружается автоматически.";

    public static void Draw(int viewportWidth, int viewportHeight)
    {
        EnsureInitialized();
        float width = Math.Min(700, Math.Max(500, viewportWidth - 48));
        float height = Math.Min(650, Math.Max(520, viewportHeight - 48));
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
                "Продолжить локальное сохранение. Сервер запускается только на этом компьютере; " +
                "вход, аккаунт и пароль не требуются. Мир и строительная комната сохраняются автоматически.");
            DrawInput(PlayerNameLabel, PlayerNameHint, PlayerName);
            ImGui.Checkbox("РАЗРЕШИТЬ ПРИСОЕДИНЕНИЕ ДРУЗЕЙ ЧЕРЕЗ PORTHOLE"u8, ref _allowInvitedPlayers);
            if (_allowInvitedPlayers)
            {
                ImGui.TextWrapped(
                    "После запуска расшарьте в Porthole только TCP-порт 7777. " +
                    "Лобби: вы и не более 7 гостей. Ник не защищён паролем — делитесь портом только с доверенными игроками. " +
                    "Друг подключится через локальный порт, который Porthole откроет у него. " +
                    "Не открывайте этот порт напрямую в публичный интернет.");
            }

            if (_isStarting)
            {
                ImGui.Text("ПОДКЛЮЧЕНИЕ К ИГРЕ..."u8);
            }
            else if (ImGui.Button("ПРОДОЛЖИТЬ ЛОКАЛЬНОЕ СОХРАНЕНИЕ"u8))
            {
                string playerName = PlayerName.ToString().Trim();
                if (playerName.Length is < 2 or > 24 || playerName.Any(char.IsControl))
                {
                    _status = "Имя пилота должно содержать от 2 до 24 символов.";
                }
                else
                {
                    try
                    {
                        SaveNickname(playerName);
                        _pendingLocalServerRequest = new LocalServerLaunchRequest(playerName, _allowInvitedPlayers);
                        _isStarting = true;
                        _status = "Запуск локального сохранения...";
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _status = $"Не удалось сохранить ник игрока: {exception.Message}";
                    }
                }
            }

            ImGui.Separator();
            ImGui.Text("ПРИСОЕДИНИТЬСЯ К ДРУГУ ЧЕРЕЗ PORTHOLE"u8);
            ImGui.TextWrapped(
                "Присоединяйтесь только к приглашению доверенного хоста. Введите локальный порт, который Porthole открыл на этом компьютере (не публичный адрес хоста). " +
                "Ник не является паролем: доступ к порту позволяет использовать любую гостевую личность. " +
                "Обеим сторонам нужна одна редакция Porthole; Steam и Standalone между собой несовместимы.");
            DrawInput(PortholePortLabel, PortholePortHint, PortholePort);
            if (!_isStarting && ImGui.Button("ПОДКЛЮЧИТЬСЯ К ДРУГУ"u8))
            {
                string playerName = PlayerName.ToString().Trim();
                string portText = PortholePort.ToString().Trim();
                if (playerName.Length is < 2 or > 24 || playerName.Any(char.IsControl))
                {
                    _status = "Имя пилота должно содержать от 2 до 24 символов.";
                }
                else if (!int.TryParse(
                    portText,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int port) || port is < 1 or > 65535)
                {
                    _status = "Укажите локальный TCP-порт Porthole от 1 до 65535.";
                }
                else
                {
                    _pendingGuestConnectRequest = new LocalGuestConnectRequest(playerName, port);
                    _isStarting = true;
                    _status = "Подключение к приглашённой игре через Porthole...";
                }
            }

            ImGui.Separator();
            ImGui.Text("ПУБЛИКАЦИЯ В ОНЛАЙН"u8);
            ImGui.TextWrapped(
                "Для будущей публикации локального сохранения будет использован этот же ник. Удалённая игра будет доступна только через Steam. Пока Steamworks ticket validation не подключена, внешние серверы закрыты.");

            ImGui.Separator();
            ImGui.TextWrapped(_status);
        }
        ImGui.End();
    }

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
            if (saved.Length is >= 2 and <= 24 && !saved.Any(char.IsControl))
                PlayerName.SetValue(saved.AsSpan());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _status = $"Не удалось загрузить сохранённый ник: {exception.Message}";
        }
    }

    private static void SaveNickname(string nickname)
    {
        if (nickname.Length is < 2 or > 24 || nickname.Any(char.IsControl))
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

    public static bool TryTakeLocalGuestConnectRequest(out LocalGuestConnectRequest? request)
    {
        request = _pendingGuestConnectRequest;
        _pendingGuestConnectRequest = null;
        return request is not null;
    }

    public static void ReportLocalGameStarted(string playerName)
    {
        _isStarting = false;
        _status = $"Локальное сохранение загружено. Имя пилота: {playerName}. Автосохранение включено.";
    }

    public static void ReportGuestGameStarted(string playerName)
    {
        _isStarting = false;
        _status = $"Подключено к приглашённой игре через Porthole. Имя пилота: {playerName}.";
    }

    public static void ReportLoginFailure(string message)
    {
        _isStarting = false;
        _status = $"Не удалось подключиться к игре: {message}";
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
