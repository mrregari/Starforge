using System.Diagnostics;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Engine;

if (!Glfw.Init())
    throw new Exception("Failed to initialize GLFW");

Glfw.WindowHint(GlfwWindowHint.ClientApi, 0);
var window = Glfw.CreateWindow(new GlfwWindow.CreateInfo
{
    Title = "Hello BRUTAL",
    Size = new int2(1280, 720),
});

var loop = new FixedStepLoop();
var sw = Stopwatch.StartNew();
double last = 0;

window.OnKey += (_, key, _, action, _) =>
{
    Console.WriteLine($"key {key} action {action}");
};

window.OnKey += (win, key, scancode, action, mods) =>
{
    if (key == GlfwKey.Escape && action == GlfwKeyAction.Press)
        window.ShouldClose = true;
};

while (!window.ShouldClose)
{
    Glfw.PollEvents();

    double now = sw.Elapsed.TotalSeconds;
    loop.Advance(now - last, step =>
    {
        if (loop.Tick % 60 == 0)
            Console.WriteLine($"tick {loop.Tick}");
    });
    last = now;
}

Glfw.Terminate();