using System.Numerics;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Engine.Structures;
using Engine.World;
using GameShared.Networking;
using GameShared.Systems;

namespace Starforge.Client;

/// <summary>
/// Первый слой интерфейса верфи. Отделён от Vulkan и игровой сцены:
/// здесь только компоновка панелей и команды редактора.
/// </summary>
public static class ShipBuilderUi
{
    private static readonly ImInputString ChatDraft = new(1024, ""u8);
    private static readonly ImInputString BlueprintName = new(128, "Новый чертёж"u8);
    private static readonly ImInputString BlueprintImportPath = new(1024, ""u8);
    private static readonly ImInputString BlueprintExportPath = new(1024, ""u8);
    private static readonly byte[] ChatInputLabel = "СООБЩЕНИЕ\0"u8.ToArray();
    private static readonly byte[] ChatInputHint = "Напишите сообщение...\0"u8.ToArray();
    private static readonly byte[] BlueprintNameLabel = "НАЗВАНИЕ ЧЕРТЕЖА\0"u8.ToArray();
    private static readonly byte[] BlueprintNameHint = "Например, Scout Mk. II\0"u8.ToArray();
    private static readonly byte[] BlueprintImportPathLabel = "IMPORT FILE PATH\0"u8.ToArray();
    private static readonly byte[] BlueprintImportPathHint = "Полный путь к .sfblueprint для импорта\0"u8.ToArray();
    private static readonly byte[] BlueprintExportPathLabel = "EXPORT FILE PATH\0"u8.ToArray();
    private static readonly byte[] BlueprintExportPathHint = "Полный путь для экспорта .sfblueprint\0"u8.ToArray();
    private static Guid? BlueprintDeleteConfirmationId;
    private static Guid? BlueprintRenameId;
    private static int BlueprintListPage;
    private const int BlueprintListPageSize = 5;

    public static bool DeveloperConsoleVisible { get; private set; }

    public static void ToggleDeveloperConsole() =>
        DeveloperConsoleVisible = !DeveloperConsoleVisible;

    public static bool TryCloseTopmostPanel(ShipBuilderScene scene)
    {
        if (DeveloperConsoleVisible)
        {
            DeveloperConsoleVisible = false;
            return true;
        }
        if (scene.Mode == ClientGameMode.Gameplay && scene.DebugTelemetryVisible)
        {
            scene.SetDebugTelemetryVisible(false);
            return true;
        }
        return false;
    }
    public static void Draw(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        if (scene.Mode == ClientGameMode.Builder)
        {
            DrawBuilder(scene, viewportWidth, viewportHeight);
            DrawBlueprintLibrary(scene, viewportWidth, viewportHeight);
        }
        else
        {
            DrawGameplay(scene, viewportWidth, viewportHeight);
            DrawCargo(scene, viewportWidth);
        }

        if (scene.IsNetworked)
            DrawSectorChat(scene, viewportWidth, viewportHeight);

        if (DeveloperConsoleVisible)
            DeveloperConsoleUi.Draw(scene, viewportWidth, viewportHeight);

        if (scene.Mode == ClientGameMode.Gameplay
            && scene.HasAimCursorPosition
            && !DeveloperConsoleVisible
            && !ImGui.GetIO().WantCaptureMouse)
            DrawGameplayCrosshair(scene.AimCursorPosition);
    }

