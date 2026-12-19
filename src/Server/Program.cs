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

var content = ContentLoader.Load();
Console.WriteLine($"Сервер использует контент SHA-256: {content.Hash}");

string? configuredDataDirectory = Environment.GetEnvironmentVariable("STARFORGE_DATA_DIR");
string dataDirectory = string.IsNullOrWhiteSpace(configuredDataDirectory)
    ? GetDefaultDataDirectory()
    : Path.GetFullPath(configuredDataDirectory);
Directory.CreateDirectory(dataDirectory);
Console.WriteLine($"Локальные данные сервера: {dataDirectory}");

// Старый PFX можно перенести без смены сертификата. После первого запуска эти две
// переменные больше не требуются: сертификат и закрытый ключ сохраняются локально.
string? legacyCertificatePath = Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PATH");
string? legacyCertificatePassword = Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PASSWORD");
using X509Certificate2 tlsCertificate = TlsServerCertificateStore.LoadOrCreate(
    dataDirectory,
    legacyCertificatePath,
    legacyCertificatePassword);
string tlsFingerprint = CertificatePin.Compute(tlsCertificate);
Console.WriteLine($"TLS включён автоматически. SHA-256 отпечаток для первого доверия: {tlsFingerprint}");

string identityRegistryPath = Environment.GetEnvironmentVariable("STARFORGE_PLAYER_REGISTRY_PATH")
    ?? Path.Combine(dataDirectory, "players", "identity-registry.json");
var identityRegistry = new PlayerIdentityRegistry(identityRegistryPath);
Console.WriteLine($"Реестр PlayerId: {identityRegistryPath}");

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
var networkServer = new TcpGameServer(
    IPAddress.Any,
    7777,
    content,
    () => StarterShipFactory.Create(content.Blocks),
    GalaxyRegistry.CreateDevelopmentRegistry(),
    identityRegistry,
    snapshotStore,
    tlsCertificate,
    builderRoomStore);
networkServer.Start();

var loop = new FixedStepLoop();
var sw = Stopwatch.StartNew();
double last = 0;
bool running = true;

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    running = false;
};

Console.WriteLine("Сервер запущен. Остановка: Ctrl+C");

while (running)
{
    double now = sw.Elapsed.TotalSeconds;
    loop.Advance(now - last, step =>
    {
        networkServer.Update((float)step);
        if (loop.Tick % 60 == 0)
            Console.WriteLine($"server tick {loop.Tick}");
    });
    last = now;
    Thread.Sleep(1);
}

Console.WriteLine("Сервер остановлен.");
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
