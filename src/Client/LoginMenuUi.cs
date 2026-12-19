using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using GameShared.Security;

namespace Starforge.Client;

/// <summary>
/// Стартовый лаунчер. Каждый локальный профиль запускается в отдельном процессе
/// со своим ключом и, следовательно, отдельным серверным PlayerId.
/// </summary>
public static class LoginMenuUi
{
    private static readonly PlayerProfileStore Profiles = new();
    private static readonly ImInputString Host = new(256, "127.0.0.1"u8);
    private static readonly ImInputString NewProfileName = new(128, "Новый пилот"u8);
    private static readonly Dictionary<Guid, Process> RunningInstances = [];

    private static readonly byte[] HostLabel = "АДРЕС СЕРВЕРА\0"u8.ToArray();
    private static readonly byte[] HostHint = "127.0.0.1 или game.example.net\0"u8.ToArray();
    private static readonly byte[] ProfileNameLabel = "ИМЯ НОВОГО ПРОФИЛЯ\0"u8.ToArray();
    private static readonly byte[] ProfileNameHint = "Например, Основной пилот\0"u8.ToArray();

    private static Guid _selectedProfileId;
    private static int _port = 7777;
    private static string _status = "Локальные профили хранят отдельные ключи. Сервер регистрирует открытый ключ при первом входе.";
    private static bool _initialized;

    public static void Draw(int viewportWidth, int viewportHeight)
    {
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
            ImGui.Text($"ПРОФИЛИ ({Profiles.GetProfiles().Count})");
            ImGui.TextWrapped(
                "У каждого профиля своя криптографическая личность и свой PlayerId. " +
                "Закрытые ключи остаются на этом устройстве.");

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
                "Сервер получает только открытый ключ. Передачи закрытого ключа на сервер нет. " +
                "Для входа с другого устройства потребуется отдельная процедура привязки/переноса личности.");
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

        if (_port is < 1 or > 65535)
            throw new InvalidOperationException("Порт должен быть от 1 до 65535.");

        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить исполняемый файл клиента.");

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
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

        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Операционная система не запустила новый процесс клиента.");

        RunningInstances[profile.Id] = process;
        _status = $"Клиент профиля «{profile.Name}» запущен отдельным процессом.";
    }
}