    /// <summary>Рисует проекцию мирового направления прицеливания в текущей камере.</summary>
    private static void DrawGameplayCrosshair((float X, float Y) position)
    {
        var drawList = ImGui.GetForegroundDrawList();
        float x = position.X;
        float y = position.Y;
        const uint outline = 0xFF000000;
        const uint color = 0xFFFFFFFF;

        // Четыре коротких штриха с центральным зазором; тёмная обводка сохраняет контраст.
        drawList.AddLine(new float2(x - 13f, y), new float2(x - 5f, y), outline, 3f);
        drawList.AddLine(new float2(x + 5f, y), new float2(x + 13f, y), outline, 3f);
        drawList.AddLine(new float2(x, y - 13f), new float2(x, y - 5f), outline, 3f);
        drawList.AddLine(new float2(x, y + 5f), new float2(x, y + 13f), outline, 3f);
        drawList.AddLine(new float2(x - 13f, y), new float2(x - 5f, y), color, 1.5f);
        drawList.AddLine(new float2(x + 5f, y), new float2(x + 13f, y), color, 1.5f);
        drawList.AddLine(new float2(x, y - 13f), new float2(x, y - 5f), color, 1.5f);
        drawList.AddLine(new float2(x, y + 5f), new float2(x, y + 13f), color, 1.5f);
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

            ImGui.Text("GRIDLESS BLOCK GEOMETRY"u8);
            ImGui.Text("PLACE ON SUPPORT FACE  |  NO FIXED CELL GRID"u8);
            ImGui.Text($"SNAP MODE: {scene.SpatialPlacementSnapMode}");
            if (ImGui.Button("NEXT SNAP MODE"u8))
            {
                SpatialBlockSnapMode nextMode = scene.SpatialPlacementSnapMode switch
                {
                    SpatialBlockSnapMode.Off => SpatialBlockSnapMode.Middle,
                    SpatialBlockSnapMode.Middle => SpatialBlockSnapMode.Local,
                    SpatialBlockSnapMode.Local => SpatialBlockSnapMode.Global,
                    SpatialBlockSnapMode.Global => SpatialBlockSnapMode.VoxelGrid,
                    _ => SpatialBlockSnapMode.Off
                };
                scene.SetSpatialPlacementSnapMode(nextMode);
            }
            float placementGridSize = scene.SpatialPlacementGridSize;
            if (ImGui.InputFloat("GRID SIZE (m)"u8, ref placementGridSize))
                scene.TrySetSpatialPlacementGridSize(placementGridSize);
            bool placementGridVisible = scene.SpatialPlacementGridVisible;
            if (ImGui.Checkbox("SHOW PLACEMENT GRID"u8, ref placementGridVisible))
                scene.SetSpatialPlacementGridVisible(placementGridVisible);
            bool matchSupportSize = scene.MatchSupportSize;
            if (ImGui.Checkbox("MATCH SUPPORT SIZE"u8, ref matchSupportSize))
                scene.SetMatchSupportSize(matchSupportSize);
            bool matchShape = scene.MatchShape;
            if (ImGui.Checkbox("MATCH SUPPORT SHAPE"u8, ref matchShape))
                scene.SetMatchShape(matchShape);

            ImGui.Separator();
            ImGui.Text("MIRROR PLACEMENT"u8);
            bool mirrorEnabled = scene.SpatialMirrorEnabled;
            if (ImGui.Checkbox("PLACE A MIRRORED PAIR"u8, ref mirrorEnabled))
                scene.SetSpatialMirrorEnabled(mirrorEnabled);
            if (scene.SpatialMirrorEnabled)
            {
                ImGui.Text("PLANE NORMAL (SHIP LOCAL)"u8);
                if (ImGui.Button("NORMAL X##builder-mirror-x"u8))
                    scene.SetSpatialMirrorAxis(BlockRotationAxis.X);
                if (ImGui.Button("NORMAL Y##builder-mirror-y"u8))
                    scene.SetSpatialMirrorAxis(BlockRotationAxis.Y);
                if (ImGui.Button("NORMAL Z##builder-mirror-z"u8))
                    scene.SetSpatialMirrorAxis(BlockRotationAxis.Z);
                Vector3 mirrorNormal = scene.SpatialMirrorPlaneNormal;
                float normalX = mirrorNormal.X;
                float normalY = mirrorNormal.Y;
                float normalZ = mirrorNormal.Z;
                bool normalChanged = false;
                normalChanged |= ImGui.InputFloat("NORMAL X##builder-mirror-normal-x"u8, ref normalX);
                normalChanged |= ImGui.InputFloat("NORMAL Y##builder-mirror-normal-y"u8, ref normalY);
                normalChanged |= ImGui.InputFloat("NORMAL Z##builder-mirror-normal-z"u8, ref normalZ);
                if (normalChanged)
                    scene.TrySetSpatialMirrorPlaneNormal(new Vector3(normalX, normalY, normalZ));
                float mirrorOffset = scene.SpatialMirrorPlaneOffset;
                if (ImGui.InputFloat("PLANE OFFSET (m)"u8, ref mirrorOffset))
                    scene.TrySetSpatialMirrorPlaneOffset(mirrorOffset);
                ImGui.Text("BOTH BLOCKS PREVIEW AND COMMIT TOGETHER"u8);
            }

            if (scene.CanUseSpatialPlacement && scene.SelectedBlock.CanResize)
            {
                Vector3 dimensions = scene.SpatialPlacementDimensions;
                float sizeX = dimensions.X;
                float sizeY = dimensions.Y;
                float sizeZ = dimensions.Z;
                bool dimensionsChanged = ImGui.InputFloat("SIZE X (m)"u8, ref sizeX)
                    | ImGui.InputFloat("SIZE Y (m)"u8, ref sizeY)
                    | ImGui.InputFloat("SIZE Z (m)"u8, ref sizeZ);
                if (dimensionsChanged)
                    scene.TrySetSpatialPlacementDimensions(new Vector3(sizeX, sizeY, sizeZ));
            }
            else
            {
                ImGui.Text("BLOCK SIZE  1 x 1 x 1 m (fixed prototype)"u8);
            }

            if (scene.CanResizeSelectedSpatialBlock)
            {
                ImGui.Separator();
                ImGui.Text($"RESIZE ANCHOR FACE  {scene.SpatialResizeFace}");
                if (ImGui.Button("FACE -X"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.NegativeX);
                if (ImGui.Button("FACE +X"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.PositiveX);
                if (ImGui.Button("FACE -Y"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.NegativeY);
                if (ImGui.Button("FACE +Y"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.PositiveY);
                if (ImGui.Button("FACE -Z"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.NegativeZ);
                if (ImGui.Button("FACE +Z"u8))
                    scene.SetSpatialResizeFace(SpatialBlockFace.PositiveZ);
                if (ImGui.Button("APPLY SIZE TO SELECTED"u8))
                    scene.ResizeSelectedSpatialBlock(scene.SpatialPlacementDimensions, scene.SpatialResizeFace);
            }

            if (scene.CanUseMoveGizmo || scene.CanUseSpatialScaleGizmo)
            {
                ImGui.Separator();
                ImGui.Text("TRANSFORM SNAP"u8);
                if (scene.CanUseMoveGizmo)
                {
                    float moveSnap = scene.SpatialMoveSnap;
                    if (ImGui.InputFloat("MOVE SNAP (m)"u8, ref moveSnap))
                        scene.SetSpatialMoveSnap(moveSnap);
                }
                if (scene.CanUseSpatialScaleGizmo)
                {
                    bool scaleSnap = scene.SpatialScaleSnapEnabled;
                    if (ImGui.Checkbox("SIZE SNAP"u8, ref scaleSnap))
                        scene.SetSpatialScaleSnapEnabled(scaleSnap);
                    float scaleStep = scene.SpatialScaleStep;
                    if (ImGui.InputFloat("SCALE STEP (m)"u8, ref scaleStep))
                        scene.SetSpatialScaleStep(scaleStep);
                }
                ImGui.Text("MOVE  RED / GREEN / BLUE"u8);
                ImGui.Text("SIZE  GOLD / MAGENTA / CYAN"u8);
                ImGui.Text("RELEASE TO COMMIT  |  GREEN GHOST = VALID"u8);
            }

            if (scene.ActiveTool == ShipBuilderTool.Select)
            {
                ImGui.Separator();
                ImGui.Text("FILTER SELECTION BY CURRENT BLOCK"u8);
                if (ImGui.Button("SELECT SAME PROTOTYPE##selection-filter"u8))
                    scene.SelectMatchingBlocks(BlockSelectionFilterKind.Prototype);
                if (ImGui.Button("ADD SAME PROTOTYPE##selection-filter-add"u8))
                    scene.SelectMatchingBlocks(BlockSelectionFilterKind.Prototype, additive: true);
                if (ImGui.Button("SELECT SAME SHAPE##selection-filter"u8))
                    scene.SelectMatchingBlocks(BlockSelectionFilterKind.Shape);
                if (ImGui.Button("ADD SAME SHAPE##selection-filter-add"u8))
                    scene.SelectMatchingBlocks(BlockSelectionFilterKind.Shape, additive: true);

                ImGui.Separator();
                ImGui.Text($"REPLACEMENT TYPE  {scene.SelectedBlock.Name}");
                if (scene.SelectedBlock.Buildable
                    && ImGui.Button("REPLACE SELECTED BLOCKS##builder-replace"u8))
                    scene.ReplaceSelectedBlockTypes();

                ImGui.Separator();
                ImGui.Text("MIRROR SELECTED GROUP"u8);
                Vector3 selectedMirrorNormal = scene.SpatialMirrorPlaneNormal;
                float selectedNormalX = selectedMirrorNormal.X;
                float selectedNormalY = selectedMirrorNormal.Y;
                float selectedNormalZ = selectedMirrorNormal.Z;
                bool selectedNormalChanged = ImGui.InputFloat("PLANE NORMAL X##selected-mirror"u8, ref selectedNormalX);
                selectedNormalChanged |= ImGui.InputFloat("PLANE NORMAL Y##selected-mirror"u8, ref selectedNormalY);
                selectedNormalChanged |= ImGui.InputFloat("PLANE NORMAL Z##selected-mirror"u8, ref selectedNormalZ);
                if (selectedNormalChanged)
                    scene.TrySetSpatialMirrorPlaneNormal(new Vector3(selectedNormalX, selectedNormalY, selectedNormalZ));
                ImGui.Text("Plane equation: dot(point, normal) = offset"u8);
                if (ImGui.Button("MIRROR SELECTED GROUP##builder-group-mirror"u8))
                    scene.MirrorSelectedBlocks();
            }

            if (scene.HasClipboard)
            {
                ImGui.Separator();
                ImGui.Text("CLIPBOARD MIRROR (BUFFER LOCAL)"u8);
                if (ImGui.Button("NORMAL X##builder-clipboard-mirror-x"u8))
                    scene.SetClipboardMirrorAxis(BlockRotationAxis.X);
                if (ImGui.Button("NORMAL Y##builder-clipboard-mirror-y"u8))
                    scene.SetClipboardMirrorAxis(BlockRotationAxis.Y);
                if (ImGui.Button("NORMAL Z##builder-clipboard-mirror-z"u8))
                    scene.SetClipboardMirrorAxis(BlockRotationAxis.Z);
                Vector3 clipboardNormal = scene.ClipboardMirrorPlaneNormal;
                float clipboardNormalX = clipboardNormal.X;
                float clipboardNormalY = clipboardNormal.Y;
                float clipboardNormalZ = clipboardNormal.Z;
                bool clipboardNormalChanged = false;
                clipboardNormalChanged |= ImGui.InputFloat("NORMAL X##builder-clipboard-normal-x"u8, ref clipboardNormalX);
                clipboardNormalChanged |= ImGui.InputFloat("NORMAL Y##builder-clipboard-normal-y"u8, ref clipboardNormalY);
                clipboardNormalChanged |= ImGui.InputFloat("NORMAL Z##builder-clipboard-normal-z"u8, ref clipboardNormalZ);
                if (clipboardNormalChanged)
                    scene.TrySetClipboardMirrorPlaneNormal(new Vector3(
                        clipboardNormalX, clipboardNormalY, clipboardNormalZ));
                float clipboardOffset = scene.ClipboardMirrorPlaneOffset;
                if (ImGui.InputFloat("PLANE OFFSET (m)##builder-clipboard-mirror"u8, ref clipboardOffset))
                    scene.TrySetClipboardMirrorPlaneOffset(clipboardOffset);
                if (ImGui.Button("MIRROR CLIPBOARD ABOUT ROOT##builder-clipboard-mirror"u8))
                    scene.MirrorClipboard();
                ImGui.Text("Grid entries become spatial when reflection changes grid alignment, shape, or rotation."u8);
            }

            if (scene.SelectedWeaponModuleCount > 0)
            {
                ImGui.Separator();
                ImGui.Text($"WEAPON MODULES SELECTED  {scene.SelectedWeaponModuleCount}");
                ImGui.Text($"CURRENT GROUPS  {scene.SelectedWeaponGroupsSummary}");
                ImGui.Text("ASSIGN SELECTED WEAPONS TO GROUP"u8);
                for (int group = 1; group <= 9; group++)
                {
                    if (group > 1)
                        ImGui.SameLine();
                    if (ImGui.Button($"G{group}##weapon-group-assignment-{group}"))
                        scene.AssignSelectedWeaponGroup(group);
                }

                if (!string.IsNullOrWhiteSpace(scene.WeaponGroupAssignmentStatus))
                    ImGui.TextWrapped(scene.WeaponGroupAssignmentStatus);
            }

            ImGui.Text($"SELECTED GROUP  {scene.SelectedBlockCount}");
            if (scene.BuilderRemovalPending)
                ImGui.Text("DELETE  WAITING FOR SERVER CONFIRMATION"u8);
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
                if (ImGui.Button($"{(!scene.TransformRotateMode && !scene.TransformScaleMode ? "> " : "")}MOVE MODE"))
                    scene.SetTransformRotateMode(false);
                if (ImGui.Button($"{(scene.TransformScaleMode ? "> " : "")}SIZE MODE"))
                    scene.SetTransformScaleMode(true);
                if (ImGui.Button($"{(scene.TransformRotateMode ? "> " : "")}ROTATE MODE"))
                    scene.SetTransformRotateMode(true);
            }
            if (ImGui.Button($"{(scene.ActiveTool == ShipBuilderTool.Paste ? "> " : "")}PASTE FROM CLIPBOARD"))
                scene.BeginPastePreview();
            ImGui.Separator();
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformScaleMode)
                ImGui.Text("UNIFIED SIZE GIZMO  |  GOLD / MAGENTA / CYAN ARROWS"u8);
            if (scene.ActiveTool == ShipBuilderTool.Transform && scene.TransformRotateMode)
                ImGui.Text("UNIFIED ROTATE GIZMO  |  AMBER / PURPLE / CYAN RINGS"u8);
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
            ImGui.Text(scene.TransformScaleMode && scene.ActiveTool == ShipBuilderTool.Transform
                ? "SIZE: DRAG THE COLOURED AXIS ARROWS"u8
                : scene.TransformRotateMode && scene.ActiveTool == ShipBuilderTool.Transform
                    ? "ROTATE: DRAG THE X / Y / Z RINGS"u8
                    : "MOVE: DRAG THE X / Y / Z AXIS HANDLES"u8);
            if (scene.CanUseRotationGizmo)
            {
                ImGui.Separator();
                ImGui.Text("ROTATION SNAP"u8);
                float rotationSnap = scene.SpatialRotationSnapDegrees;
                if (ImGui.InputFloat("ROTATION SNAP (deg)"u8, ref rotationSnap))
                    scene.SetSpatialRotationSnapDegrees(rotationSnap);
                ImGui.Text("ARBITRARY SPATIAL ROTATION"u8);
                ImGui.Text("GREEN GHOST = VALID  |  RED = BLOCKED"u8);
                ImGui.Text("RELEASE TO SEND ONE SERVER-VALIDATED EDIT"u8);
            }
            ImGui.Text("CTRL+V PREVIEW PASTE  |  LMB CONFIRM  |  DELETE REMOVE"u8);
        }
        ImGui.End();
    }

    private static void DrawBlueprintLibrary(
        ShipBuilderScene scene,
        int viewportWidth,
        int viewportHeight)
    {
        float width = Math.Clamp(viewportWidth - 540f, 360f, 520f);
        float x = Math.Max(278f, (viewportWidth - width) * 0.5f);
        float y = Math.Max(320f, viewportHeight - 322f);
        ImGui.SetNextWindowPos(new float2(x, y), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(width, 286f), ImGuiCond.FirstUseEver);

        if (BlueprintDeleteConfirmationId is Guid pendingDelete
            && !scene.BlueprintEntries.Any(entry => entry.Id == pendingDelete))
        {
            BlueprintDeleteConfirmationId = null;
        }

        if (ImGui.Begin("STARFORGE / BLUEPRINT LIBRARY"u8))
        {
            ImGui.Text($"LOCAL BLUEPRINTS  {scene.BlueprintEntries.Count} / {ShipBlueprintFileStore.MaximumFileCount}");
            ImGui.TextWrapped("Локальная библиотека сохраняет геометрию конструкции. Текущее здоровье и состояние повреждений не входят в blueprint v1.");
            ImGui.Separator();

            DrawBlueprintNameInput();
            bool busy = scene.BlueprintOperationPending || scene.BlueprintPreviewPending;
            if (BlueprintRenameId is Guid renameId)
            {
                if (!scene.BlueprintEntries.Any(entry => entry.Id == renameId))
                    BlueprintRenameId = null;
                else if (!busy)
                {
                    if (ImGui.Button("CONFIRM RENAME##blueprint-rename-confirm"u8))
                    {
                        scene.RenameBlueprint(renameId, BlueprintName.ToString());
                        BlueprintRenameId = null;
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("CANCEL RENAME##blueprint-rename-cancel"u8))
                        BlueprintRenameId = null;
                }
            }
            if (!busy && ImGui.Button("SAVE CURRENT SHIP##blueprint-save"u8))
                scene.SaveCurrentBlueprint(BlueprintName.ToString());
            ImGui.SameLine();
            if (!busy && ImGui.Button("REFRESH##blueprint-refresh"u8))
                scene.RefreshBlueprintLibrary();
            if (busy)
                ImGui.Text("BLUEPRINT OPERATION IN PROGRESS...");

            ImGui.Separator();
            ImGui.Text("PORTABLE FILES  |  .sfblueprint");
            DrawBlueprintFilePathInput(
                BlueprintImportPath, BlueprintImportPathLabel, BlueprintImportPathHint);
            if (!busy && ImGui.Button("IMPORT FILE INTO LIBRARY##blueprint-import-file"u8))
                scene.ImportBlueprintFromFile(BlueprintImportPath.ToString());

            DrawBlueprintFilePathInput(
                BlueprintExportPath, BlueprintExportPathLabel, BlueprintExportPathHint);
            ImGui.TextWrapped("Укажите полный путь. Экспорт не перезаписывает существующий файл.");
            if (scene.BlueprintEntries.Count == 0)
            {
                ImGui.Text("Библиотека пуста. Сохраните текущий корабль, чтобы создать первый чертёж.");
            }
            else
            {
                int pageCount = Math.Max(1,
                    (scene.BlueprintEntries.Count + BlueprintListPageSize - 1) / BlueprintListPageSize);
                BlueprintListPage = Math.Clamp(BlueprintListPage, 0, pageCount - 1);
                ImGui.Text($"PAGE {BlueprintListPage + 1} / {pageCount}");
                if (BlueprintListPage > 0 && ImGui.Button("PREVIOUS##blueprint-page-prev"u8))
                    BlueprintListPage--;
                if (BlueprintListPage + 1 < pageCount)
                {
                    ImGui.SameLine();
                    if (ImGui.Button("NEXT##blueprint-page-next"u8))
                        BlueprintListPage++;
                }

                foreach (ShipBlueprintFileEntry entry in scene.BlueprintEntries
                    .Skip(BlueprintListPage * BlueprintListPageSize)
                    .Take(BlueprintListPageSize))
                {
                    ImGui.Separator();
                    string validity = entry.IsValid ? "READY" : "INCOMPATIBLE";
                    ImGui.Text($"{entry.Name}  |  {entry.BlockCount} blocks  |  {entry.FileSizeBytes / 1024} KiB  |  {validity}");
                    if (!entry.IsValid)
                    {
                        ImGui.TextWrapped(entry.Error ?? "Файл чертежа недоступен.");
                    }
                    else if (!busy && ImGui.Button($"PREVIEW##blueprint-preview-{entry.Id:N}"))
                    {
                        scene.PreviewBlueprint(entry.Id);
                    }

                    if (!busy && entry.IsValid)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button($"RENAME##blueprint-rename-{entry.Id:N}"))
                        {
                            BlueprintRenameId = entry.Id;
                            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(entry.Name);
                            Array.Clear(BlueprintName.Buffer);
                            Array.Copy(nameBytes, BlueprintName.Buffer, Math.Min(nameBytes.Length, BlueprintName.Buffer.Length - 1));
                            BlueprintName.EvaluateLength();
                        }
                    }

                    if (entry.IsValid && !busy)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button($"EXPORT##blueprint-export-{entry.Id:N}"))
                            scene.ExportBlueprintToFile(entry.Id, BlueprintExportPath.ToString());
                    }

                    if (!busy)
                    {
                        ImGui.SameLine();
                        if (BlueprintDeleteConfirmationId == entry.Id)
                        {
                            ImGui.Text("DELETE THIS BLUEPRINT?");
                            if (ImGui.Button($"CONFIRM DELETE##blueprint-confirm-{entry.Id:N}"))
                            {
                                scene.DeleteBlueprint(entry.Id);
                                BlueprintDeleteConfirmationId = null;
                            }

                            ImGui.SameLine();
                            if (ImGui.Button($"CANCEL##blueprint-cancel-delete-{entry.Id:N}"))
                                BlueprintDeleteConfirmationId = null;
                        }
                        else if (ImGui.Button($"DELETE##blueprint-delete-{entry.Id:N}"))
                        {
                            BlueprintDeleteConfirmationId = entry.Id;
                        }
                    }
                }
            }

