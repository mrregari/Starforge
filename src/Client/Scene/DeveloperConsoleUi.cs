using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace Starforge.Client;

/// <summary>In-game интерфейс для отправки и просмотра ответов server-authoritative developer-команд.</summary>
public static class DeveloperConsoleUi
{
    private static readonly ImInputString Command = new(256, "help"u8);
    private static readonly byte[] CommandLabel = "КОМАНДА\0"u8.ToArray();
    private static readonly byte[] CommandHint = "help / status / physics / arena / spawnship / spawnasteroid / arena_reset\0"u8.ToArray();

    public static void Draw(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        ImGui.SetNextWindowPos(
            new float2(Math.Max(24, viewportWidth * 0.5f - 230), Math.Max(24, viewportHeight - 230)),
            ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(460, 190), ImGuiCond.FirstUseEver);

        if (ImGui.Begin("STARFORGE / DEVELOPER CONSOLE"u8))
        {
            ImGui.Text("F2 ОТКРЫТЬ / ЗАКРЫТЬ  |  ПРАВА ПРОВЕРЯЮТСЯ СЕРВЕРОМ"u8);
            ImGui.Separator();
            DrawCommandInput();

            if (ImGui.Button("ОТПРАВИТЬ"u8))
                scene.SendDeveloperCommand(Command.ToString().Trim());

            ImGui.TextWrapped(scene.DeveloperCommandFeedback);
            ImGui.Text("Доступ: STARFORGE_DEVELOPER_PLAYER_IDS на сервере."u8);
            if (ImGui.Button("ЗАКРЫТЬ"u8))
                ShipBuilderUi.ToggleDeveloperConsole();
        }
        ImGui.End();
    }

    private static unsafe void DrawCommandInput()
    {
        fixed (byte* labelPointer = CommandLabel)
        fixed (byte* hintPointer = CommandHint)
        fixed (byte* bufferPointer = Command.Buffer)
        {
            if (ImGui.PInvoke.InputTextWithHint(
                labelPointer,
                hintPointer,
                bufferPointer,
                (nuint)Command.Capacity,
                default,
                0,
                null))
            {
                Command.EvaluateLength();
            }
        }
    }
}
