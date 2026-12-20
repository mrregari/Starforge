using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Authentication;
using System.Text.Json;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using GameShared.Security;
using GameShared.Networking;

namespace Starforge.Client;

/// <summary>
/// Стартовый лаунчер. Каждый локальный профиль запускается в отдельном процессе
/// со своим ключом и, следовательно, отдельным серверным PlayerId.
/// </summary>
public static class LoginMenuUi
{
    private static readonly PlayerProfileStore Profiles = new();
    private static readonly ImInputString Host = new(256, "127.0.0.1"u8);
    private static readonly ImInputString AccountName = new(128, ""u8);
    private static readonly ImInputString AccountPassword = new(512, ""u8);
    private static readonly ImInputString ServerFingerprint = new(192, ""u8);
    private static readonly ImInputString NewProfileName = new(128, "Новый пилот"u8);
    private static readonly Dictionary<Guid, Process> RunningInstances = [];
    private static readonly ConcurrentQueue<string> ClientAuthStatusMessages = new();

    private static readonly byte[] HostLabel = "АДРЕС СЕРВЕРА\0"u8.ToArray();
    private static readonly byte[] HostHint = "127.0.0.1 или game.example.net\0"u8.ToArray();
    private static readonly byte[] AccountNameLabel = "ИМЯ АККАУНТА\0"u8.ToArray();
    private static readonly byte[] AccountNameHint = "Например, pilot_01\0"u8.ToArray();
    private static readonly byte[] AccountPasswordLabel = "ПАРОЛЬ\0"u8.ToArray();
    private static readonly byte[] AccountPasswordHint = "Пароль учётной записи\0"u8.ToArray();
    private static readonly byte[] FingerprintLabel = "TLS SHA-256 ОТПЕЧАТОК (ПРИ ПЕРВОМ ВХОДЕ/СМЕНЕ)\0"u8.ToArray();
    private static readonly byte[] FingerprintHint = "Вставьте отпечаток из консоли сервера\0"u8.ToArray();
    private static readonly byte[] ProfileNameLabel = "ИМЯ ЛОКАЛЬНОГО ПРОФИЛЯ\0"u8.ToArray();
    private static readonly byte[] ProfileNameHint = "Например, Основной пилот\0"u8.ToArray();

    private static Guid _selectedProfileId;
    private static int _port = 7777;
    private static bool _registerAccount;
    private static string _status = "Введите учётную запись сервера. Локальный профиль хранит ключ устройства, но не заменяет пароль.";
    private static bool _initialized;

    public static void Draw(int viewportWidth, int viewportHeight)
    {
        while (ClientAuthStatusMessages.TryDequeue(out string? message))
            _status = message;

        EnsureInitialized();
        CleanupExitedProcesses();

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
            DrawInput(FingerprintLabel, FingerprintHint, ServerFingerprint);
            ImGui.Checkbox("РЕГИСТРАЦИЯ НОВОЙ УЧЁТНОЙ ЗАПИСИ"u8, ref _registerAccount);
            ImGui.TextWrapped("Для регистрации нужен пароль от 10 до 128 символов. При обычном входе выберите существующий аккаунт.");
            ImGui.TextWrapped("Для локального self-signed TLS при первом подключении или смене сертификата вставьте отпечаток SHA-256 из консоли сервера. Для публичного сертификата оставьте поле пустым.");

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
                bool running = IsRunning(profile.Id);
                string marker = selected ? "> " : "  ";
                string state = running ? "  [ЗАПУЩЕН]" : string.Empty;
                if (ImGui.Button($"{marker}{profile.Name}{state}##profile-{profile.Id:N}"))
                    _selectedProfileId = profile.Id;
            }

