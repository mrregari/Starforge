using System.Numerics;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Engine.Structures;
using GameShared.Networking;

namespace Starforge.Client;

/// <summary>
/// Первый слой интерфейса верфи. Отделён от Vulkan и игровой сцены:
/// здесь только компоновка панелей и команды редактора.
/// </summary>
public static class ShipBuilderUi
{
    public static void Draw(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        if (scene.Mode == ClientGameMode.Builder)
            DrawBuilder(scene, viewportWidth, viewportHeight);
        else
            DrawGameplay(scene);
    }

    private static void DrawBuilder(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        float panelHeight = Math.Max(360, viewportHeight - 92);

        ImGui.SetNextWindowPos(new float2(14, 48), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(252, panelHeight), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("BLOCK LIBRARY"u8))
        {
            ImGui.Text($"AVAILABLE BLOCKS  {scene.BuildableBlocks.Count}");
            ImGui.Separator();

            foreach (BlockDefinition block in scene.BuildableBlocks)
            {
                bool selected = block.Id == scene.SelectedBlock.Id;
                string prefix = selected ? "> " : "  ";
                if (ImGui.Button($"{prefix}{block.Name}##{block.PrototypeId}"))
                    scene.SelectBlock(block);

                ImGui.Text($"MASS {block.Mass:0.0}   HP {block.MaxHealth}");
                ImGui.Separator();
            }
        }
        ImGui.End();

        ImGui.SetNextWindowPos(new float2(Math.Max(280, viewportWidth - 292), 48), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(278, panelHeight), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("SHIP INSPECTOR"u8))
        {
            var stats = scene.Ship.Stats;
            ImGui.Text("STRUCTURE"u8);
            ImGui.Separator();
            ImGui.Text($"BLOCKS       {stats.BlockCount}");
            ImGui.Text($"MASS         {stats.TotalMass:0.0}");
            ImGui.Text($"HULL         {stats.TotalHealth} / {stats.MaxHealth}");
            ImGui.Text($"DISCONNECTED {stats.DisconnectedCount}");
            ImGui.Separator();

            Vector3 bounds = stats.BoundsSize;
            Vector3 center = stats.CenterOfMass;
            StructureInertiaTensor inertia = stats.InertiaTensor;
            ImGui.Text("SHIP ANALYSIS"u8);
            ImGui.Text($"VOLUME   {stats.TotalVolume:0.00} m3");
            ImGui.Text($"BOUNDS   {bounds.X:0.00} x {bounds.Y:0.00} x {bounds.Z:0.00} m");
            ImGui.Text($"CENTER   {center.X:0.00}, {center.Y:0.00}, {center.Z:0.00} m");
            ImGui.Text($"IXX/IYY  {inertia.Ixx:0.00} / {inertia.Iyy:0.00}");
            ImGui.Text($"IZZ      {inertia.Izz:0.00} kg*m2");
            ImGui.Text($"IXY/XZ/YZ {inertia.Ixy:0.00} / {inertia.Ixz:0.00} / {inertia.Iyz:0.00}");
            ImGui.Separator();

            ImGui.Text("ACTIVE BLOCK"u8);
            ImGui.Text($"{scene.SelectedBlock.Name}");
            ImGui.Text($"ID     {scene.SelectedBlock.PrototypeId}");
            ImGui.Text($"MASS   {scene.SelectedBlock.Mass:0.0}");
            ImGui.Text($"HP     {scene.SelectedBlock.MaxHealth}");
            ImGui.Separator();

            ImGui.Text("FREEFORM BLOCKS"u8);
            bool spatialPlacementEnabled = scene.SpatialPlacementEnabled;
            if (scene.CanUseSpatialPlacement)
            {
                if (ImGui.Checkbox("FREEFORM SIZE PLACEMENT", ref spatialPlacementEnabled))
                    scene.SetSpatialPlacementEnabled(spatialPlacementEnabled);
            }
            else
            {
                ImGui.Text("Freeform placement requires a resizable prototype and Builder mode.");
            }

            if (scene.SpatialPlacementEnabled || scene.CanResizeSelectedSpatialBlock)
            {
                Vector3 dimensions = scene.SpatialPlacementDimensions;
                float sizeX = dimensions.X;
                float sizeY = dimensions.Y;
                float sizeZ = dimensions.Z;
                bool dimensionsChanged = ImGui.InputFloat("SIZE X (m)", ref sizeX)
                    | ImGui.InputFloat("SIZE Y (m)", ref sizeY)
                    | ImGui.InputFloat("SIZE Z (m)", ref sizeZ);
                if (dimensionsChanged)
                    scene.TrySetSpatialPlacementDimensions(new Vector3(sizeX, sizeY, sizeZ));

                if (scene.CanResizeSelectedSpatialBlock
                    && ImGui.Button("RESIZE SELECTED BLOCK"u8))
                    scene.ResizeSelectedSpatialBlock(scene.SpatialPlacementDimensions);
            }

            ImGui.Separator();
            if (scene.CanUseMoveGizmo)
            {
                ImGui.Separator();
                ImGui.Text("UNIFIED MOVE GIZMO"u8);
                if (scene.CanUseLegacyMoveGizmo)
                {
                    ImGui.Text("LEGACY GRID SNAP  1 CELL"u8);
                }
                else
                {
                    float moveSnap = scene.SpatialMoveSnap;
                    if (ImGui.InputFloat("MOVE SNAP (m)", ref moveSnap))
                        scene.SetSpatialMoveSnap(moveSnap);
                }
                ImGui.Text("DRAG X / Y / Z AXIS HANDLES"u8);
                ImGui.Text("RELEASE TO COMMIT  |  RED = X, GREEN = Y, BLUE = Z"u8);
                ImGui.Text("GREEN GHOST = VALID  |  RED = BLOCKED"u8);
            }

            ImGui.Text($"SELECTED GROUP  {scene.SelectedBlockCount}");
            ImGui.Text($"SPATIAL BLOCKS  {scene.SelectedSpatialBlockCount}");
            ImGui.Text($"CLIPBOARD       {(scene.HasClipboard ? "READY" : "EMPTY")}");
            ImGui.Text($"GHOST PREVIEW   {(scene.GhostPreviewCount == 0 ? "—" : scene.GhostPreviewValid ? "VALID" : "BLOCKED")}");
            ImGui.Text($"PREVIEW BLOCKS  {scene.GhostPreviewCount}");
            ImGui.Separator();

            if (ImGui.Button("CLEAR SELECTION"u8))
                scene.ClearSelection();

            if (ImGui.Button("PUBLISH SHIP"u8))
                scene.RequestModeChange(ClientGameMode.Gameplay);
        }
        ImGui.End();

        ImGui.SetNextWindowPos(new float2(Math.Max(280, viewportWidth * 0.5f - 230), 14), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(460, 300), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / SHIPYARD"u8))
        {
            ImGui.Text("PRIVATE SHIP CONSTRUCTION"u8);
            ImGui.Text($"ACTIVE TOOL  {scene.ActiveTool}");
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Place ? "> " : "")}PLACE"))
                scene.SetBuilderTool(ShipBuilderTool.Place);
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Select ? "> " : "")}SELECT"))
                scene.SetBuilderTool(ShipBuilderTool.Select);
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Remove ? "> " : "")}REMOVE"))
                scene.SetBuilderTool(ShipBuilderTool.Remove);
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Copy ? "> " : "")}COPY"))
                scene.SetBuilderTool(ShipBuilderTool.Copy);
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Transform ? "> " : "")}TRANSFORM"))
                scene.SetBuilderTool(ShipBuilderTool.Transform);
            if (scene.ActiveTool == ShipBuilderTool.Transform)
            {
                if (ImGui.Button($"{(!scene.TransformRotateMode ? "> " : "")}MOVE MODE"))
                    scene.SetTransformRotateMode(false);
                if (ImGui.Button($"{(scene.TransformRotateMode ? "> " : "")}ROTATE MODE"))
                    scene.SetTransformRotateMode(true);
            }
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Paste ? "> " : "")}PASTE FROM CLIPBOARD"))
                scene.BeginPastePreview();
            ImGui.Separator();
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformRotateMode)
                ImGui.Text("UNIFIED ROTATE GIZMO  |  X / Y / Z RINGS"u8);
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformRotateMode
                && ImGui.Button($"{(scene.RotationAxis == BlockRotationAxis.X ? "> " : "")}ROTATE X"))
                scene.SetRotationAxis(BlockRotationAxis.X);
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformRotateMode
                && ImGui.Button($"{(scene.RotationAxis == BlockRotationAxis.Y ? "> " : "")}ROTATE Y"))
                scene.SetRotationAxis(BlockRotationAxis.Y);
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformRotateMode
                && ImGui.Button($"{(scene.RotationAxis == BlockRotationAxis.Z ? "> " : "")}ROTATE Z"))
                scene.SetRotationAxis(BlockRotationAxis.Z);
            ImGui.Text("LMB USE TOOL  |  SHIFT GROUP  |  CTRL ADD/TOGGLE"u8);
            ImGui.Text(scene.TransformRotateMode && scene.ActiveTool == ShipBuilderTool.Transform
                ? "ROTATE: DRAG THE X / Y / Z RINGS"u8
                : "MOVE: DRAG THE X / Y / Z AXIS HANDLES"u8);
            if (scene.CanUseRotationGizmo)
            {
                ImGui.Separator();
                ImGui.Text("ROTATION SNAP"u8);
                if (scene.CanUseLegacyRotationGizmo)
                {
                    ImGui.Text("LEGACY GRID  90°"u8);
                }
                else
                {
                    float rotationSnap = scene.SpatialRotationSnapDegrees;
                    if (ImGui.InputFloat("ROTATION SNAP (deg)", ref rotationSnap))
                        scene.SetSpatialRotationSnapDegrees(rotationSnap);
                    ImGui.Text("OBB GROUPS SUPPORT ARBITRARY ANGLES"u8);
                }
                ImGui.Text("GREEN GHOST = VALID  |  RED = BLOCKED"u8);
                ImGui.Text("RELEASE TO SEND ONE SERVER-VALIDATED EDIT"u8);
            }
            ImGui.Text("CTRL+V PREVIEW PASTE  |  LMB CONFIRM  |  DELETE REMOVE"u8);
        }
        ImGui.End();
    }

    private static void DrawGameplay(ShipBuilderScene scene)
    {
        ImGui.SetNextWindowPos(new float2(16, 16), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(300, 100), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / FLIGHT"u8))
        {
            ImGui.Text("SHIP CONTROL ACTIVE"u8);
            ImGui.Text($"STEERING  {scene.SteeringMode}");
            ImGui.Text("B  RETURN TO PRIVATE SHIPYARD"u8);
            ImGui.Text("F2  CHANGE STEERING MODE"u8);
        }
        ImGui.End();
    }
}
