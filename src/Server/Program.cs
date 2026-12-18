using System.Diagnostics;
using System.Net;
using Engine;
using GameShared.Content;
using Starforge.Server.Networking;
using Starforge.Server.World;
using GameShared.World;

var content = ContentLoader.Load();
Console.WriteLine($"Сервер использует контент SHA-256: {content.Hash}");

FileSectorSnapshotStore? snapshotStore = null;
if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SectorSaveKey.EnvironmentVariableName)))
{
    string dataDirectory = Environment.GetEnvironmentVariable("STARFORGE_DATA_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "data");
    snapshotStore = FileSectorSnapshotStore.FromEnvironment(
        Path.Combine(dataDirectory, "sectors"));
}
else
{
    Console.WriteLine($"Для persistence задайте {SectorSaveKey.EnvironmentVariableName} (32 байта в Base64).");
}

// Фабрика создаёт отдельную стартовую конструкцию для каждого вошедшего в песочницу игрока.
await using var networkServer = new TcpGameServer(
    IPAddress.Any,
    7777,
    content,
    () => StarterShipFactory.Create(content.Blocks),
    GalaxyRegistry.CreateDevelopmentRegistry(),
    snapshotStore);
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