            PlayerProfile? selectedProfile = profiles.FirstOrDefault(profile => profile.Id == _selectedProfileId);
            ImGui.Separator();
            ImGui.Text("СОЗДАНИЕ ПРОФИЛЯ"u8);
            DrawInput(ProfileNameLabel, ProfileNameHint, NewProfileName);
            if (ImGui.Button("СОЗДАТЬ ПРОФИЛЬ"u8))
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
                bool running = IsRunning(selectedProfile.Id);
                if (running)
                {
                    ImGui.Text("Этот профиль уже запущен. Для второго входа выберите другой профиль.");
                }
                else if (ImGui.Button("ЗАПУСТИТЬ КЛИЕНТ"u8))
                {
                    try
                    {
                        LaunchClient(selectedProfile);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                    {
                        _status = $"Не удалось запустить клиент: {exception.Message}";
                    }
                }

                if (!running && profiles.Length > 1 && ImGui.Button("УДАЛИТЬ ПРОФИЛЬ"u8))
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
                "При первом подключении сверяйте SHA-256 отпечаток TLS-сертификата с консолью сервера. " +
                "После этого подтверждённый отпечаток используется всеми профилями для этого адреса.");
            ImGui.TextWrapped(
                "Пароль передаётся только внутри проверенного TLS-соединения; сервер хранит PBKDF2-хэш и соль. Закрытый ключ устройства не покидает устройство. " +
                "На другом устройстве используйте тот же аккаунт: новый ключ будет привязан после проверки пароля.");
        }
        ImGui.End();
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

    private static bool IsRunning(Guid profileId)
    {
        if (!RunningInstances.TryGetValue(profileId, out Process? process))
            return false;

        try
        {
            if (!process.HasExited)
                return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }

        process.Dispose();
        RunningInstances.Remove(profileId);
        return false;
    }

    private static void CleanupExitedProcesses()
    {
        foreach (Guid profileId in RunningInstances.Keys.ToArray())
            _ = IsRunning(profileId);
    }

    private static void LaunchClient(PlayerProfile profile)
    {
        string host = Host.ToString().Trim();
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Введите корректное DNS-имя или IP-адрес сервера.");

        string accountName = AccountName.ToString().Trim();
        string accountPassword = AccountPassword.ToString();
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

        string suppliedFingerprint = ServerFingerprint.ToString().Trim();
        if (suppliedFingerprint.Length > 0)
        {
            try
            {
                _ = new ServerCertificatePinStore().TrustFromTrustedChannel(host, _port, suppliedFingerprint);
                ServerFingerprint.SetValue(string.Empty.AsSpan());
            }
            catch (Exception exception) when (exception is AuthenticationException or ArgumentException or IOException)
            {
                throw new InvalidOperationException($"TLS-отпечаток не принят: {exception.Message}");
            }
        }

        if (_port is < 1 or > 65535)
            throw new InvalidOperationException("Порт должен быть от 1 до 65535.");

        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить исполняемый файл клиента.");

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.CurrentDirectory
        };

        // При запуске через dotnet run повторно запускаем текущую сборку, а не сам CLI-хост.
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string assemblyPath = Assembly.GetEntryAssembly()?.Location
                ?? throw new InvalidOperationException("Не удалось определить сборку клиента.");
            startInfo.ArgumentList.Add(assemblyPath);
        }

        startInfo.ArgumentList.Add("--connect");
        startInfo.ArgumentList.Add(host);
        startInfo.ArgumentList.Add(_port.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--profile");
        startInfo.ArgumentList.Add(profile.Id.ToString("D"));
        startInfo.ArgumentList.Add("--auth-stdin");

        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Операционная система не запустила новый процесс клиента.");

        try
        {
            process.OutputDataReceived += (_, eventArgs) => QueueClientAuthStatus(eventArgs.Data);
            process.ErrorDataReceived += (_, eventArgs) => QueueClientAuthStatus(eventArgs.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Пароль не попадает в аргументы командной строки или переменные окружения.
            // Он передаётся дочернему процессу один раз через приватный анонимный stdin pipe.
            using (StreamWriter input = process.StandardInput)
            {
                string payload = JsonSerializer.Serialize(
                    new ClientLoginCredentials(accountName, accountPassword, _registerAccount),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                input.WriteLine(payload);
                input.Flush();
            }
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            process.Dispose();
            throw;
        }

        RunningInstances[profile.Id] = process;
        AccountPassword.SetValue(string.Empty.AsSpan());
        bool wasRegistration = _registerAccount;
        _registerAccount = false;
        _status = wasRegistration
            ? $"Клиент профиля «{profile.Name}» запущен: регистрация аккаунта «{accountName}»."
            : $"Клиент профиля «{profile.Name}» запущен: вход в аккаунт «{accountName}».";
    }

    /// <summary>Показывает в лаунчере только результат серверной аутентификации, не весь debug-лог.</summary>
    private static void QueueClientAuthStatus(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        if (line.StartsWith("Авторизация успешна:", StringComparison.Ordinal)
            || line.StartsWith("Ошибка входа:", StringComparison.Ordinal))
        {
            ClientAuthStatusMessages.Enqueue(line.Trim());
        }
    }
}