            if (scene.HasBlueprintPreview)
            {
                ImGui.Separator();
                ImGui.Text($"PREVIEW  {scene.BlueprintPreviewName}");
                if (scene.BlueprintPreviewStats is StructureStats stats)
                {
                    Vector3 size = stats.BoundsSize;
                    ImGui.Text($"BLOCKS {stats.BlockCount}  |  MASS {stats.TotalMass:0.0}");
                    ImGui.Text($"BOUNDS {size.X:0.00} × {size.Y:0.00} × {size.Z:0.00} m");
                    ImGui.Text($"HEALTH {stats.TotalHealth} / {stats.MaxHealth} HP  |  DISCONNECTED {stats.DisconnectedCount}");
                }

                if (scene.IsNetworked)
                {
                    if (scene.BlueprintImportAwaitingSync)
                    {
                        ImGui.TextWrapped("Сервер подтвердил замену корабля. Ожидается полная синхронизация геометрии верфи...");
                    }
                    else if (scene.BlueprintPreviewPending)
                    {
                        ImGui.TextWrapped("Сервер получает и проверяет чертёж. Текущая серверная верфь пока не меняется.");
                    }
                    else if (scene.BlueprintPreviewServerApproved && scene.CanApplyBlueprintPreview)
                    {
                        ImGui.TextWrapped("SERVER VALIDATED  |  IMPORT READY");
                        if (ImGui.Button("CONFIRM SERVER IMPORT##blueprint-apply"u8))
                            scene.ApplyBlueprintPreview();
                    }
                    else
                    {
                        ImGui.TextWrapped("Предпросмотр ещё не прошёл серверную проверку.");
                    }
                }
                else if (scene.CanApplyBlueprintPreview && !busy
                    && ImGui.Button("APPLY TO PRIVATE SHIP##blueprint-apply"))
                {
                    scene.ApplyBlueprintPreview();
                }

                if (!busy && !scene.BlueprintImportAwaitingSync
                    && ImGui.Button("CANCEL PREVIEW##blueprint-cancel"))
                    scene.CancelBlueprintPreview();
            }

