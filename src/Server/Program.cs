using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Engine;
using GameShared.Content;
using GameShared.Networking;
using GameShared.World;
using Starforge.Server.Networking;
using Starforge.Server.Security;
using Starforge.Server.World;
using Starforge.Server.Debugging;

var content = ContentLoader.Load();
Console.WriteLine($"Сервер использует контент SHA-256: {content.Hash}");

string? configuredDataDirectory = Environment.GetEnvironmentVariable("STARFORGE_DATA_DIR");
string dataDirectory = string.IsNullOrWhiteSpace(configuredDataDirectory)
    ? GetDefaultDataDirectory()
    : Path.GetFullPath(configuredDataDirectory);
Directory.CreateDirectory(dataDirectory);
Console.WriteLine($"Локальные данные сервера: {dataDirectory}");

// Публичный сервер может автоматически получать и обновлять доверенный CA-сертификат через ACME.
// Для закрытого localhost/LAN сервера без публичного DNS используется OPAQUE-пароль доступа.
AcmeTlsOptions? acmeOptions = AcmeTlsOptions.FromEnvironment();
using var tlsCertificateProvider = new TlsServerCertificateProvider(
    dataDirectory,
    allowExpiredForRenewal: acmeOptions is not null,
    legacyPfxPath: Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PATH"),
    legacyPfxPassword: Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PASSWORD"));

AcmeCertificateManager? acmeCertificateManager = null;
using var acmeRenewalCancellation = new CancellationTokenSource();
Task? acmeRenewalTask = null;

if (acmeOptions is not null)
{
    acmeCertificateManager = new AcmeCertificateManager(dataDirectory, acmeOptions, tlsCertificateProvider);
    await acmeCertificateManager.InitializeAsync();
    Console.WriteLine($"TLS ACME включён для {acmeOptions.Domain}. " +
        $"Сертификат действует до {tlsCertificateProvider.CurrentCertificate.NotAfter.ToUniversalTime():u}.");
    acmeRenewalTask = acmeCertificateManager.RunRenewalLoopAsync(acmeRenewalCancellation.Token);
}
else
{
    Console.WriteLine("TLS локального сервера включён. Для закрытого доступа задайте STARFORGE_SERVER_ACCESS_PASSWORD.");
}

string identityRegistryPath = Environment.GetEnvironmentVariable("STARFORGE_PLAYER_REGISTRY_PATH")
    ?? Path.Combine(dataDirectory, "players", "identity-registry.json");
var identityRegistry = new PlayerIdentityRegistry(identityRegistryPath);
string accountRegistryPath = Path.Combine(dataDirectory, "players", "accounts.json");
var accountRegistry = new PlayerAccountRegistry(accountRegistryPath);
Console.WriteLine($"Реестр ключей устройств: {identityRegistryPath}");
Console.WriteLine($"Реестр учётных записей: {accountRegistryPath}");

string? serverAccessPassword = Environment.GetEnvironmentVariable("STARFORGE_SERVER_ACCESS_PASSWORD");
if (args.Contains("--prompt-access-password", StringComparer.Ordinal))
    serverAccessPassword = ReadServerAccessPassword();

ServerAccessPasswordService? serverAccessPasswordService =
    string.IsNullOrEmpty(serverAccessPassword)
        ? null
        : ServerAccessPasswordService.CreateOrLoad(dataDirectory, serverAccessPassword);

Console.WriteLine(
    serverAccessPasswordService is null
        ? "Пароль доступа к серверу отключён: клиентам требуется доверенный TLS-сертификат (CA)."
        : "Включён закрытый доступ: пароль проверяется через OPAQUE, отпечаток TLS-сертификата не требуется.");

IReadOnlySet<Guid> developerPlayerIds;
try
{
    developerPlayerIds = DeveloperAccessList.Parse(
        Environment.GetEnvironmentVariable(DeveloperAccessList.EnvironmentVariableName));
}
catch (FormatException exception)
{
    throw new InvalidOperationException(
        $"Некорректное значение {DeveloperAccessList.EnvironmentVariableName}: {exception.Message}",
        exception);
}
bool allowAllDeveloperCommands = string.Equals(
    Environment.GetEnvironmentVariable("STARFORGE_DEVELOPER_ALLOW_ALL"),
    "true",
    StringComparison.OrdinalIgnoreCase);
Console.WriteLine(
    allowAllDeveloperCommands
        ? "Developer-команды разрешены локальному одиночному серверу."
        : developerPlayerIds.Count == 0
            ? "Developer-команды отключены: список PlayerId пуст."
            : $"Developer-доступ выдан для {developerPlayerIds.Count} PlayerId.");

// Ключи независимы. Старые переменные окружения при первом запуске переносятся
// в закрытый каталог keys; если сохранения существуют без ключа, запуск прекращается.
var secretStore = new ServerSecretStore(dataDirectory);
string sectorDirectory = Path.Combine(dataDirectory, "sectors");
string builderDirectory = Path.Combine(dataDirectory, "builders");

byte[] worldSaveKey = secretStore.LoadOrCreateKey(
    "world-save.key",
    SectorSaveKey.EnvironmentVariableName,
    "секторов",
    ServerSecretStore.HasEncryptedFiles(sectorDirectory, "*.sfsave"));
FileSectorSnapshotStore snapshotStore;
try
{
    snapshotStore = new FileSectorSnapshotStore(sectorDirectory, worldSaveKey);
}
finally
{
    CryptographicOperations.ZeroMemory(worldSaveKey);
}

byte[] builderSaveKey = secretStore.LoadOrCreateKey(
    "builder-save.key",
    FileBuilderRoomStore.EnvironmentVariableName,
    "личных Builder-комнат",
    ServerSecretStore.HasEncryptedFiles(builderDirectory, "*.sfbuilder"));
FileBuilderRoomStore builderRoomStore;
try
{
    builderRoomStore = new FileBuilderRoomStore(builderDirectory, builderSaveKey);
}
finally
{
    CryptographicOperations.ZeroMemory(builderSaveKey);
}

// Dedicated server слушает все интерфейсы по умолчанию. Встроенный локальный сервер
// задаёт 127.0.0.1 и свободный порт через окружение.
IPAddress bindAddress = IPAddress.Parse(
    Environment.GetEnvironmentVariable("STARFORGE_SERVER_BIND_ADDRESS") ?? IPAddress.Any.ToString());
int serverPort = ReadServerPort(Environment.GetEnvironmentVariable("STARFORGE_SERVER_PORT"));

 // Фабрика создаёт отдельную стартовую конструкцию для каждого вошедшего в песочницу игрока.
var networkServer = new TcpGameServer(
    bindAddress,
    serverPort,
    content,
    () => StarterShipFactory.Create(content.Blocks),
    GalaxyRegistry.CreateDevelopmentRegistry(),
    identityRegistry,
    accountRegistry,
    snapshotStore,
    tlsCertificateProvider.CurrentCertificate,
    builderRoomStore,
    tlsCertificateContextProvider: () => tlsCertificateProvider.CurrentContext,
    developerPlayerIds: developerPlayerIds,
    serverAccessPasswordService: serverAccessPasswordService,
    allowAllDeveloperCommands: allowAllDeveloperCommands);
networkServer.Start();

var loop = new FixedStepLoop();
var sw = Stopwatch.StartNew();
double last = 0;
using var shutdownSignal = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdownSignal.Cancel();
};

