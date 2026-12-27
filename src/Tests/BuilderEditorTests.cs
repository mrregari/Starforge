using System.Numerics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Brutal.GlfwApi;
using Engine.Camera;
using Engine.Parameters;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Components;
using GameShared.Networking;
using Starforge.Client;
using Starforge.Client.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BuilderEditorTests
{
    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: block_core
            name: Core
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "100"
                  isCore: "true"
                  buildable: "false"
            """);
        prototypes.LoadYaml("""
            id: block_hull
            name: Hull
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "50"
                  buildable: "true"
            """);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        return BlockRegistry.Build(prototypes, factories);
    }

    private static (float X, float Y, long InstanceId) FindBuilderHit(
        ShipBuilderScene scene,
        IReadOnlySet<long> allowedInstanceIds,
        long excludedInstanceId = 0)
    {
        const float width = 1280f;
        const float height = 720f;

        for (int y = 0; y <= (int)height; y += 4)
        for (int x = 0; x <= (int)width; x += 4)
        {
            if (!scene.Camera.TryCreateScreenRay(
                    x, y, width, height, out Vector3 origin, out Vector3 direction)
                || !scene.Ship.RaycastSpatial(
                    origin, direction, 20f, out SpatialBlockRaycastHit hit, includeLegacy: true)
                || !allowedInstanceIds.Contains(hit.Block.InstanceId)
                || hit.Block.InstanceId == excludedInstanceId)
                continue;

            return (x, y, hit.Block.InstanceId);
        }

        throw new InvalidOperationException("Не удалось найти видимый блок для теста редактора.");
    }

    [Fact]
    public void ClientMixedBlockRemoveCommand_ValidatesGridCoordinatesAndSpatialIds()
    {
        var command = new ClientMixedBlockRemoveCommand(
            NetworkMessageTypes.RemoveMixedBlocks,
            RequestId: 1,
            LegacyCells: [new BlockCell(4, 5, 6)],
            SpatialInstanceIds: [12]);

        Assert.True(command.IsValid);
        Assert.False((command with { LegacyCells = [new BlockCell(4, 5, 6), new BlockCell(4, 5, 6)] }).IsValid);
        Assert.False((command with { SpatialInstanceIds = [12, 12] }).IsValid);
        Assert.False((command with { SpatialInstanceIds = [0] }).IsValid);
        Assert.False((command with { LegacyCells = [], SpatialInstanceIds = [] }).IsValid);
    }

    [Fact]
    public void ShipBuilderScene_RemoveToolDeletesExistingSelectionBeforeCursorTarget()
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        var scene = new ShipBuilderScene(registry);

        // Оставляем ядро и создаём два независимых блока, чтобы удаление одного
        // не могло снести второй как отсоединённую часть.
        var starterBlocks = new List<(int X, int Y, int Z)>();
        for (int z = 0; z < scene.Ship.Grid.SizeZ; z++)
        for (int y = 0; y < scene.Ship.Grid.SizeY; y++)
        for (int x = 0; x < scene.Ship.Grid.SizeX; x++)
        {
            if ((x, y, z) != scene.Ship.Core && !scene.Ship.Grid.GetBlock(x, y, z).IsAir)
                starterBlocks.Add((x, y, z));
        }
        scene.Ship.RemoveBlocks(starterBlocks);

        // Убираем оставшиеся пространственные двигатели стартового корабля:
        // тест должен проверять только контакт с ядром, без посторонних OBB.
        long coreInstanceId = scene.Ship.CoreSpatialInstanceId;
        foreach (SpatialBlock block in scene.Ship.SpatialBlocks
                     .Where(block => block.InstanceId != coreInstanceId)
                     .ToArray())
        {
            scene.Ship.TryRemoveSpatialBlock(block.InstanceId);
        }

        Assert.Equal(1, scene.Ship.SpatialBlockCount);

        ushort hullId = registry.Get("block_hull").Id;
        Vector3 positiveNeighbor = scene.Ship.CellToLocal(
            scene.Ship.Core.X + 1, scene.Ship.Core.Y, scene.Ship.Core.Z);
        Vector3 nextPositiveNeighbor = scene.Ship.CellToLocal(
            scene.Ship.Core.X + 2, scene.Ship.Core.Y, scene.Ship.Core.Z);
        Vector3 negativeNeighbor = scene.Ship.CellToLocal(
            scene.Ship.Core.X - 1, scene.Ship.Core.Y, scene.Ship.Core.Z);
        Assert.True(scene.Ship.TryPlaceSpatialBlocks(
        [
            new SpatialBlockPlacement(hullId, new BlockInstanceGeometry(
                positiveNeighbor, BlockDimensions.Unit, Quaternion.Identity)),
            new SpatialBlockPlacement(hullId, new BlockInstanceGeometry(
                nextPositiveNeighbor, BlockDimensions.Unit, Quaternion.Identity)),
            new SpatialBlockPlacement(hullId, new BlockInstanceGeometry(
                negativeNeighbor, BlockDimensions.Unit, Quaternion.Identity))
        ], out long[] placedIds));
        Assert.Equal(3, placedIds.Length);

        // Два положительных блока образуют одну группу; третий блок остаётся отдельной целью под курсором.
        var selectedGroupIds = new HashSet<long> { placedIds[0], placedIds[1] };
        var selectedGroupHit = FindBuilderHit(scene, selectedGroupIds);
        var cursorTarget = FindBuilderHit(scene, new HashSet<long> { placedIds[2] });

        var input = new InputState();
        input.OnCursorPos(selectedGroupHit.X, selectedGroupHit.Y);
        input.OnKey(GlfwKey.LeftShift, GlfwKeyAction.Press);
        input.OnMouseButton(GlfwMouseButton.Middle, GlfwButtonAction.Press);
        input.OnKey(GlfwKey.LeftShift, GlfwKeyAction.Release);
        scene.Update(input, 1f / 60f);
        Assert.Equal(2, scene.SelectedBlockCount);
        Assert.All(selectedGroupIds, id => Assert.True(scene.Ship.TryGetSpatialBlock(id, out _)));

        // После переключения инструмента курсор наведен на другой блок.
        // Удалить нужно всю ранее выделенную группу, а не объект под курсором.
        scene.SetBuilderTool(ShipBuilderTool.Remove);
        input.OnCursorPos(cursorTarget.X, cursorTarget.Y);
        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Press);
        scene.Update(input, 1f / 60f);

        Assert.All(selectedGroupIds, id => Assert.False(scene.Ship.TryGetSpatialBlock(id, out _)));
        Assert.True(scene.Ship.TryGetSpatialBlock(placedIds[2], out _));
        Assert.Equal(0, scene.SelectedBlockCount);

        // Если выделения нет, инструмент удаляет одиночный блок под курсором.
        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Release);
        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Press);
        scene.Update(input, 1f / 60f);
        Assert.False(scene.Ship.TryGetSpatialBlock(placedIds[2], out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShipBuilderScene_ChangesSelectionOnlyAfterServerRemovalResult(bool accepted)
    {
        GameContent gameContent = ContentLoader.Load();
        BlockRegistry registry = gameContent.Blocks;
        Guid playerId = Guid.NewGuid();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        Task rejectRemovalAsync = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using TcpClient peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using NetworkStream stream = peer.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            string? handshakeLine = await reader.ReadLineAsync(timeout.Token);
            Assert.False(string.IsNullOrWhiteSpace(handshakeLine));
            ClientHandshake handshake = JsonSerializer.Deserialize<ClientHandshake>(handshakeLine!, jsonOptions)
                ?? throw new InvalidDataException("Пустой тестовый handshake.");
            Assert.True(handshake.LocalOffline);

            var handshakeResponse = new ServerHandshakeResponse(
                Accepted: true,
                ProtocolVersion: NetworkProtocol.Version,
                ContentHash: gameContent.Hash,
                Message: "Local test",
                PlayerId: playerId);
            await writer.WriteLineAsync(JsonSerializer.Serialize(handshakeResponse, jsonOptions));

            ClientSpatialBlockRemoveCommand? command = null;
            for (int attempt = 0; attempt < 32; attempt++)
            {
                string? commandLine = await reader.ReadLineAsync(timeout.Token);
                Assert.False(string.IsNullOrWhiteSpace(commandLine));

                using JsonDocument message = JsonDocument.Parse(commandLine!);
                string? messageType = message.RootElement.TryGetProperty("type", out JsonElement typeElement)
                    ? typeElement.GetString()
                    : null;
                if (messageType != NetworkMessageTypes.RemoveSpatialBlocks)
                    continue;

                command = JsonSerializer.Deserialize<ClientSpatialBlockRemoveCommand>(
                    commandLine!, jsonOptions);
                break;
            }

            Assert.NotNull(command);
            Assert.True(command!.IsValid);
            Assert.NotEmpty(command.InstanceIds!);

            var rejected = new ServerMessage(
                NetworkMessageTypes.CommandResult,
                RequestId: command.RequestId,
                Accepted: accepted,
                Message: accepted
                    ? "Тестовое удаление подтверждено."
                    : "Тестовое отклонение: геометрия уже изменилась.");
            await writer.WriteLineAsync(JsonSerializer.Serialize(rejected, jsonOptions));
        });

        using TcpGameClient client = await TcpGameClient.ConnectLocalOfflineAsync(
            IPAddress.Loopback.ToString(),
            port,
            gameContent.Hash,
            "Removal Test");
        var scene = new ShipBuilderScene(registry, client);
        var input = new InputState();

        // Isolate the core and add one known freeform block so the raycast target
        // is visible and the scene uses the spatial-removal request path.
        var starterCells = new List<(int X, int Y, int Z)>();
        for (int z = 0; z < scene.Ship.Grid.SizeZ; z++)
        for (int y = 0; y < scene.Ship.Grid.SizeY; y++)
        for (int x = 0; x < scene.Ship.Grid.SizeX; x++)
        {
            if ((x, y, z) != scene.Ship.Core && !scene.Ship.Grid.GetBlock(x, y, z).IsAir)
                starterCells.Add((x, y, z));
        }
        scene.Ship.RemoveBlocks(starterCells);
        long coreInstanceId = scene.Ship.CoreSpatialInstanceId;
        foreach (SpatialBlock block in scene.Ship.SpatialBlocks
                     .Where(block => block.InstanceId != coreInstanceId)
                     .ToArray())
        {
            scene.Ship.TryRemoveSpatialBlock(block.InstanceId);
        }

        ushort hullId = registry.Get("block_hull").Id;
        Vector3 placementCenter = scene.Ship.CellToLocal(
            scene.Ship.Core.X + 1, scene.Ship.Core.Y, scene.Ship.Core.Z);
        Assert.True(scene.Ship.TryPlaceSpatialBlocks(
        [
            new SpatialBlockPlacement(
                hullId,
                new BlockInstanceGeometry(placementCenter, BlockDimensions.Unit, Quaternion.Identity))
        ], out long[] placedIds));
        long targetInstanceId = Assert.Single(placedIds);
        var hit = FindBuilderHit(scene, new HashSet<long> { targetInstanceId });

        input.OnCursorPos(hit.X, hit.Y);
        input.OnMouseButton(GlfwMouseButton.Middle, GlfwButtonAction.Press);
        scene.Update(input, 1f / 60f, 1280f, 720f);
        Assert.Equal(1, scene.SelectedBlockCount);

        scene.SetBuilderTool(ShipBuilderTool.Remove);
        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Press);
        scene.Update(input, 1f / 60f, 1280f, 720f);

        Assert.True(scene.BuilderRemovalPending);
        Assert.Equal(1, scene.SelectedBlockCount);

        await rejectRemovalAsync;
        using var resultTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (scene.BuilderRemovalPending)
        {
            scene.Update(input, 1f / 60f, 1280f, 720f);
            await Task.Delay(10, resultTimeout.Token);
        }

        Assert.Equal(accepted ? 0 : 1, scene.SelectedBlockCount);
    }

    [Fact]
    public void ShipBuilderScene_EscapeCancelsActiveToolBeforeClearingSelection()
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        var scene = new ShipBuilderScene(registry);

        scene.SetBuilderTool(ShipBuilderTool.Remove);

        Assert.Equal(ShipBuilderTool.Remove, scene.ActiveTool);
        Assert.True(scene.CancelCurrentAction());
        Assert.Equal(ShipBuilderTool.Select, scene.ActiveTool);
        Assert.False(scene.CancelCurrentAction());
    }

    [Fact]
    public void ShipBuilderScene_GameplayCrosshairStaysCenteredWhileCameraMovesImmediately()
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        var scene = new ShipBuilderScene(registry);
        var input = new InputState();

        input.OnKey(GlfwKey.B, GlfwKeyAction.Press);
        scene.Update(input, 1f / 60f, 1280f, 720f);
        Assert.Equal(ClientGameMode.Gameplay, scene.Mode);
        Assert.True(scene.HasAimCursorPosition);
        Assert.Equal((640f, 360f), scene.AimCursorPosition);
        Vector3 initialForward = scene.Camera.Forward;

        // Once the flight cursor is captured, relative motion rotates the camera directly.
        input.OnCursorPos(100d, 100d);
        input.OnCursorPos(160d, 120d);
        scene.Update(input, 1f / 60f, 1280f, 720f);

        Assert.True(Vector3.Distance(initialForward, scene.Camera.Forward) > 0.05f,
            "The flight camera must respond directly to mouse motion instead of easing toward it.");
        Assert.Equal((640f, 360f), scene.AimCursorPosition);

        for (int i = 0; i < 60; i++)
            scene.Update(input, 1f / 60f, 1280f, 720f);

        Assert.True(scene.HasAimCursorPosition);
        Assert.Equal((640f, 360f), scene.AimCursorPosition);
    }
    [Fact]
    public void ShipBuilderScene_ImGuiKeyboardCaptureSuppressesEditorShortcuts()
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        Assert.True(registry.Buildable.Count >= 2);

        var scene = new ShipBuilderScene(registry);
        var input = new InputState();
        BlockDefinition initialSelection = scene.SelectedBlock;

        // B, number selection and Ctrl+Z can all arrive while a text input owns focus.
        input.OnKey(GlfwKey.B, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.Number2, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.LeftControl, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.Z, GlfwKeyAction.Press);

        scene.Update(
            input,
            1f / 60f,
            uiWantsMouse: false,
            uiWantsKeyboard: true);

        Assert.Equal(ClientGameMode.Builder, scene.Mode);
        Assert.Same(initialSelection, scene.SelectedBlock);
    }

    [Fact]
    public void ShipBuilderScene_TransformToolSwitchesBetweenMoveAndRotateModes()
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        var scene = new ShipBuilderScene(registry);

        scene.SetBuilderTool(ShipBuilderTool.Transform);
        Assert.Equal(ShipBuilderTool.Transform, scene.ActiveTool);
        Assert.False(scene.TransformRotateMode);

        scene.SetTransformRotateMode(true);
        Assert.Equal(ShipBuilderTool.Transform, scene.ActiveTool);
        Assert.True(scene.TransformRotateMode);

        scene.SetTransformRotateMode(false);
        Assert.Equal(ShipBuilderTool.Transform, scene.ActiveTool);
        Assert.False(scene.TransformRotateMode);
    }

    [Theory]
    [InlineData(ShipBuilderTool.Move, false)]
    [InlineData(ShipBuilderTool.Rotate, true)]
    public void ShipBuilderScene_LegacyTransformToolSelectionMapsToUnifiedTool(
        ShipBuilderTool legacyTool,
        bool expectedRotateMode)
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        var scene = new ShipBuilderScene(registry);

        scene.SetBuilderTool(legacyTool);

        Assert.Equal(ShipBuilderTool.Transform, scene.ActiveTool);
        Assert.Equal(expectedRotateMode, scene.TransformRotateMode);
    }

    [Fact]
    public void ShipBuilderGizmoMath_SnapsPositiveAndNegativeOffsetsSymmetrically()
    {
        Assert.Equal(0.25f, ShipBuilderGizmoMath.SnapOffset(0.13f, 0.25f));
        Assert.Equal(-0.25f, ShipBuilderGizmoMath.SnapOffset(-0.13f, 0.25f));
        Assert.Equal(0.5f, ShipBuilderGizmoMath.SnapOffset(0.375f, 0.25f));
        Assert.Equal(-0.5f, ShipBuilderGizmoMath.SnapOffset(-0.375f, 0.25f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShipBuilderGizmoMath.SnapOffset(float.NaN, 0.25f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShipBuilderGizmoMath.SnapOffset(1f, 0f));
    }

    [Fact]
    public void ShipBuilderGizmoMath_IntersectsRayWithDragPlane()
    {
        bool hit = ShipBuilderGizmoMath.TryIntersectRayPlane(
            new Vector3(1f, 2f, 5f),
            -Vector3.UnitZ,
            Vector3.Zero,
            Vector3.UnitZ,
            out Vector3 intersection,
            out float distance);

        Assert.True(hit);
        Assert.Equal(new Vector3(1f, 2f, 0f), intersection);
        Assert.Equal(5f, distance, 4);

        Assert.False(ShipBuilderGizmoMath.TryIntersectRayPlane(
            Vector3.Zero, Vector3.UnitX,
            Vector3.UnitY, Vector3.UnitY,
            out _, out _));
    }

    [Fact]
    public void ShipBuilderGizmoMath_RaySelectsAxisSegmentAndRejectsNearbyMisses()
    {
        bool hit = ShipBuilderGizmoMath.TryRaycastAxisSegment(
            new Vector3(0.5f, 0.1f, 5f),
            -Vector3.UnitZ,
            Vector3.Zero,
            Vector3.UnitX,
            1f,
            0.2f,
            out float distance);

        Assert.True(hit);
        Assert.Equal(5f, distance, 4);

        Assert.False(ShipBuilderGizmoMath.TryRaycastAxisSegment(
            new Vector3(0.5f, 0.4f, 5f),
            -Vector3.UnitZ,
            Vector3.Zero,
            Vector3.UnitX,
            1f,
            0.2f,
            out _));
    }

    [Fact]
    public void InputState_TracksLeftMouseDragLifetime()
    {
        var input = new InputState();
        Assert.False(input.IsLeftMouseDown);

        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Press);
        Assert.True(input.IsLeftMouseDown);

        input.OnMouseButton(GlfwMouseButton.Left, GlfwButtonAction.Release);
        Assert.False(input.IsLeftMouseDown);
    }

    [Fact]
    public void ShipMouseSteering_RightAndUpMotionTurnShipInTheExpectedDirection()
    {
        (float pitch, float yaw) = ShipMouseSteering.FromRelativeMotion(
            deltaX: 12f,
            deltaY: -12f,
            deltaSeconds: 1f / 60f);

        Assert.True(yaw < 0f, "Moving the mouse right must turn the ship nose right.");
        Assert.True(pitch > 0f, "Moving the mouse up must raise the ship nose.");

        Vector3 forwardAfterYaw = Vector3.Transform(
            -Vector3.UnitZ,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        Vector3 forwardAfterPitch = Vector3.Transform(
            -Vector3.UnitZ,
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch));

        Assert.True(forwardAfterYaw.X > 0f);
        Assert.True(forwardAfterPitch.Y > 0f);
    }

    [Fact]
    public void ShipMouseSteering_ClampsFastMotionAndIgnoresInvalidDeltas()
    {
        (float pitch, float yaw) = ShipMouseSteering.FromRelativeMotion(
            100_000f, -100_000f, 1f / 60f);

        Assert.Equal(-1f, yaw);
        Assert.Equal(1f, pitch);
        Assert.Equal(default, ShipMouseSteering.FromRelativeMotion(float.NaN, 0f, 1f / 60f));
        Assert.Equal(default, ShipMouseSteering.FromRelativeMotion(0f, float.PositiveInfinity, 1f / 60f));
    }

    [Fact]
    public void ViewUpDirectionTracksShipNormalInsteadOfWorldHorizon()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.Yaw = 0f;
        camera.Pitch = 0f;

        Quaternion shipRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f);
        Vector3 shipNormal = Vector3.Transform(Vector3.UnitY, shipRotation);
        camera.SetViewUpDirection(shipNormal);

        Assert.True(Vector3.Dot(camera.Up, shipNormal) > 0.9999f);
        Assert.True(MathF.Abs(camera.Up.Y) < 0.001f);
        Assert.InRange(MathF.Abs(Vector3.Dot(camera.Forward, camera.Up)), 0f, 0.0001f);
        Assert.InRange(MathF.Abs(Vector3.Dot(camera.Right, camera.Up)), 0f, 0.0001f);
    }

    [Fact]
    public void FollowViewUpDirection_SmoothlyTracksRotatingShipNormal()
    {
        var camera = new FreeCamera { ViewUpFollowResponsiveness = 8f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.Yaw = 0f;
        camera.Pitch = 0f;

        Vector3 targetNormal = Vector3.UnitX;
        camera.FollowViewUpDirection(targetNormal, 0.1f);

        Assert.True(Vector3.Dot(camera.Up, Vector3.UnitY) > 0f);
        Assert.True(Vector3.Dot(camera.Up, targetNormal) > 0f);
        Assert.True(Vector3.Dot(camera.Up, targetNormal) < 0.999f);

        for (int i = 0; i < 120; i++)
            camera.FollowViewUpDirection(targetNormal, 1f / 60f);

        Assert.True(Vector3.Dot(camera.Up, targetNormal) > 0.999f);
    }

    [Fact]
    public void FreeCamera_FollowsShipOrientationSmoothlyAndPreservesOrbitDistance()
    {
        var camera = new FreeCamera { FollowResponsiveness = 10f };
        camera.BeginOrbit(Vector3.Zero, 18f);
        const float targetYaw = 1.2f;
        const float targetPitch = 0.45f;

        camera.FollowOrientation(targetYaw, targetPitch, 1f / 60f);

        Assert.InRange(camera.Yaw, 0f, targetYaw);
        Assert.InRange(camera.Pitch, 0f, targetPitch);
        Assert.NotEqual(targetYaw, camera.Yaw);
        Assert.NotEqual(targetPitch, camera.Pitch);
        Assert.InRange(Vector3.Distance(camera.Position, camera.OrbitTarget), 17.999f, 18.001f);

        for (int i = 0; i < 120; i++)
            camera.FollowOrientation(targetYaw, targetPitch, 1f / 60f);

        Assert.InRange(MathF.Abs(camera.Yaw - targetYaw), 0f, 0.001f);
        Assert.InRange(MathF.Abs(camera.Pitch - targetPitch), 0f, 0.001f);
    }

    [Fact]
    public void FreeCamera_FollowsShortestYawPathAcrossAngleWrap()
    {
        var camera = new FreeCamera { FollowResponsiveness = 10f };
        camera.BeginOrbit(Vector3.Zero, 10f);
        camera.Yaw = -MathF.PI + 0.1f;

        camera.FollowOrientation(MathF.PI - 0.1f, 0f, 1f / 60f);

        Assert.True(camera.Yaw < -MathF.PI + 0.1f);
        Assert.True(camera.Yaw > -MathF.PI - 0.1f);
    }

    [Fact]
    public void FreeCamera_OrbitsAroundTargetAndKeepsDistance()
    {
        var target = new Vector3(4f, -2f, 7f);
        var camera = new FreeCamera { MouseSensitivity = 0.01f };
        camera.BeginOrbit(target, 15f);

        camera.Rotate(30f, -12f);

        Assert.True(camera.IsOrbiting);
        Assert.Equal(target, camera.OrbitTarget);
        Assert.InRange(Vector3.Distance(camera.Position, target), 14.999f, 15.001f);
        Assert.InRange(Vector3.Distance(camera.Forward, Vector3.Normalize(target - camera.Position)), 0f, 0.0001f);
    }

    [Fact]
    public void FreeCamera_ScreenRayAtViewportCenterMatchesCameraForward()
    {
        var camera = new FreeCamera { MouseSensitivity = 0.01f };
        camera.BeginOrbit(new Vector3(3f, -2f, 5f), 18f);

        bool created = camera.TryCreateScreenRay(
            640f, 360f, 1280f, 720f,
            out Vector3 origin,
            out Vector3 direction);

        Assert.True(created);
        Assert.Equal(camera.Position, origin);
        Assert.InRange(Vector3.Distance(direction, camera.Forward), 0f, 0.0001f);
        Assert.InRange(direction.Length(), 0.9999f, 1.0001f);
    }

    [Fact]
    public void FreeCamera_ScreenRayMovesWithCursorAcrossViewport()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 20f);

        Assert.True(camera.TryCreateScreenRay(640f, 360f, 1280f, 720f, out _, out Vector3 center));
        Assert.True(camera.TryCreateScreenRay(1120f, 360f, 1280f, 720f, out _, out Vector3 right));
        Assert.True(camera.TryCreateScreenRay(640f, 90f, 1280f, 720f, out _, out Vector3 top));
        Assert.True(camera.TryCreateScreenRay(640f, 630f, 1280f, 720f, out _, out Vector3 bottom));

        Assert.True(Vector3.Dot(right, camera.Right) > Vector3.Dot(center, camera.Right));
        Assert.True(Vector3.Dot(top, camera.Up) > Vector3.Dot(center, camera.Up));
        Assert.True(Vector3.Dot(bottom, camera.Up) < Vector3.Dot(center, camera.Up));
    }

    [Fact]
    public void FreeCamera_ScreenRayRejectsInvalidViewportAndCursorCoordinates()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 10f);

        Assert.False(camera.TryCreateScreenRay(10f, 10f, 0f, 720f, out _, out _));
        Assert.False(camera.TryCreateScreenRay(float.NaN, 10f, 1280f, 720f, out _, out _));
        Assert.False(camera.TryCreateScreenRay(1281f, 10f, 1280f, 720f, out _, out _));
    }

    [Fact]
    public void FreeCamera_ZoomChangesOrbitDistanceWithoutMovingTarget()
    {
        var target = new Vector3(1f, 2f, 3f);
        var camera = new FreeCamera();
        camera.BeginOrbit(target, 20f);

        camera.Zoom(1f);

        Assert.Equal(target, camera.OrbitTarget);
        Assert.True(camera.OrbitDistance < 20f);
        Assert.InRange(Vector3.Distance(camera.Position, target), camera.OrbitDistance - 0.001f, camera.OrbitDistance + 0.001f);
    }

    [Fact]
    public void FreeCamera_ClampsZoomAndPitchToFiniteOrbit()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 10f);

        camera.Zoom(10_000f);
        Assert.Equal(3f, camera.OrbitDistance, 3);

        camera.Zoom(-10_000f);
        Assert.Equal(250f, camera.OrbitDistance, 3);

        camera.Rotate(0f, -100_000f);
        Assert.InRange(camera.Pitch, -1.553344f, 1.553344f);
        Assert.True(float.IsFinite(camera.Position.X));
        Assert.True(float.IsFinite(camera.Position.Y));
        Assert.True(float.IsFinite(camera.Position.Z));
    }

    [Fact]
    public void BlockStructure_PlacesConnectedBatchAtomically()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        bool placed = structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (5, 3, 3, hull),
        ]);

        Assert.True(placed);
        Assert.Equal(3, structure.Stats.BlockCount);
        Assert.True(structure.IsConnected(4, 3, 3));
        Assert.True(structure.IsConnected(5, 3, 3));
    }

    [Fact]
    public void BlockStructure_RollsBackDisconnectedBatch()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        bool placed = structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (6, 3, 3, hull),
        ]);

        Assert.False(placed);
        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.True(structure.Grid.GetBlock(4, 3, 3).IsAir);
        Assert.True(structure.Grid.GetBlock(6, 3, 3).IsAir);
    }

    [Fact]
    public void BlockStructure_RejectsInvalidBatchWithoutPartialChanges()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        Assert.False(structure.TryPlaceBlocks([
            (4, 3, 3, hull),
            (4, 3, 3, hull),
        ]));
        Assert.False(structure.TryPlaceBlocks([
            (3, 3, 3, hull),
        ]));
        Assert.False(structure.TryPlaceBlocks([
            (99, 3, 3, hull),
        ]));

        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.True(structure.Grid.GetBlock(4, 3, 3).IsAir);
    }

    [Fact]
    public void BlockStructure_ReplaceContentsFromCopiesOnlyValidConnectedShip()
    {
        BlockRegistry registry = CreateRegistry();
        var builder = new BlockStructure("builder", 7, 7, 7, registry);
        var gameplay = new BlockStructure("gameplay", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        Assert.True(builder.TryPlaceBlocks([
            (4, 3, 3, hull),
            (5, 3, 3, hull),
        ]));
        Assert.True(builder.SetBlockParameter(4, 3, 3, "builder.test", ParameterValue.Boolean(true)));
        Assert.True(builder.TrySubdivideBlockAt(4, 3, 3, new Vector3(0.25f, 0.75f, 0.5f)));
        Assert.True(gameplay.PlaceBlockAt(2, 3, 3, hull));

        Assert.True(gameplay.TryReplaceContentsFrom(builder));
        Assert.Equal(builder.Stats.BlockCount, gameplay.Stats.BlockCount);
        Assert.True(gameplay.TryGetBlockParameters(4, 3, 3, out ParameterSet deployedParameters));
        Assert.True(deployedParameters.Get("builder.test").AsBoolean());
        Assert.True(gameplay.TryGetAdaptiveBlock(4, 3, 3, out _));
        Assert.Equal(builder.SubdivisionBudget.Consumed, gameplay.SubdivisionBudget.Consumed);
        Assert.True(gameplay.Grid.GetBlock(4, 3, 3).Id == hull);
        Assert.True(gameplay.Grid.GetBlock(2, 3, 3).IsAir);
        Assert.Equal(0, gameplay.Stats.DisconnectedCount);

        // A disconnected builder layout must never partially overwrite the live ship.
        Assert.True(builder.PlaceBlockAt(0, 0, 0, hull));
        int previousGameplayCount = gameplay.Stats.BlockCount;
        Assert.False(gameplay.TryReplaceContentsFrom(builder));
        Assert.Equal(previousGameplayCount, gameplay.Stats.BlockCount);
    }

    [Fact]
    public void RemoteShipState_RoundTripsInsideEntitySnapshot()
    {
        var remoteShip = new RemoteShipState(
            42,
            9,
            3,
            5,
            [new BlockState(4, 1, 2, 7, 85), new BlockState(4, 2, 2, 3, 40)]);
        var message = new ServerMessage(
            NetworkMessageTypes.EntitySnapshot,
            EntityRevision: 5,
            ControlledEntityId: 12,
            RemoteShips: [remoteShip]);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ServerMessage restored = JsonSerializer.Deserialize<ServerMessage>(json, options)!;

        Assert.NotNull(restored.RemoteShips);
        RemoteShipState restoredShip = Assert.Single(restored.RemoteShips);
        Assert.Equal(remoteShip.EntityId, restoredShip.EntityId);
        Assert.Equal(remoteShip.SizeX, restoredShip.SizeX);
        Assert.Equal(remoteShip.SizeY, restoredShip.SizeY);
        Assert.Equal(remoteShip.SizeZ, restoredShip.SizeZ);
        Assert.Equal(remoteShip.Blocks, restoredShip.Blocks);
    }

    [Fact]
    public void ClientBlockBatchCommand_ValidatesAndRoundTrips()
    {
        var message = new ClientBlockBatchCommand(
            NetworkMessageTypes.BatchEditBlocks,
            23,
            [new BlockEdit(3, 4, 5, 0), new BlockEdit(4, 4, 5, 0)]);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ClientBlockBatchCommand restored = JsonSerializer.Deserialize<ClientBlockBatchCommand>(json, options)!;

        Assert.True(restored.IsValid);
        Assert.Equal(message.Type, restored.Type);
        Assert.Equal(message.RequestId, restored.RequestId);
        Assert.Equal(message.Edits, restored.Edits);
        Assert.False((message with { RequestId = 0 }).IsValid);
        Assert.False((message with { Edits = [] }).IsValid);
        Assert.False((message with { Edits = [new BlockEdit(1, 1, 1, 0), new BlockEdit(2, 1, 1, 1)] }).IsValid);
    }

    [Fact]
    public void BlockStructure_MoveBlocks_TranslatesGroupAtomically()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        Assert.True(structure.TryPlaceBlocks([
            (5, 3, 3, hull),
            (5, 3, 4, hull),
            (6, 3, 3, hull),
            (7, 3, 3, hull),
        ]));

        Assert.True(structure.TryMoveBlocks([(6, 3, 3), (7, 3, 3)], 0, 0, 1));

        Assert.True(structure.Grid.GetBlock(6, 3, 3).IsAir);
        Assert.True(structure.Grid.GetBlock(7, 3, 3).IsAir);
        Assert.Equal(hull, structure.Grid.GetBlock(6, 3, 4).Id);
        Assert.Equal(hull, structure.Grid.GetBlock(7, 3, 4).Id);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void BlockStructure_MoveBlocks_RollsBackDisconnectedOrOccupiedMove()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;
        Assert.True(structure.PlaceBlockAt(5, 3, 3, hull));
        Assert.True(structure.PlaceBlockAt(6, 3, 3, hull));

        Assert.False(structure.TryMoveBlocks([(6, 3, 3)], -6, -3, -3));
        Assert.Equal(hull, structure.Grid.GetBlock(6, 3, 3).Id);
        Assert.True(structure.Grid.GetBlock(0, 0, 0).IsAir);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.PlaceBlockAt(6, 4, 3, hull));
        Assert.False(structure.TryMoveBlocks([(6, 3, 3)], 0, 1, 0));
        Assert.Equal(hull, structure.Grid.GetBlock(6, 3, 3).Id);
        Assert.Equal(hull, structure.Grid.GetBlock(6, 4, 3).Id);
    }

    [Fact]
    public void ClientBlockMoveCommand_ValidatesAndRoundTrips()
    {
        var message = new ClientBlockMoveCommand(
            NetworkMessageTypes.MoveBlocks,
            42,
            [new BlockCell(4, 3, 3), new BlockCell(5, 3, 3)],
            0, 1, 0);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ClientBlockMoveCommand restored = JsonSerializer.Deserialize<ClientBlockMoveCommand>(json, options)!;

        Assert.True(restored.IsValid);
        Assert.Equal(message.Type, restored.Type);
        Assert.Equal(message.RequestId, restored.RequestId);
        Assert.Equal(message.DeltaX, restored.DeltaX);
        Assert.Equal(message.DeltaY, restored.DeltaY);
        Assert.Equal(message.DeltaZ, restored.DeltaZ);
        Assert.Equal(message.Sources, restored.Sources);
        Assert.False((message with { RequestId = 0 }).IsValid);
        Assert.False((message with { DeltaX = 0, DeltaY = 0, DeltaZ = 0 }).IsValid);
        Assert.False((message with { Sources = [new BlockCell(4, 3, 3), new BlockCell(4, 3, 3)] }).IsValid);
    }

    [Fact]
    public void BlockStructure_CanPlaceBlockAt_RequiresEmptyBuildableCellConnectedToCore()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;

        Assert.True(structure.CanPlaceBlockAt(5, 3, 3, hull));
        Assert.False(structure.CanPlaceBlockAt(4, 3, 3, hull));
        Assert.False(structure.CanPlaceBlockAt(7, 3, 3, hull));
        Assert.False(structure.CanPlaceBlockAt(-1, 3, 3, hull));
        Assert.True(structure.PlaceBlockAt(5, 3, 3, hull));
        Assert.False(structure.CanPlaceBlockAt(5, 3, 3, hull));
    }

    [Fact]
    public void BlockStructure_CanMoveBlocks_PredictsConnectivityWithoutMutatingGrid()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;
        Assert.True(structure.TryPlaceBlocks([
            (5, 3, 3, hull),
            (5, 3, 4, hull),
            (6, 3, 3, hull),
            (7, 3, 3, hull),
        ]));

        Assert.True(structure.CanMoveBlocks([(6, 3, 3), (7, 3, 3)], 0, 0, 1));
        Assert.Equal(hull, structure.Grid.GetBlock(6, 3, 3).Id);
        Assert.Equal(hull, structure.Grid.GetBlock(7, 3, 3).Id);
        Assert.True(structure.Grid.GetBlock(6, 3, 4).IsAir);

        Assert.False(structure.CanMoveBlocks([(6, 3, 3)], 0, 1, 0));
        Assert.False(structure.CanMoveBlocks([(6, 3, 3)], -20, 0, 0));
    }
    [Fact]
    public void BlockStructure_RotateBlocks_RotatesGroupAndPreservesBlockState()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 9, 9, registry);
        ushort hull = registry.Get("block_hull").Id;
        Assert.True(structure.TryPlaceBlocks([
            (5, 4, 4, hull),
            (6, 4, 4, hull),
        ]));
        Assert.True(structure.SetBlockParameter(6, 4, 4, "test.flag", ParameterValue.Boolean(true)));
        Assert.True(structure.TrySubdivideBlockAt(6, 4, 4, new Vector3(0.25f, 0.75f, 0.5f)));

        var sources = new[] { (5, 4, 4), (6, 4, 4) };
        var pivot = (5, 4, 4);
        Assert.True(structure.CanRotateBlocks(sources, pivot, BlockRotationAxis.Z, 1));
        Assert.Equal(hull, structure.Grid.GetBlock(6, 4, 4).Id); // preview is non-mutating
        Assert.True(structure.TryRotateBlocks(sources, pivot, BlockRotationAxis.Z, 1));

        Assert.True(structure.Grid.GetBlock(6, 4, 4).IsAir);
        Assert.Equal(hull, structure.Grid.GetBlock(5, 5, 4).Id);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
        Assert.True(structure.TryGetBlockParameters(5, 5, 4, out ParameterSet parameters));
        Assert.True(parameters.Get("test.flag").AsBoolean());

        Quaternion rotation = new(
            (float)parameters.Get("builder.rotation.x").AsNumber(),
            (float)parameters.Get("builder.rotation.y").AsNumber(),
            (float)parameters.Get("builder.rotation.z").AsNumber(),
            (float)parameters.Get("builder.rotation.w").AsNumber());
        Assert.InRange(MathF.Abs(rotation.Length() - 1f), 0f, 0.0001f);
        Assert.InRange(MathF.Abs(rotation.Z), 0.70f, 0.71f);
        Assert.InRange(MathF.Abs(rotation.W), 0.70f, 0.71f);

        Assert.True(structure.TryGetAdaptiveBlock(5, 5, 4, out AdaptiveVoxelBlock adaptive));
        AdaptiveVoxelBlockSnapshot snapshot = adaptive.CaptureSnapshot();
        Assert.NotNull(snapshot.Root.Children);
        Assert.Contains(snapshot.Root.Children!, child =>
            child.Min == new Vector3(0.5f, 0f, 0f)
            && child.Size == new Vector3(0.5f));
    }

    [Fact]
    public void BlockStructure_RotateBlocks_RejectsCollisionWithoutMutation()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 9, 9, 9, registry);
        ushort hull = registry.Get("block_hull").Id;
        Assert.True(structure.TryPlaceBlocks([
            (5, 4, 4, hull),
            (6, 4, 4, hull),
            (5, 5, 4, hull),
        ]));

        var sources = new[] { (5, 4, 4), (6, 4, 4) };
        Assert.False(structure.CanRotateBlocks(sources, (5, 4, 4), BlockRotationAxis.Z, 1));
        Assert.False(structure.TryRotateBlocks(sources, (5, 4, 4), BlockRotationAxis.Z, 1));
        Assert.Equal(hull, structure.Grid.GetBlock(5, 4, 4).Id);
        Assert.Equal(hull, structure.Grid.GetBlock(6, 4, 4).Id);
        Assert.Equal(hull, structure.Grid.GetBlock(5, 5, 4).Id);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void BlockStructure_TryGetRotatedCell_HandlesAllAxesAndInverseTurns()
    {
        var pivot = (10, 10, 10);
        var source = (11, 10, 10);

        Assert.True(BlockStructure.TryGetRotatedCell(source, pivot, BlockRotationAxis.Z, 1, out var aroundZ));
        Assert.Equal((10, 11, 10), aroundZ);
        Assert.True(BlockStructure.TryGetRotatedCell(source, pivot, BlockRotationAxis.Y, 1, out var aroundY));
        Assert.Equal((10, 10, 9), aroundY);
        Assert.True(BlockStructure.TryGetRotatedCell(source, pivot, BlockRotationAxis.X, 1, out var aroundX));
        Assert.Equal((11, 10, 10), aroundX);
        Assert.True(BlockStructure.TryGetRotatedCell(source, pivot, BlockRotationAxis.Z, -1, out var inverse));
        Assert.Equal((10, 9, 10), inverse);
        Assert.False(BlockStructure.TryGetRotatedCell(source, pivot, BlockRotationAxis.Z, 0, out _));
    }

    [Fact]
    public void ClientBlockRotateCommand_ValidatesAndRoundTrips()
    {
        var message = new ClientBlockRotateCommand(
            NetworkMessageTypes.RotateBlocks,
            51,
            [new BlockCell(5, 4, 4), new BlockCell(6, 4, 4)],
            new BlockCell(5, 4, 4),
            BlockRotationAxis.Z,
            1);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ClientBlockRotateCommand restored = JsonSerializer.Deserialize<ClientBlockRotateCommand>(json, options)!;

        Assert.True(restored.IsValid);
        Assert.Equal(message.Type, restored.Type);
        Assert.Equal(message.RequestId, restored.RequestId);
        Assert.Equal(message.Sources, restored.Sources);
        Assert.Equal(message.Pivot, restored.Pivot);
        Assert.Equal(message.Axis, restored.Axis);
        Assert.Equal(message.QuarterTurns, restored.QuarterTurns);
        Assert.False((message with { RequestId = 0 }).IsValid);
        Assert.False((message with { QuarterTurns = 0 }).IsValid);
        Assert.False((message with { Pivot = new BlockCell(0, 0, 0) }).IsValid);
        Assert.False((message with { Sources = [new BlockCell(5, 4, 4), new BlockCell(5, 4, 4)] }).IsValid);
    }


    [Fact]
    public void BlockStructure_CanPlaceBlocks_AcceptsConnectedBatchWithoutMutatingStructure()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;
        var placements = new[]
        {
            (4, 3, 3, hull),
            (5, 3, 3, hull),
            (6, 3, 3, hull),
        };

        long revisionBefore = structure.GeometryRevision;
        var statsBefore = structure.Stats;

        Assert.True(structure.CanPlaceBlocks(placements));

        Assert.Equal(revisionBefore, structure.GeometryRevision);
        Assert.Equal(statsBefore, structure.Stats);
        Assert.True(structure.Grid.GetBlock(4, 3, 3).IsAir);
        Assert.True(structure.Grid.GetBlock(5, 3, 3).IsAir);
        Assert.True(structure.Grid.GetBlock(6, 3, 3).IsAir);
    }

    [Fact]
    public void BlockStructure_CanPlaceBlocks_RejectsDisconnectedDuplicateOccupiedAndInvalidCells()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("test", 7, 7, 7, registry);
        ushort hull = registry.Get("block_hull").Id;
        ushort core = registry.Get("block_core").Id;

        Assert.False(structure.CanPlaceBlocks([
            (4, 3, 3, hull),
            (6, 3, 3, hull),
        ]));
        Assert.False(structure.CanPlaceBlocks([
            (4, 3, 3, hull),
            (4, 3, 3, hull),
        ]));
        Assert.False(structure.CanPlaceBlocks([(3, 3, 3, hull)]));
        Assert.False(structure.CanPlaceBlocks([(2, 3, 3, core)]));
        Assert.False(structure.CanPlaceBlocks([(99, 3, 3, hull)]));
        Assert.False(structure.CanPlaceBlocks([]));
    }

}
