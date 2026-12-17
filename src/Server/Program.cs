using System.Diagnostics;
using System.Net;
using Engine;
using Engine.Structures;
using GameShared.Content;
using Starforge.Server.Networking;

var content = ContentLoader.Load();
Console.WriteLine($"Сервер использует контент SHA-256: {content.Hash}");

var authoritativeShip = StarterShipFactory.Create(content.Blocks);
await using var networkServer = new TcpGameServer(IPAddress.Any, 7777, content.Hash, authoritativeShip);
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
        if (loop.Tick % 60 == 0)
            Console.WriteLine($"server tick {loop.Tick}");
    });
    last = now;
    Thread.Sleep(1);
}

Console.WriteLine("Сервер остановлен.");