Task consoleControlTask = MonitorConsoleCommandsAsync(shutdownSignal);
Task? parentMonitorTask = null;
string? parentProcessValue = Environment.GetEnvironmentVariable("STARFORGE_PARENT_PROCESS_ID");
if (int.TryParse(parentProcessValue, out int parentProcessId) && parentProcessId > 0)
    parentMonitorTask = MonitorParentProcessAsync(parentProcessId, shutdownSignal);

Console.WriteLine($"Сервер запущен на {networkServer.LocalEndpoint}. Остановка: Ctrl+C или команда shutdown.");

while (!shutdownSignal.IsCancellationRequested)
{
    double now = sw.Elapsed.TotalSeconds;
    loop.Advance(now - last, step =>
    {
        networkServer.Update((float)step);
        if (loop.Tick % 600 == 0)
            Console.WriteLine($"server tick {loop.Tick}");
    });
    last = now;
    Thread.Sleep(1);
}

Console.WriteLine("Остановка сервера: сохранение мира...");
shutdownSignal.Cancel();
try { await consoleControlTask; }
catch (OperationCanceledException) { }
if (parentMonitorTask is not null)
{
    try { await parentMonitorTask; }
    catch (OperationCanceledException) { }
}
acmeRenewalCancellation.Cancel();
if (acmeRenewalTask is not null)
{
    try { await acmeRenewalTask; }
    catch (OperationCanceledException) { }
}
await networkServer.DisposeAsync();
snapshotStore.Dispose();
builderRoomStore.Dispose();

