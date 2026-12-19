using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Engine;
using GameShared.Content;
using Starforge.Server.Networking;
using Starforge.Server.World;
using Starforge.Server.Security;
using GameShared.World;

var content = ContentLoader.Load();
Console.WriteLine($"Сервер использует контент SHA-256: {content.Hash}");

string? certificatePath = Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PATH");
string? certificatePassword = Environment.GetEnvironmentVariable("STARFORGE_TLS_CERT_PASSWORD");
X509Certificate2? tlsCertificate = null;
if (!string.IsNullOrWhiteSpace(certificatePath))
{
    tlsCertificate = X509CertificateLoader.LoadPkcs12FromFile(
        certificatePath,
        certificatePassword,
        X509KeyStorageFlags.EphemeralKeySet);
    if (!tlsCertificate.HasPrivateKey)
        throw new InvalidOperationException("TLS PFX не содержит закрытый ключ.");
    Console.WriteLine($"TLS включён. SHA-256 сертификата: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tlsCertificate.RawData))}");
}
else
{
    Console.WriteLine("ВНИМАНИЕ: STARFORGE_TLS_CERT_PATH не задан; входящие подключения будут отклоняться.");
}

string dataDirectory = Environment.GetEnvironmentVariable("STARFORGE_DATA_DIR")
    ?? Path.Combine(AppContext.BaseDirectory, "data");
string identityRegistryPath = Environment.GetEnvironmentVariable("STARFORGE_PLAYER_REGISTRY_PATH")
    ?? Path.Combine(dataDirectory, "players", "identity-registry.json");
var identityRegistry = new PlayerIdentityRegistry(identityRegistryPath);
Console.WriteLine($"Реестр PlayerId: {identityRegistryPath}");

FileSectorSnapshotStore? snapshotStore = null;
if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SectorSaveKey.EnvironmentVariableName)))
{
    snapshotStore = FileSectorSnapshotStore.FromEnvironment(
        Path.Combine(dataDirectory, "sectors"));
}
else
{
    Console.WriteLine($"Для persistence задайте {SectorSaveKey.EnvironmentVariableName} (32 байта в Base64).");
}

FileBuilderRoomStore? builderRoomStore = null;
if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(FileBuilderRoomStore.EnvironmentVariableName)))
{
    builderRoomStore = FileBuilderRoomStore.FromEnvironment(
        Path.Combine(dataDirectory, "builders"));
}
else
{
    Console.WriteLine($"Для приватных Builder-сохранений задайте {FileBuilderRoomStore.EnvironmentVariableName} (32 байта в Base64).");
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
tlsCertificate?.Dispose();