            ImGui.Separator();
            ImGui.TextWrapped(scene.BlueprintStatus);
        }
        ImGui.End();
    }

    private static unsafe void DrawBlueprintNameInput()
    {
        fixed (byte* labelPointer = BlueprintNameLabel)
        fixed (byte* hintPointer = BlueprintNameHint)
        fixed (byte* bufferPointer = BlueprintName.Buffer)
        {
            if (ImGui.PInvoke.InputTextWithHint(
                labelPointer,
                hintPointer,
                bufferPointer,
                (nuint)BlueprintName.Capacity,
                default,
                0,
                null))
            {
                BlueprintName.EvaluateLength();
            }
        }
    }

    private static unsafe void DrawBlueprintFilePathInput(
        ImInputString value,
        byte[] label,
        byte[] hint)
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

    private static void DrawGameplay(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        ImGui.SetNextWindowPos(new float2(16, 16), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(340, 210), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / FLIGHT"u8))
        {
            ImGui.Text("SHIP CONTROL ACTIVE"u8);
            ImGui.Separator();
            ImGui.Text("MOUSE  AIM SHIP DIRECTION"u8);
            ImGui.Text("RMB  RESERVED FOR FUTURE FIRE"u8);
            ImGui.Text("W / S  FORWARD / REVERSE"u8);
            ImGui.Text("A / D  LEFT / RIGHT"u8);
            ImGui.Text("X / Z  ROLL LEFT / RIGHT"u8);
            ImGui.Text("THRUSTERS  AUTOMATIC"u8);
            ImGui.Separator();
            ImGui.Text("B  RETURN TO PRIVATE SHIPYARD  |  F2  DEVELOPER CONSOLE"u8);
            ImGui.Text("F2  DEVELOPER CONSOLE  |  F3  TEST ARENA  |  F4  TELEMETRY"u8);

            if (scene.DebugArenaAvailable)
            {
                bool arenaVisible = scene.DebugArenaVisible;
                if (ImGui.Checkbox("SHOW TEST ARENA"u8, ref arenaVisible))
                    scene.SetDebugArenaVisible(arenaVisible);
            }
            else
            {
                ImGui.Text("PRESS F3 TO RETURN HOME AND OPEN TEST ARENA"u8);
            }

            bool telemetryVisible = scene.DebugTelemetryVisible;
            if (ImGui.Checkbox("SHOW PHYSICS TELEMETRY"u8, ref telemetryVisible))
                scene.SetDebugTelemetryVisible(telemetryVisible);
        }
        ImGui.End();

        ImGui.SetNextWindowPos(new float2(370, 16), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(350, 300), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("ENGINE ACTIVITY / PREVIEW"u8))
        {
            ShipEngineFeedback feedback = scene.EngineFeedback;
            ShipManeuveringStats limits = scene.ManeuveringStats;
            ImGui.Text($"THRUST  {feedback.TranslationActivity:P0}");
            ImGui.Text($"PITCH   {feedback.PitchActivity:P0}");
            ImGui.Text($"  MAX +{limits.Pitch.Positive * (180f / MathF.PI):0} / -{limits.Pitch.Negative * (180f / MathF.PI):0} deg/s");
            ImGui.Text($"YAW     {feedback.YawActivity:P0}");
            ImGui.Text($"  MAX +{limits.Yaw.Positive * (180f / MathF.PI):0} / -{limits.Yaw.Negative * (180f / MathF.PI):0} deg/s");
            ImGui.Text($"ROLL    {feedback.RollActivity:P0}");
            ImGui.Text($"  MAX +{limits.Roll.Positive * (180f / MathF.PI):0} / -{limits.Roll.Negative * (180f / MathF.PI):0} deg/s");
            ImGui.Separator();
            ImGui.Text("ACTIVE ACTUATORS"u8);
            if (feedback.ActiveActuators.Count == 0)
                ImGui.Text("NO ENGINE OUTPUT"u8);
            else
            {
                foreach (ShipActuatorInfluence actuator in feedback.ActiveActuators)
                    ImGui.Text($"{actuator.Role} #{actuator.InstanceId}  {actuator.Maneuver}  {actuator.Activity:P0}");
            }
            ImGui.Text("ACTIVE BLOCKS PULSE ORANGE ON SHIP"u8);
            ImGui.Text("CLIENT-SIDE ESTIMATE, NOT SERVER TELEMETRY"u8);
        }
        ImGui.End();

        ImGui.SetNextWindowPos(
            new float2(Math.Max(16, viewportWidth - 350), Math.Max(16, viewportHeight - 174)),
            ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(334, 158), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / COMBAT STATUS"u8))
        {
            ImGui.Text("HULL INTEGRITY"u8);
            ImGui.Text($"HULL   {scene.HullHealth} / {scene.HullMaxHealth} HP");
            ImGui.Text($"CORE   {scene.CoreHealth} / {scene.CoreMaxHealth} HP");
            ImGui.Separator();

            int weaponModules = scene.WeaponModuleCount;
            ImGui.Text(weaponModules > 0
                ? $"WEAPONS  {weaponModules} MODULE(S) INSTALLED"
                : "WEAPONS  NONE — SHIP IS UNARMED");
            ImGui.Text($"ACTIVE GROUP  {scene.ActiveWeaponGroup}  (KEYS 1-9)");
            if (!scene.IsNetworked)
                ImGui.Text("FIRE CONTROL  LOCAL TEST MODE"u8);
            else if (scene.WeaponCommandPending)
                ImGui.Text("FIRE CONTROL  WAITING FOR SERVER"u8);
            else
                ImGui.Text("FIRE CONTROL  SERVER AUTHORITATIVE"u8);

            if (scene.HasCombatFeedback)
            {
                ImGui.Separator();
                if (scene.CombatFeedbackAccepted)
                    ImGui.Text("COMBAT FEEDBACK / CONFIRMED"u8);
                else
                    ImGui.Text("COMBAT FEEDBACK / WARNING"u8);
                ImGui.TextWrapped(scene.CombatFeedbackText);
            }
        }
        ImGui.End();

        if (!scene.DebugTelemetryVisible)
            return;

        ImGui.SetNextWindowPos(new float2(16, 240), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(330, 204), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("PHYSICS / TEST STAND"u8))
        {
            ImGui.Text($"SPEED      {scene.DebugSpeedMetersPerSecond,8:0.00} m/s");
            ImGui.Text($"            {scene.DebugSpeedKilometersPerHour,8:0.0} km/h");
            ImGui.Text($"ACCEL      {scene.DebugAccelerationMetersPerSecondSquared,8:0.00} m/s^2");
            ImGui.Text($"ANGULAR    {scene.DebugAngularSpeedDegreesPerSecond,8:0.0} deg/s");

            Vector3 velocity = scene.DebugMeasuredVelocity;
            Vector3 position = scene.DebugPosition;
            ImGui.Separator();
            ImGui.Text($"VELOCITY   {velocity.X:0.00}, {velocity.Y:0.00}, {velocity.Z:0.00}");
            ImGui.Text($"POSITION   {position.X:0.0}, {position.Y:0.0}, {position.Z:0.0}");
            ImGui.Separator();
            ImGui.Text(scene.DebugTelemetrySource);
            ImGui.Text("ARENA VISUALS: CLIENT-SIDE RENDER"u8);
            ImGui.Text(scene.DebugArenaServerCollisionAvailable
                ? "OBSTACLE COLLISION: SERVER-AUTHORITATIVE"
                : scene.DebugArenaAvailable
                    ? "COLLISION: LOCAL MODE (NO SERVER)"
                    : "COLLISION: HOME SECTOR ONLY");
        }
        ImGui.End();
    }

    /// <summary>Показывает полное содержимое трюма, полученное от сервера.</summary>
    private static void DrawCargo(ShipBuilderScene scene, int viewportWidth)
    {
        ImGui.SetNextWindowPos(new float2(Math.Max(16, viewportWidth - 350), 16), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(320, 310), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / CARGO"u8))
        {
            ImGui.Text("CARGO HOLD"u8);
            ImGui.Separator();
            ImGui.Text($"CAPACITY  {scene.CargoUsedCapacity} / {scene.CargoCapacity}");
            ImGui.Text(scene.IsNetworked
                ? scene.HasCargoSnapshot ? "STATE  SERVER SYNCHRONIZED" : "STATE  EMPTY"
                : "STATE  LOCAL TEST");

            if (scene.CargoResources.Count == 0)
            {
                ImGui.Text("NO RESOURCES STORED"u8);
            }
            else
            {
                foreach (CargoResourceState resource in scene.CargoResources)
                {
                    string name = resource.ResourceId switch
                    {
                        "iron_ore" => "IRON ORE",
                        _ => resource.ResourceId.ToUpperInvariant()
                    };
                    ImGui.Text($"{name}  {resource.Amount}");
                }
            }

            ImGui.Separator();
            ImGui.Text("E  MINE ASTEROID");
            ImGui.Text("G  DELIVER CARGO TO OUTPOST");
            ImGui.Text("H  REPAIR SHIP (1 IRON ORE / 10 HP)");
            ImGui.Separator();
            if (scene.HasStationStorageSnapshot)
            {
                ImGui.Text($"OUTPOST STORAGE  {scene.StationStorageUsedCapacity} / {scene.StationStorageCapacity}");
                if (scene.StationStorageResources.Count == 0)
                {
                    ImGui.Text("NO RESOURCES STORED AT OUTPOST"u8);
                }
                else
                {
                    foreach (CargoResourceState resource in scene.StationStorageResources)
                    {
                        string name = resource.ResourceId switch
                        {
                            "iron_ore" => "IRON ORE",
                            _ => resource.ResourceId.ToUpperInvariant()
                        };
                        ImGui.Text($"{name}  {resource.Amount}");
                    }
                }
            }
            else
            {
                ImGui.Text("AIM AT AN OUTPOST TO DELIVER");
                ImGui.Text("OUTPOST NOT IN CURRENT INTEREST");
            }
        }
        ImGui.End();
    }

    private static void DrawSectorChat(ShipBuilderScene scene, int viewportWidth, int viewportHeight)
    {
        float x = scene.Mode == ClientGameMode.Builder ? 278f : 16f;
        ImGui.SetNextWindowPos(new float2(x, Math.Max(16, viewportHeight - 250)), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(430, 226), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("STARFORGE / ЧАТ СЕКТОРА"u8))
        {
            ImGui.Text("Сообщения видны всем игрокам этого сектора."u8);
            ImGui.Separator();

            int firstLine = Math.Max(0, scene.ChatHistory.Count - 5);
            if (scene.ChatHistory.Count == 0)
            {
                ImGui.Text("Пока нет сообщений. Поздоровайтесь с другими пилотами."u8);
            }
            else
            {
                for (int i = firstLine; i < scene.ChatHistory.Count; i++)
                {
                    ChatLine line = scene.ChatHistory[i];
                    ImGui.Text($"[{line.SentAtUtc.ToLocalTime():HH:mm}] {line.SenderName}");
                    ImGui.TextWrapped(line.Text);
                }
            }

            ImGui.Separator();
            DrawChatInput();
            if (ImGui.Button("ОТПРАВИТЬ"u8))
            {
                if (scene.SendChatMessage(ChatDraft.ToString()))
                {
                    ChatDraft.Buffer[0] = 0;
                    ChatDraft.EvaluateLength();
                }
            }
        }
        ImGui.End();
    }

    private static unsafe void DrawChatInput()
    {
        fixed (byte* labelPointer = ChatInputLabel)
        fixed (byte* hintPointer = ChatInputHint)
        fixed (byte* bufferPointer = ChatDraft.Buffer)
        {
            if (ImGui.PInvoke.InputTextWithHint(
                labelPointer,
                hintPointer,
                bufferPointer,
                (nuint)ChatDraft.Capacity,
                default,
                0,
                null))
            {
                ChatDraft.EvaluateLength();
            }
        }
    }

}