static string GetDefaultDataDirectory()
{
    string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (string.IsNullOrWhiteSpace(localData))
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
            throw new InvalidOperationException("Не удалось определить пользовательский каталог для данных Starforge.");
        localData = Path.Combine(profile, ".local", "share");
    }

    string target = Path.Combine(localData, "Starforge", "Server");
    string legacy = Path.Combine(AppContext.BaseDirectory, "data");

    // Старые версии сохраняли мир в data рядом с исполняемым файлом.
    // Переносим этот каталог целиком, не перезаписывая данные и ключи.
    if (Directory.Exists(legacy) && !string.Equals(
        Path.GetFullPath(legacy), Path.GetFullPath(target), StringComparison.Ordinal))
    {
        bool legacyHasData = Directory.EnumerateFileSystemEntries(legacy).Any();
        bool targetExists = Directory.Exists(target);
        bool targetHasData = targetExists && Directory.EnumerateFileSystemEntries(target).Any();

        if (legacyHasData && !targetHasData)
        {
            if (targetExists)
                Directory.Delete(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(legacy, target);
            Console.WriteLine($"Старый каталог данных перенесён: {legacy} -> {target}");
        }
        else if (legacyHasData && targetHasData)
        {
            throw new InvalidOperationException(
                $"Найдены два непустых каталога данных Starforge: «{legacy}» и «{target}». " +
                "Сервер остановлен, чтобы не выбрать один мир/набор ключей автоматически. " +
                "Укажите нужный каталог через STARFORGE_DATA_DIR или объедините данные вручную.");
        }
    }

    return target;
}
 
static int ReadServerPort(string? configuredPort)
{
    if (string.IsNullOrWhiteSpace(configuredPort))
        return 7777;
    if (!int.TryParse(configuredPort, out int port) || port is < 1 or > 65535)
        throw new InvalidOperationException("STARFORGE_SERVER_PORT должен быть числом от 1 до 65535.");
    return port;
}

static string? ReadServerAccessPassword()
{
    if (Console.IsInputRedirected || Console.IsOutputRedirected)
        throw new InvalidOperationException(
            "Нельзя запросить пароль в перенаправленном терминале. Укажите STARFORGE_SERVER_ACCESS_PASSWORD.");

    Console.WriteLine("Пароль доступа к закрытому серверу (Enter — публичный сервер):");
    var password = new System.Text.StringBuilder(128);
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            break;
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (password.Length > 0)
            {
                password.Length--;
                Console.Write("\b \b");
            }
            continue;
        }

        if (!char.IsControl(key.KeyChar) && password.Length < 128)
        {
            password.Append(key.KeyChar);
            Console.Write('*');
        }
    }

    if (password.Length == 0)
        return null;
    if (password.Length < 10)
        throw new InvalidOperationException("Пароль доступа должен содержать от 10 до 128 символов.");
    return password.ToString();
}

static async Task MonitorConsoleCommandsAsync(CancellationTokenSource shutdown)
{
    try
    {
        while (!shutdown.IsCancellationRequested)
        {
            string? command = await Console.In.ReadLineAsync(shutdown.Token);
            if (command is null)
                return;
            if (string.Equals(command.Trim(), "shutdown", StringComparison.OrdinalIgnoreCase))
            {
                shutdown.Cancel();
                return;
            }
        }
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
}

static async Task MonitorParentProcessAsync(int parentProcessId, CancellationTokenSource shutdown)
{
    try
    {
        using Process parent = Process.GetProcessById(parentProcessId);
        await parent.WaitForExitAsync(shutdown.Token);
        shutdown.Cancel();
    }
    catch (ArgumentException)
    {
        shutdown.Cancel();
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
}
