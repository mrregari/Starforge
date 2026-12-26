using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace Starforge.Client;

/// <summary>Запрос продолжения локального сохранения.</summary>
public sealed record LocalServerLaunchRequest(string PlayerName);

/// <summary>Стартовое меню: локальное сохранение доступно без учётной записи.</summary>
public static class LoginMenuUi
{
    private static readonly ImInputString PlayerName = new(128, "Пилот"u8);
    private static readonly ImInputString OnlineNickname = new(128, ""u8);
    private static readonly byte[] PlayerNameLabel = "ИМЯ ПИЛОТА\0"u8.ToArray();
    private static readonly byte[] PlayerNameHint = "Пилот\0"u8.ToArray();
    private static readonly byte[] OnlineNicknameLabel = "НИК ДЛЯ ОНЛАЙНА\0"u8.ToArray();
    private static readonly byte[] OnlineNicknameHint = "Придумайте ник для сетевой игры\0"u8.ToArray();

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
                    _pendingLocalServerRequest = new LocalServerLaunchRequest(playerName);
                    _isStarting = true;
                    _status = "Запуск локального сохранения...";
                }
            }

            ImGui.Separator();
            ImGui.Text("СЕТЕВАЯ ИГРА"u8);
            ImGui.TextWrapped(
                "Единственный способ онлайн-авторизации будет через Steam. Пароль Starforge и отдельные аккаунты вводить не придётся.");
            DrawInput(OnlineNicknameLabel, OnlineNicknameHint, OnlineNickname);
            if (ImGui.Button("СОХРАНИТЬ НИК ДЛЯ ПУБЛИКАЦИИ"u8))
            {
                string nickname = OnlineNickname.ToString().Trim();
                if (nickname.Length is < 2 or > 24 || nickname.Any(char.IsControl))
                {
                    _status = "Для публикации локального сохранения в онлайне нужен ник длиной 2–24 символа.";
                }
                else
                {
                    try
                    {
                        string saveDirectory = LocalServerProcess.GetLocalSaveDirectory();
                        Directory.CreateDirectory(saveDirectory);
                        string nicknamePath = Path.Combine(saveDirectory, "online-nickname.txt");
                        File.WriteAllText(nicknamePath, nickname, new System.Text.UTF8Encoding(false));
                        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                            File.SetUnixFileMode(nicknamePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                        _status = $"Ник «{nickname}» сохранён для будущей публикации. Онлайн станет доступен после подключения Steamworks.";
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _status = $"Не удалось сохранить ник: {exception.Message}";
                    }
                }
            }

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
                OnlineNickname.SetValue(saved.AsSpan());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _status = $"Не удалось загрузить сохранённый ник: {exception.Message}";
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
