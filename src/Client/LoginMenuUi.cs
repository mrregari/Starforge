using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace Starforge.Client;

/// <summary>Запрос продолжения локального сохранения.</summary>
public sealed record LocalServerLaunchRequest(string PlayerName);

/// <summary>Стартовое меню: локальное сохранение доступно без учётной записи.</summary>
public static class LoginMenuUi
{
    private static readonly ImInputString PlayerName = new(128, "Пилот"u8);
    private static readonly byte[] PlayerNameLabel = "НИК ИГРОКА\0"u8.ToArray();
    private static readonly byte[] PlayerNameHint = "Введите ник пилота\0"u8.ToArray();

    private static LocalServerLaunchRequest? _pendingLocalServerRequest;
    private static bool _isStarting;
    private static bool _initialized;
    private static string _status = "Локальное сохранение хранится на этом устройстве и загружается автоматически.";

    public static void Draw(int viewportWidth, int viewportHeight)
    {
        EnsureInitialized();
        float width = Math.Min(700, Math.Max(500, viewportWidth - 48));
        float height = Math.Min(520, Math.Max(420, viewportHeight - 48));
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

            if (_isStarting)
            {
                ImGui.Text("ЗАГРУЗКА ЛОКАЛЬНОГО СОХРАНЕНИЯ..."u8);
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
                        _pendingLocalServerRequest = new LocalServerLaunchRequest(playerName);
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

    public static void ReportLocalGameStarted(string playerName)
    {
        _isStarting = false;
        _status = $"Локальное сохранение загружено. Имя пилота: {playerName}. Автосохранение включено.";
    }

    public static void ReportLoginFailure(string message)
    {
        _isStarting = false;
        _status = $"Не удалось запустить локальное сохранение: {message}";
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
