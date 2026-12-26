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
using Starforge.Server.Diagnostics;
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
Console.WriteLine(
    developerPlayerIds.Count == 0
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

// Фабрика создаёт отдельную стартовую конструкцию для каждого вошедшего в песочницу игрока.
string? configuredBindAddress = Environment.GetEnvironmentVariable("STARFORGE_BIND_ADDRESS");
IPAddress bindAddress = string.IsNullOrWhiteSpace(configuredBindAddress)
    ? IPAddress.Any
    : IPAddress.Parse(configuredBindAddress);

bool localOfflineMode = string.Equals(
    Environment.GetEnvironmentVariable("STARFORGE_LOCAL_OFFLINE"), "1", StringComparison.Ordinal);
Guid localOfflinePlayerId = Guid.Empty;
if (localOfflineMode)
{
    if (!IPAddress.IsLoopback(bindAddress))
        throw new InvalidOperationException("Локальный offline-сервер обязан слушать только loopback.");

    string? configuredLocalPlayerId = Environment.GetEnvironmentVariable("STARFORGE_LOCAL_PLAYER_ID");
    if (!Guid.TryParse(configuredLocalPlayerId, out localOfflinePlayerId) || localOfflinePlayerId == Guid.Empty)
        throw new InvalidOperationException("Для локального сохранения требуется корректный STARFORGE_LOCAL_PLAYER_ID.");

    if (serverAccessPasswordService is not null)
        throw new InvalidOperationException("Локальный offline-сервер не должен использовать пароль доступа.");

    Console.WriteLine($"Режим одиночного сохранения: offline, PlayerId={localOfflinePlayerId}.");
}

var networkServer = new TcpGameServer(
    bindAddress,
    7777,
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
    allowLocalArenaCollisionToggle: IPAddress.IsLoopback(bindAddress)
        && string.Equals(Environment.GetEnvironmentVariable("STARFORGE_ALLOW_LOCAL_ARENA_TOGGLE"), "1", StringComparison.Ordinal),
    allowLocalOfflineConnections: localOfflineMode,
    localOfflinePlayerId: localOfflinePlayerId);
networkServer.Start();

var loop = new FixedStepLoop();
var sw = Stopwatch.StartNew();
double last = 0;
using var shutdown = new CancellationTokenSource();
bool parentControlEnabled = string.Equals(
    Environment.GetEnvironmentVariable("STARFORGE_PARENT_CONTROL"), "1", StringComparison.Ordinal);
Task? parentControlTask = parentControlEnabled
    ? Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                string? command = await Console.In.ReadLineAsync(shutdown.Token);
                if (command is null || command.Trim().Equals("shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    shutdown.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (IOException exception)
        {
            Console.Error.WriteLine($"Канал управления локальным сервером закрыт: {exception.Message}");
            shutdown.Cancel();
        }
    })
    : null;

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

Console.WriteLine("Сервер запущен. Остановка: Ctrl+C" +
    (parentControlEnabled ? " или команда управляющего процесса." : string.Empty));

var tickProfiler = new ServerTickProfiler(report =>
{
    Console.WriteLine(string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"[perf] ticks={report.FirstTick}-{report.LastTick} clients={report.ConnectedClients} sectors={report.ActiveSectors}/{report.LoadedSectors} update_ms p50/p95/p99/max={report.P50Milliseconds:F2}/{report.P95Milliseconds:F2}/{report.P99Milliseconds:F2}/{report.MaximumMilliseconds:F2} over_16.67ms={report.OverBudgetTicks}/{report.SampleCount} alloc_avg={report.AverageAllocatedBytesPerTick / 1024d:F1} KiB/tick physics_avg bodies={report.AverageDynamicBodies:F1} broadphase_checks={report.AverageBroadphaseCandidateChecks:F1} pairs={report.AverageBroadphasePairs:F1} narrowphase={report.AverageNarrowphaseTests:F1} contacts={report.AverageResolvedContacts:F1} swept={report.AverageSweptContacts:F1}"));
});

while (!shutdown.IsCancellationRequested)
{
    double now = sw.Elapsed.TotalSeconds;
    loop.Advance(now - last, step =>
    {
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long startedAt = Stopwatch.GetTimestamp();

        networkServer.Update((float)step);

        long elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        tickProfiler.Record(
            elapsedTicks,
            allocatedBytes,
            loop.Tick + 1,
            networkServer.ConnectedClientCount,
            networkServer.ActiveSectorRuntimeCount,
            networkServer.LoadedSectorRuntimeCount,
            networkServer.LastDynamicCollisionMetrics);
    });
    last = now;
    Thread.Sleep(1);
}

if (parentControlTask is not null)
    await parentControlTask;

Console.WriteLine("Сервер остановлен.");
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
