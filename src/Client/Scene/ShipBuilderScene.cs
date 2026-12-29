using System.Numerics;
using System.Runtime.InteropServices;
using Engine;
using Engine.Camera;
using Engine.Parameters;
using Engine.Rendering;
using Engine.Scene;
using Engine.Ships;
using Engine.Structures;
using Engine.World;
using Starforge.Client.Networking;
using GameShared.Components;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Systems;
using GameShared.World;

namespace Starforge.Client;

/// <summary>Одна строка авторитетного секторного чата.</summary>
public sealed record ChatLine(DateTimeOffset SentAtUtc, string SenderName, string Text);

/// <summary>Активный инструмент личной верфи.</summary>
public enum ShipBuilderTool
{
    /// <summary>Устанавливает выбранный блок на грань под курсором.</summary>
    Place,
    /// <summary>Выделяет блок; Shift выделяет связанную группу, Ctrl добавляет/снимает.</summary>
    Select,
    /// <summary>Удаляет выделение или блок под курсором.</summary>
    Remove,
    /// <summary>Выделяет блок/группу и помещает её в буфер копирования.</summary>
    Copy,
    /// <summary>Переносит выделенную группу на выбранную грань.</summary>
    Move,
    /// <summary>Показывает предпросмотр вставки из буфера; ЛКМ подтверждает операцию.</summary>
    Paste,
    /// <summary>Единый инструмент преобразования: режим перемещения или вращения.</summary>
    Transform,
    /// <summary>Поворачивает выделенную группу вокруг выбранной оси сетки.</summary>
    Rotate,
}

/// <summary>
/// Данные одного вызова отрисовки. Передаются шейдеру через push constants.
/// NormalScale — inverse scale модели для корректного inverse-transpose преобразования нормалей.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrawItem
{
    public Matrix4x4 Mvp;
    public Vector4 Color;
    public Vector4 LightTint;
    public Vector4 NormalScale;
    public int MeshId;

    public DrawItem()
    {
        Mvp = default;
        Color = default;
        LightTint = default;
        NormalScale = Vector4.One;
        MeshId = 0;
    }
}

/// <summary>
/// Сцена стройки корабля: корабль из блоков в пустом пространстве, свободная камера, составной объект-дрон
/// и правила редактирования. Знает только о Engine и System.Numerics, окна и Vulkan здесь нет.
/// </summary>
public sealed class ShipBuilderScene
{
    private const float Reach = 20f;

    // Направление НА источник света (в мировых координатах).
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));

    // Прототипы блоков, которые нужны стартовому кораблю и дрону.
    private const string HullPrototype = "block_hull";
    private const string EnginePrototype = "block_engine";
    private const string ReactorPrototype = "block_reactor";
    private const string WeaponPrototype = "block_weapon";

    // Урон одного выстрела (клавиша F).
    private const int ShotDamage = 10;

    private readonly BlockRegistry _registry;
    private BlockStructure _builderShip;
    private BlockStructure _gameplayShip;
    private readonly ShipBlueprintFileStore _blueprintStore;
    private readonly List<ShipBlueprintFileEntry> _blueprintEntries = [];
    private Task<BlueprintOperationResult>? _blueprintOperation;
    private Guid? _selectedBlueprintId;
    private BlockStructure? _blueprintPreviewStructure;
    private ShipBlueprintDocument? _blueprintPreviewDocument;
    private bool _blueprintPreviewPending;
    private long _blueprintImportPreviewRequestId;
    private long _blueprintImportCommitRequestId;
    private Guid? _blueprintImportToken;
    private long _blueprintImportExpectedRevision = -1;
    private long? _blueprintImportCommittedRevision;
    private Task<bool>? _blueprintImportSendTask;
    private string _blueprintStatus = "Локальная библиотека чертежей загружается...";
    private readonly FreeCamera _builderCamera;
    private readonly FreeCamera _gameplayCamera;
    private readonly List<BlockStructure> _structures = [];
    private readonly Mesh _cube = Mesh.CreateCube(1f);
    private TcpGameClient? _networkClient;
    private long _worldRevision = -1;
    private long _entityRevision = -1;
    private long _controlledEntityId;
    private ShipCargoState? _shipCargoState;
    private StationStorageState? _stationStorageState;
    private readonly HashSet<long> _pendingStationTransferRequests = [];
    private readonly HashSet<long> _pendingStationRepairRequests = [];
    private SectorId? _controlledSectorId;
    private readonly Dictionary<long, EntityTransformInterpolator> _networkEntities = [];
    private readonly Dictionary<long, RemoteShipState> _remoteShipStates = [];
    private readonly Dictionary<long, long> _remoteShipSnapshotRequests = [];
    private readonly Dictionary<int, (BlockStructure Structure, long Revision, Mesh? Mesh)> _adaptiveMeshCache = [];
    private readonly Dictionary<int, Mesh> _convexMeshCache = [];
    private ShipControlState? _lastSentShipInput;
    private readonly Dictionary<long, float> _activeEngineLevels = [];
    private BlockStructure? _feedbackStructure;
    private ShipStructureComponent? _feedbackStructureComponent;
    private float _engineEffectTime;
    private bool _wasGameplayActive;
    private bool _isLocalServer;
    private readonly ShipAimController _shipAimController = new();
    private ClientGameMode? _pendingModeChange;
    private bool _pendingHomeReturn;

    private float _droneAngle;
    private float _inspectAngle;
    private bool _inspect;
    private Vector3 _debugPreviousPosition;
    private Quaternion _debugPreviousRotation = Quaternion.Identity;
    private Vector3 _debugMeasuredVelocity;
    private Vector3 _debugMeasuredAcceleration;
    private float _debugAngularSpeedDegreesPerSecond;
    private bool _hasDebugTelemetrySample;

    private BlockStructure? _targetStructure;
    private BlockRaycastHit _target;
    private BlockStructure? _spatialTargetStructure;
    private SpatialBlockRaycastHit _spatialTarget;
    private Vector3 _interactionRayOrigin;
    private Vector3 _interactionRayDirection = -Vector3.UnitZ;
    private readonly HashSet<(int X, int Y, int Z)> _selectedBlocks = [];
    private readonly HashSet<long> _selectedSpatialBlocks = [];
    private readonly List<(int X, int Y, int Z, ushort BlockId)> _ghostPreview = [];
    private SpatialBlockPlacement? _spatialGhostPreview;
    private readonly List<SpatialBlockPlacement> _spatialGhostPreviews = [];
    private SpatialClipboardBlock[]? _spatialClipboard;
    private readonly List<SpatialBlockPlacement> _spatialPlacementBuffer = new(2);
    private Vector3 _spatialPlacementDimensions = Vector3.One;
    private bool _matchSupportSize;
    private bool _matchShape;
    private bool _spatialMirrorEnabled;
    private BlockRotationAxis _spatialMirrorAxis = BlockRotationAxis.X;
    private Vector3 _spatialMirrorPlaneNormal = Vector3.UnitX;
    private float _spatialMirrorPlaneCoordinate;
    private Vector3 _clipboardMirrorPlaneNormal = Vector3.UnitX;
    private float _clipboardMirrorPlaneOffset;
    private SpatialBlockSnapMode _spatialPlacementSnapMode = SpatialBlockSnapMode.Local;
    private float _spatialPlacementGridSize = 0.25f;
    private bool _spatialPlacementGridVisible = true;
    private float _spatialMoveSnap = 0.25f;
    private bool _spatialMoveGizmoDragging;
    private bool _spatialScaleGizmoDragging;
    private SpatialBlockFace _spatialScaleGizmoFace = SpatialBlockFace.PositiveX;
    private SpatialBlockFace _spatialResizeFace = SpatialBlockFace.PositiveX;
    private float _spatialScaleStep = 0.25f;
    private bool _spatialScaleSnapEnabled = true;
    private Vector3 _spatialScaleGizmoDirection;
    private Vector3 _spatialScaleGizmoPivot;
    private Vector3 _spatialScaleGizmoPlaneNormal;
    private float _spatialScaleGizmoStartCoordinate;
    private float _spatialScaleGizmoDelta;
    private BlockRotationAxis _spatialMoveGizmoAxis;
    private Vector3 _spatialMoveGizmoPivot;
    private Vector3 _spatialMoveGizmoPlaneNormal;
    private float _spatialMoveGizmoStartCoordinate;
    private Vector3 _spatialMoveGizmoOffset;
    private bool _legacyMoveGizmoDragging;
    private BlockRotationAxis _legacyMoveGizmoAxis;
    private Vector3 _legacyMoveGizmoPivot;
    private Vector3 _legacyMoveGizmoPlaneNormal;
    private float _legacyMoveGizmoStartCoordinate;
    private Vector3 _legacyMoveGizmoOffset;
    private float _spatialRotationSnapDegrees = 15f;
    private bool _transformRotateMode;
    private bool _transformScaleMode;
    private bool _spatialRotationGizmoDragging;
    private BlockRotationAxis _spatialRotationGizmoAxis;
    private Vector3 _spatialRotationGizmoPivot;
    private Vector3 _spatialRotationGizmoPreviousVector;
    private float _spatialRotationGizmoAccumulatedAngle;
    private float _spatialRotationGizmoAngle;
    private bool _legacyRotationGizmoDragging;
    private BlockRotationAxis _legacyRotationGizmoAxis;
    private Vector3 _legacyRotationGizmoPivot;
    private Vector3 _legacyRotationGizmoPreviousVector;
    private float _legacyRotationGizmoAccumulatedAngle;
    private int _legacyRotationGizmoQuarterTurns;
    private bool _ghostPreviewValid;
    private BlockRotationAxis _rotationAxis = BlockRotationAxis.Z;
    private (int X, int Y, int Z) _selectionAnchor;
    private long _spatialSelectionAnchor;
    private ClipboardBlock[]? _clipboard;
    private readonly Dictionary<long, PendingMove> _pendingMoves = [];
    private readonly Dictionary<long, PendingRotation> _pendingRotations = [];
    private readonly Dictionary<long, PendingRemoval> _pendingRemovals = [];
    private long _pendingRemovalRequestId;
    private readonly HashSet<long> _pendingBuilderHistory = [];
    private readonly HashSet<long> _pendingBlockReplacements = [];
    private readonly HashSet<long> _pendingBlockMirrors = [];
    private readonly HashSet<long> _pendingDeveloperCommandRequests = [];
    private readonly Dictionary<long, bool> _pendingArenaCollisionStates = [];
    private readonly HashSet<long> _pendingWeaponRequests = [];
    private readonly Dictionary<long, (BlockCell[] LegacyCells, long[] SpatialInstanceIds, int Group)> _pendingWeaponGroupAssignments = [];
    private string _weaponGroupAssignmentStatus = string.Empty;
    private int _activeWeaponGroup = 1;
    private readonly HashSet<long> _pendingMiningRequests = [];
    private readonly HashSet<long> _pendingChatRequests = [];
    private readonly List<ChatLine> _chatHistory = new(80);
    private BlockStructure? _weaponCountStructure;
    private long _weaponCountGeometryRevision = -1;
    private int _cachedWeaponModuleCount;
    private float _combatFeedbackTimer;
    private string _combatFeedbackText = string.Empty;
    private bool _combatFeedbackAccepted;

    private readonly record struct ClipboardBlock(int X, int Y, int Z, ushort BlockId);
    private readonly record struct SpatialClipboardBlock(
        ushort BlockId,
        Vector3 RelativeCenter,
        BlockDimensions Dimensions,
        Quaternion RelativeOrientation,
        BlockShapeKind? ShapeOverride = null);
    private sealed record PendingMove((int X, int Y, int Z)[] Sources, int DeltaX, int DeltaY, int DeltaZ);
    private sealed record PendingRotation(
        (int X, int Y, int Z)[] Sources,
        (int X, int Y, int Z) Pivot,
        BlockRotationAxis Axis,
        int QuarterTurns);
    private sealed record PendingRemoval(
        (int X, int Y, int Z)[] SelectedLegacyCells,
        long[] SelectedSpatialIds);

    private sealed record BlueprintOperationResult(
        IReadOnlyList<ShipBlueprintFileEntry>? Entries,
        Guid? SelectedId,
        bool ReplaceSelection,
        BlockStructure? PreviewStructure,
        ShipBlueprintDocument? PreviewDocument,
        bool ReplacePreview,
        string Status);

    public ShipBuilderScene(BlockRegistry registry, TcpGameClient? networkClient = null)
    {
        _registry = registry;
        _networkClient = networkClient;
        string localDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localDataDirectory))
            localDataDirectory = AppContext.BaseDirectory;
        _blueprintStore = new ShipBlueprintFileStore(
            Path.Combine(localDataDirectory, "Starforge", "Blueprints"));
        if (registry.Buildable.Count == 0)
            throw new InvalidOperationException("Нет ни одного блока, доступного для стройки (buildable: true).");

        _builderShip = StarterShipFactory.Create(registry);
        _gameplayShip = StarterShipFactory.Create(registry);
        Ship = _builderShip;
        Drone = new BlockStructure("Дрон", 9, 3, 5, registry);
        _builderCamera = new FreeCamera { Pitch = -0.25f, MouseSensitivity = 0.0035f };
        _builderCamera.BeginOrbit(Ship.Transform.Position, 18f);
        // Игровая камера находится выше и позади корабля, а смотрит немного вперёд и выше корпуса.
        // Камера быстрее корпуса подводит взгляд к направлению прицела, но не телепортируется.
        _gameplayCamera = new FreeCamera
        {
            Pitch = -0.22f,
            MouseSensitivity = 0.0025f,
            FollowResponsiveness = 5.5f,
            TargetFollowResponsiveness = 6f,
            ViewUpFollowResponsiveness = 9f
        };
        _gameplayCamera.BeginOrbit(Ship.Transform.Position, 27f);
        Camera = _builderCamera;
        Mode = ClientGameMode.Builder;
        SelectedBlock = registry.Buildable[0];

        BuildDrone();

        RefreshActiveStructures();

        _builderShip.Parameters.Set("Название", ParameterValue.Text("Строительный корабль"));
        _gameplayShip.Parameters.Set("Название", ParameterValue.Text("Игровой корабль"));
        Drone.Parameters.Set("OrbitSpeed", ParameterValue.Number(0.3)); // параметр задаётся после создания объекта
        _debugPreviousPosition = Ship.Transform.Position;
        PrintStats();
        RefreshBlueprintLibrary();

        Console.WriteLine("B — переключить пространство: Мир / Строительство.");
        Console.WriteLine("Полёт: мышь — направление носа; WASD — движение; X/Z — крен. E — добыча астероида под прицелом.");
        Console.WriteLine("Маневровые двигатели и тяга распределяются автоматически.");
        Console.WriteLine("F3 открывает тестовую арену; из другого сектора F3 сначала вернёт корабль домой.");
        Console.WriteLine("Обычные переходы между секторами временно отключены.");
        Console.WriteLine("Строительство: курсор свободен; ПКМ + мышь — вращение камеры, колесо — приближение, СКМ — выбор блока.");
        Console.WriteLine("Shift + СКМ — связанная группа; Ctrl + СКМ — добавить/снять; Delete — удалить; Ctrl+C — копировать; Ctrl+V — предпросмотр вставки, ЛКМ — подтвердить.");
        Console.WriteLine("Transform: выбери режим Move или Rotate; перетаскивай X/Y/Z gizmo для legacy-grid и OBB-групп.");
        Console.WriteLine("Legacy-grid использует шаг перемещения 1 ячейка и поворот 90°; OBB — метрический и угловой snap.");
        Console.WriteLine("ЛКМ — установить блок; 1-9 — выбрать тип блока.");
        if (_networkClient is not null)
            Console.WriteLine("Схема полёта: мышь задаёт курс, WASD перемещает корабль, X/Z вращает корпус. Двигатели работают автоматически.");
    }

    /// <summary>Подключает уже авторизованный клиент к существующей сцене без пересоздания окна или renderer.</summary>
    public void AttachNetworkClient(TcpGameClient networkClient, bool isLocalServer = false)
    {
        ArgumentNullException.ThrowIfNull(networkClient);
        if (_networkClient is not null)
            throw new InvalidOperationException("К сцене уже подключён сетевой клиент.");

        _networkClient = networkClient;
        _isLocalServer = isLocalServer;
        _lastSentShipInput = null;
        _worldRevision = -1;
        _entityRevision = -1;
        _controlledEntityId = 0;
        _controlledSectorId = null;
        _shipCargoState = null;
        RefreshActiveStructures();
    }

    public BlockStructure Ship { get; private set; }

    /// <summary>Дрон: ещё одна структура из блоков. Он тоже собран из блоков, и по нему можно стрелять.</summary>
    public BlockStructure Drone { get; }

    /// <summary>Текущий режим: обычный игровой мир или личная строительная комната.</summary>
    public ClientGameMode Mode { get; private set; }

    /// <summary>Серверный снимок грузового отсека управляемого корабля.</summary>
    public bool HasCargoSnapshot => _shipCargoState is not null;
    public int CargoCapacity => _shipCargoState?.Capacity ?? ShipCargoComponent.DefaultCapacity;
    public int CargoUsedCapacity => _shipCargoState?.Resources.Sum(resource => resource.Amount) ?? 0;
    public IReadOnlyList<CargoResourceState> CargoResources =>
        _shipCargoState?.Resources ?? Array.Empty<CargoResourceState>();
    public bool HasStationStorageSnapshot => _stationStorageState is not null;
    public int StationStorageCapacity => _stationStorageState?.Capacity ?? StationStorageComponent.DefaultCapacity;
    public int StationStorageUsedCapacity => _stationStorageState?.Resources.Sum(resource => resource.Amount) ?? 0;
    public IReadOnlyList<CargoResourceState> StationStorageResources =>
        _stationStorageState?.Resources ?? Array.Empty<CargoResourceState>();

    /// <summary>Текущее и максимальное суммарное здоровье активной конструкции.</summary>
    public int HullHealth => Math.Max(0, Ship.Stats.TotalHealth);
    public int HullMaxHealth => Math.Max(0, Ship.Stats.MaxHealth);

    /// <summary>Здоровье ядра; максимум берётся из прототипа даже после уничтожения ядра.</summary>
    public int CoreHealth
    {
        get
        {
            Block core = Ship.Grid.GetBlock(Ship.Core.X, Ship.Core.Y, Ship.Core.Z);
            return core.IsAir ? 0 : core.Health;
        }
    }

    public int CoreMaxHealth => _registry.DefaultCore.GetMaximumHealth(BlockDimensions.Unit);

    /// <summary>Количество модулей оружия; кэш пересчитывается только при изменении геометрии.</summary>
    public int WeaponModuleCount
    {
        get
        {
            long revision = Ship.GeometryRevision;
            if (ReferenceEquals(_weaponCountStructure, Ship)
                && _weaponCountGeometryRevision == revision)
                return _cachedWeaponModuleCount;

            _weaponCountStructure = Ship;
            _weaponCountGeometryRevision = revision;
            _cachedWeaponModuleCount = 0;
            if (!_registry.All.Any(definition => definition.Weapon is not null))
                return 0;

            for (int z = 0; z < Ship.Grid.SizeZ; z++)
            for (int y = 0; y < Ship.Grid.SizeY; y++)
            for (int x = 0; x < Ship.Grid.SizeX; x++)
            {
                Block block = Ship.Grid.GetBlock(x, y, z);
                if (!block.IsAir && _registry.Find(block.Id)?.Weapon is not null)
                    _cachedWeaponModuleCount++;
            }

            foreach (SpatialBlock block in Ship.EnumerateSpatialBlocks())
            {
                // Legacy grid blocks also have spatial collision mirrors; they were counted above.
                if (Ship.IsLegacySpatialBlock(block.InstanceId))
                    continue;

                if (_registry.Find(block.Block.Id)?.Weapon is not null)
                    _cachedWeaponModuleCount++;
            }

            return _cachedWeaponModuleCount;
        }
    }

    public bool IsNetworked => _networkClient is not null;
    public IReadOnlyList<ShipBlueprintFileEntry> BlueprintEntries => _blueprintEntries;
    public Guid? SelectedBlueprintId => _selectedBlueprintId;
    public bool BlueprintOperationPending => _blueprintOperation is { IsCompleted: false };
    public string BlueprintStatus => _blueprintStatus;
    public bool HasBlueprintPreview => _blueprintPreviewStructure is not null;
    public bool BlueprintPreviewPending => _blueprintPreviewPending;
    public bool CanApplyBlueprintPreview => Mode == ClientGameMode.Builder
        && _blueprintPreviewStructure is not null
        && _blueprintPreviewDocument is not null
        && !_blueprintPreviewPending
        && (_networkClient is null || _blueprintImportToken.HasValue);
    public bool BlueprintPreviewServerApproved => _networkClient is not null && _blueprintImportToken.HasValue;
    public bool BlueprintImportAwaitingSync => _blueprintImportCommittedRevision.HasValue;
    public StructureStats? BlueprintPreviewStats => _blueprintPreviewStructure?.Stats;
    public string BlueprintPreviewName => _blueprintPreviewDocument?.Name ?? string.Empty;
    public IReadOnlyList<ChatLine> ChatHistory => _chatHistory;
    public bool WeaponCommandPending => _pendingWeaponRequests.Count > 0;
    public int ActiveWeaponGroup => _activeWeaponGroup;
    public int SelectedWeaponModuleCount => GetSelectedWeaponInstanceIds().Length;
    public string SelectedWeaponGroupsSummary => BuildSelectedWeaponGroupsSummary();
    public bool CanAssignSelectedWeaponGroup =>
        Mode == ClientGameMode.Builder
        && SelectedWeaponModuleCount > 0
        && _pendingWeaponGroupAssignments.Count == 0;
    public string WeaponGroupAssignmentStatus => _weaponGroupAssignmentStatus;
    public bool HasCombatFeedback => _combatFeedbackTimer > 0f;
    public string CombatFeedbackText => HasCombatFeedback ? _combatFeedbackText : string.Empty;
    public bool CombatFeedbackAccepted => _combatFeedbackAccepted;

    /// <summary>Экранная позиция мирового направления прицеливания после проекции в текущую камеру.</summary>
    public (float X, float Y) AimCursorPosition { get; private set; }
    public bool HasAimCursorPosition { get; private set; }

    public FreeCamera Camera { get; private set; }

    /// <summary>Показывать ли локальный визуальный полигон в игровом режиме.</summary>
    public bool DebugArenaVisible { get; private set; } = true;

    /// <summary>Тестовая площадка существует только в домашнем секторе.</summary>
    public bool DebugArenaAvailable =>
        _networkClient is null || _controlledSectorId == GalaxyRegistry.HomeSectorId;

    /// <summary>Показывать ли окно телеметрии движения.</summary>
    public bool DebugTelemetryVisible { get; private set; } = true;

    /// <summary>Прогноз активности установленных двигателей для визуальной заглушки.</summary>
    public ShipEngineFeedback EngineFeedback { get; private set; } = ShipEngineFeedback.Empty;

    /// <summary>Расчётные максимальные угловые скорости по трём осям в локальных координатах.</summary>
    public ShipManeuveringStats ManeuveringStats { get; private set; } = ShipManeuveringStats.None;

    /// <summary>Измеренная по изменению клиентского трансформа скорость, м/с.</summary>
    public float DebugSpeedMetersPerSecond => _debugMeasuredVelocity.Length();
    public float DebugSpeedKilometersPerHour => DebugSpeedMetersPerSecond * 3.6f;
    public float DebugAccelerationMetersPerSecondSquared => _debugMeasuredAcceleration.Length();
    public float DebugAngularSpeedDegreesPerSecond => _debugAngularSpeedDegreesPerSecond;
    public Vector3 DebugMeasuredVelocity => _debugMeasuredVelocity;
    public Vector3 DebugPosition => Ship.Transform.Position;
    public string DebugTelemetrySource => _networkClient is null
        ? "LOCAL TRANSFORM SAMPLE"
        : "NETWORK-INTERPOLATED TRANSFORM SAMPLE";

    /// <summary>Серверная collision response тестового полигона доступна только в сетевом Home Sector.</summary>
    public bool DebugArenaServerCollisionAvailable =>
        _networkClient is not null && _controlledSectorId == GalaxyRegistry.HomeSectorId;

    /// <summary>Последний ответ на developer-команду для окна консоли.</summary>
    public string DeveloperCommandFeedback { get; private set; } =
        "Команды доступны только PlayerId из серверного allowlist.";

    public bool SendDeveloperCommand(string command)
    {
        if (_networkClient is null)
        {
            DeveloperCommandFeedback = "Нет сетевого подключения к серверу.";
            return false;
        }

        if (!_networkClient.SendDeveloperCommand(command, out long requestId))
        {
            DeveloperCommandFeedback = "Команда не отправлена: проверьте длину и формат ввода.";
            return false;
        }

        _pendingDeveloperCommandRequests.Add(requestId);
        DeveloperCommandFeedback = $"Команда отправлена (request #{requestId})...";
        return true;
    }

    public void SetDebugArenaVisible(bool visible)
    {
        // Удалённый клиент не может скрыть геометрию, оставив физику включённой.
        if (!visible && _networkClient is not null && !_isLocalServer)
        {
            Console.WriteLine("Скрытие арены на удалённом сервере отключено: изменить её физику может только сервер.");
            return;
        }

        if (_isLocalServer && _networkClient is not null
            && _controlledSectorId == GalaxyRegistry.HomeSectorId)
        {
            if (visible == DebugArenaVisible)
                return;
            if (_pendingArenaCollisionStates.Count > 0)
            {
                Console.WriteLine("Предыдущее переключение коллизии арены ещё не подтверждено сервером.");
                return;
            }

            string command = visible ? "arena_collision on" : "arena_collision off";
            if (!_networkClient.SendDeveloperCommand(command, out long requestId))
            {
                Console.WriteLine("Не удалось отправить переключение коллизии тестовой арены.");
                return;
            }

            // Не скрываем/показываем геометрию до подтверждения авторитетной физики.
            _pendingDeveloperCommandRequests.Add(requestId);
            _pendingArenaCollisionStates.Add(requestId, visible);
            return;
        }

        DebugArenaVisible = visible;
    }
    /// <summary>Обновляет список локальных чертежей без блокировки игрового кадра.</summary>
    public void RefreshBlueprintLibrary()
    {
        if (BlueprintOperationPending)
        {
            _blueprintStatus = "Другая операция с библиотекой ещё выполняется.";
            return;
        }

        _blueprintStatus = "Обновление локальной библиотеки...";
        _blueprintOperation = RefreshBlueprintLibraryAsync();
    }

    /// <summary>Сохраняет текущую авторитетную локальную геометрию верфи под новым GUID.</summary>
    public void SaveCurrentBlueprint(string name)
    {
        if (Mode != ClientGameMode.Builder)
        {
            _blueprintStatus = "Сохранять чертёж можно только из личной верфи.";
            return;
        }
        if (BlueprintOperationPending)
        {
            _blueprintStatus = "Дождитесь завершения предыдущей операции.";
            return;
        }

        ShipBlueprintDocument document;
        try
        {
            document = ShipBlueprintService.Capture(Ship, name);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidDataException
                or InvalidOperationException)
        {
            _blueprintStatus = $"Не удалось подготовить чертёж: {exception.Message}";
            return;
        }

        _blueprintStatus = "Сохранение чертежа...";
        _blueprintOperation = SaveBlueprintAsync(document);
    }

    /// <summary>Загружает чертёж, проверяет прототипы и строит отдельную preview-структуру.</summary>
    public void PreviewBlueprint(Guid id)
    {
        if (Mode != ClientGameMode.Builder || BlueprintOperationPending || _blueprintPreviewPending)
        {
            _blueprintStatus = "Предпросмотр недоступен: проверьте режим верфи и состояние библиотеки.";
            return;
        }

        ClearBlueprintNetworkState(notifyServer: true);
        _blueprintPreviewStructure = null;
        _blueprintPreviewDocument = null;
        _blueprintPreviewPending = true;
        _blueprintStatus = "Проверка чертежа и построение предпросмотра...";
        _blueprintOperation = PreviewBlueprintAsync(id);
    }

    public void DeleteBlueprint(Guid id)
    {
        if (BlueprintOperationPending)
        {
            _blueprintStatus = "Дождитесь завершения предыдущей операции.";
            return;
        }

        bool clearSelection = _selectedBlueprintId == id;
        bool clearPreview = _blueprintPreviewDocument is not null && _selectedBlueprintId == id;
        _blueprintStatus = "Удаление чертежа...";
        _blueprintOperation = DeleteBlueprintAsync(id, clearSelection, clearPreview);
    }

    /// <summary>Переименовывает существующий локальный чертёж, не меняя его идентификатор.</summary>
    public void RenameBlueprint(Guid id, string name)
    {
        if (BlueprintOperationPending)
        {
            _blueprintStatus = "Дождитесь завершения предыдущей операции.";
            return;
        }

        if (!_blueprintEntries.Any(entry => entry.Id == id && entry.IsValid))
        {
            _blueprintStatus = "Выбранный чертёж недоступен для переименования.";
            return;
        }

        _blueprintStatus = "Переименование чертежа...";
        _blueprintOperation = RenameBlueprintAsync(id, name);
    }

    /// <summary>Импортирует внешний portable blueprint в локальную библиотеку без изменения текущего корабля.</summary>
    public void ImportBlueprintFromFile(string sourcePath)
    {
        if (Mode != ClientGameMode.Builder)
        {
            _blueprintStatus = "Импорт доступен только в личной верфи.";
            return;
        }
        if (BlueprintOperationPending || _blueprintPreviewPending || _blueprintImportCommittedRevision.HasValue)
        {
            _blueprintStatus = "Дождитесь завершения текущей операции с чертежом.";
            return;
        }
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            _blueprintStatus = "Укажите полный путь к файлу .sfblueprint.";
            return;
        }

        _blueprintStatus = "Импорт portable-чертежа...";
        _blueprintOperation = ImportBlueprintAsync(sourcePath);
    }

    /// <summary>Экспортирует выбранную запись библиотеки во внешний .sfblueprint файл.</summary>
    public void ExportBlueprintToFile(Guid id, string destinationPath)
    {
        if (Mode != ClientGameMode.Builder)
        {
            _blueprintStatus = "Экспорт доступен только в личной верфи.";
            return;
        }
        if (BlueprintOperationPending || _blueprintPreviewPending || _blueprintImportCommittedRevision.HasValue)
        {
            _blueprintStatus = "Дождитесь завершения текущей операции с чертежом.";
            return;
        }
        if (!_blueprintEntries.Any(entry => entry.Id == id && entry.IsValid))
        {
            _blueprintStatus = "Выбранный чертёж недоступен для экспорта.";
            return;
        }
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            _blueprintStatus = "Укажите полный путь для файла .sfblueprint.";
            return;
        }

        _blueprintStatus = "Экспорт portable-чертежа...";
        _blueprintOperation = ExportBlueprintAsync(id, destinationPath);
    }

    /// <summary>
    /// Применяет просмотренную конструкцию только в автономной верфи.
    /// Сетевой импорт требует отдельной server-authoritative транзакции.
    /// </summary>
    /// <summary>
    /// Применяет локальный предпросмотр или отправляет серверу подтверждение одноразового token.
    /// В сетевой верфи реальную структуру заменяет только авторитетный сервер.
    /// </summary>
    public bool ApplyBlueprintPreview()
    {
        if (!CanApplyBlueprintPreview
            || _blueprintPreviewStructure is null
            || _blueprintPreviewDocument is null)
        {
            _blueprintStatus = _networkClient is not null
                ? "Сначала дождитесь серверной проверки чертежа."
                : "Сначала выберите совместимый чертёж для предпросмотра.";
            return false;
        }

        if (_networkClient is not null)
        {
            if (_blueprintImportToken is not Guid token
                || !_networkClient.SendBlueprintImportCommit(
                    token,
                    _blueprintImportExpectedRevision,
                    out long requestId))
            {
                _blueprintStatus = "Не удалось отправить подтверждение импорта серверу.";
                return false;
            }

            _blueprintImportCommitRequestId = requestId;
            _blueprintPreviewPending = true;
            _blueprintStatus = "Подтверждение отправлено. Ожидание атомарной замены серверной верфи...";
            return true;
        }

        BlockStructure replacementBuilder = _blueprintPreviewStructure;
        ShipBlueprintDocument document = _blueprintPreviewDocument;
        BlockStructure replacementGameplay;
        try
        {
            replacementGameplay = new BlockStructure(
                "Игровой корабль",
                replacementBuilder.Grid.SizeX,
                replacementBuilder.Grid.SizeY,
                replacementBuilder.Grid.SizeZ,
                _registry,
                document.CorePrototypeId);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            _blueprintStatus = $"Не удалось подготовить игровой корабль: {exception.Message}";
            return false;
        }

        _builderShip = replacementBuilder;
        _gameplayShip = replacementGameplay;
        Ship = _builderShip;
        Ship.Transform.Position = Vector3.Zero;
        Ship.Transform.Rotation = Quaternion.Identity;
        Ship.Parameters.Set("Название", ParameterValue.Text(document.Name));
        _gameplayShip.Parameters.Set("Название", ParameterValue.Text(document.Name));

        Vector3 previewCenter = (Ship.Stats.BoundsMin + Ship.Stats.BoundsMax) * 0.5f;
        float previewDistance = Math.Clamp(Ship.Stats.BoundsSize.Length() * 1.35f, 18f, 80f);
        _builderCamera.BeginOrbit(previewCenter, previewDistance);
        RefreshActiveStructures();
        ResetBuilderInteractionState();
        _blueprintPreviewStructure = null;
        _blueprintPreviewDocument = null;
        _blueprintPreviewPending = false;
        _blueprintStatus = $"Чертёж «{document.Name}» загружен в личную верфь. Игровой корабль заменится при публикации.";
        PrintStats();
        return true;
    }

    public void CancelBlueprintPreview()
    {
        if (_blueprintPreviewPending || _blueprintImportCommittedRevision.HasValue)
        {
            _blueprintStatus = "Дождитесь завершения операции импорта.";
            return;
        }

        ClearBlueprintNetworkState(notifyServer: true);
        _blueprintPreviewStructure = null;
        _blueprintPreviewDocument = null;
        _blueprintStatus = "Предпросмотр чертежа закрыт; текущий корабль не изменён.";
    }

    private void StartNetworkBlueprintPreview(ShipBlueprintDocument document)
    {
        if (_networkClient is null)
            return;

        if (_worldRevision < 0)
        {
            _blueprintPreviewPending = false;
            _blueprintStatus = "Нет актуальной ревизии серверной верфи. Обновите состояние и повторите предпросмотр.";
            return;
        }

        (long requestId, Task<bool> sendTask) =
            _networkClient.QueueBlueprintImportPreview(document, _worldRevision);
        if (requestId == 0)
        {
            _blueprintPreviewPending = false;
            _blueprintStatus = "Не удалось подготовить передачу чертежа серверу.";
            return;
        }

        _blueprintImportPreviewRequestId = requestId;
        _blueprintImportSendTask = sendTask;
        _blueprintPreviewPending = true;
        _blueprintStatus = "Отправка чертежа серверу частями; локальная верфь пока не меняется...";
    }

    private void PollNetworkBlueprintUpload()
    {
        if (_blueprintImportSendTask is not { IsCompleted: true } completed)
            return;

        _blueprintImportSendTask = null;
        bool sent;
        try
        {
            sent = completed.GetAwaiter().GetResult();
        }
        catch (Exception exception) when (
            exception is OperationCanceledException
                or IOException
                or InvalidOperationException)
        {
            sent = false;
        }

        if (sent || _blueprintImportPreviewRequestId == 0)
            return;

        _networkClient?.SendBlueprintImportCancel(
            _blueprintImportPreviewRequestId,
            token: null,
            out _);
        _blueprintImportPreviewRequestId = 0;
        _blueprintPreviewPending = false;
        _blueprintStatus = "Передача чертежа прервана. Повторите предпросмотр.";
    }

    private void ClearBlueprintNetworkState(bool notifyServer)
    {
        if (notifyServer && _networkClient is not null
            && (_blueprintImportPreviewRequestId > 0 || _blueprintImportToken.HasValue))
        {
            _networkClient.SendBlueprintImportCancel(
                _blueprintImportPreviewRequestId,
                _blueprintImportToken,
                out _);
        }

        _blueprintImportPreviewRequestId = 0;
        _blueprintImportCommitRequestId = 0;
        _blueprintImportToken = null;
        _blueprintImportExpectedRevision = -1;
        _blueprintImportCommittedRevision = null;
        _blueprintImportSendTask = null;
    }

    private void ResetBuilderInteractionState()
    {
        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _selectedBlocks.Clear();
        _selectedSpatialBlocks.Clear();
        _spatialGhostPreview = null;
        _spatialGhostPreviews.Clear();
        _ghostPreview.Clear();
        _ghostPreviewValid = false;
        _clipboard = null;
        _spatialClipboard = null;
        _targetStructure = null;
        _spatialTargetStructure = null;
        _weaponCountStructure = null;
        _feedbackStructure = null;
        _debugPreviousPosition = Ship.Transform.Position;
    }

    private async Task<BlueprintOperationResult> RefreshBlueprintLibraryAsync()
    {
        IReadOnlyList<ShipBlueprintFileEntry> entries = await _blueprintStore.ListCompatibleAsync(_registry);
        return new BlueprintOperationResult(
            entries, null, ReplaceSelection: false,
            null, null, ReplacePreview: false,
            $"В библиотеке: {entries.Count} чертеж(а/ей). Несовместимые файлы отмечены отдельно.");
    }

    private async Task<BlueprintOperationResult> SaveBlueprintAsync(ShipBlueprintDocument document)
    {
        Guid id = await _blueprintStore.SaveNewAsync(document);
        IReadOnlyList<ShipBlueprintFileEntry> entries = await _blueprintStore.ListCompatibleAsync(_registry);
        return new BlueprintOperationResult(
            entries, id, ReplaceSelection: true,
            null, null, ReplacePreview: false,
            $"Чертёж «{document.Name}» сохранён.");
    }

    private async Task<BlueprintOperationResult> PreviewBlueprintAsync(Guid id)
    {
        ShipBlueprintDocument? document = await _blueprintStore.LoadCompatibleAsync(id, _registry);
        if (document is null)
            throw new InvalidDataException("Выбранный файл чертежа не найден.");

        BlockStructure preview = await Task.Run(() => ShipBlueprintService.Restore(document, _registry));
        return new BlueprintOperationResult(
            null, id, ReplaceSelection: true,
            preview, document, ReplacePreview: true,
            $"Предпросмотр «{document.Name}»: {preview.Stats.BlockCount} блок(ов), " +
            $"масса {preview.Stats.TotalMass:0.0}, габариты {preview.Stats.BoundsSize.X:0.0} × " +
            $"{preview.Stats.BoundsSize.Y:0.0} × {preview.Stats.BoundsSize.Z:0.0} м.");
    }

    private async Task<BlueprintOperationResult> DeleteBlueprintAsync(
        Guid id,
        bool clearSelection,
        bool clearPreview)
    {
        bool deleted = await _blueprintStore.DeleteAsync(id);
        IReadOnlyList<ShipBlueprintFileEntry> entries = await _blueprintStore.ListCompatibleAsync(_registry);
        return new BlueprintOperationResult(
            entries, clearSelection ? null : id, ReplaceSelection: clearSelection,
            null, null, ReplacePreview: clearPreview,
            deleted ? "Чертёж удалён." : "Файл чертежа уже отсутствует.");
    }

    private async Task<BlueprintOperationResult> RenameBlueprintAsync(Guid id, string name)
    {
        bool renamed = await _blueprintStore.RenameAsync(id, name);
        IReadOnlyList<ShipBlueprintFileEntry> entries = await _blueprintStore.ListCompatibleAsync(_registry);
        return new BlueprintOperationResult(
            entries, renamed ? id : null, ReplaceSelection: true,
            null, null, ReplacePreview: false,
            renamed ? "Чертёж переименован." : "Файл чертежа уже отсутствует.");
    }

    private async Task<BlueprintOperationResult> ImportBlueprintAsync(string sourcePath)
    {
        Guid importedId = await _blueprintStore.ImportAsync(sourcePath, _registry);
        IReadOnlyList<ShipBlueprintFileEntry> entries = await _blueprintStore.ListCompatibleAsync(_registry);
        return new BlueprintOperationResult(
            entries, importedId, ReplaceSelection: true,
            null, null, ReplacePreview: false,
            $"Чертёж импортирован в библиотеку с новым ID {importedId:N}.");
    }

    private async Task<BlueprintOperationResult> ExportBlueprintAsync(Guid id, string destinationPath)
    {
        await _blueprintStore.ExportAsync(id, destinationPath);
        return new BlueprintOperationResult(
            null, id, ReplaceSelection: false,
            null, null, ReplacePreview: false,
            $"Чертёж экспортирован: {Path.GetFullPath(destinationPath)}");
    }

    private void CompleteBlueprintOperationIfReady()
    {
        PollNetworkBlueprintUpload();
        if (_blueprintOperation is not { IsCompleted: true } completed)
            return;

        _blueprintOperation = null;
        try
        {
            BlueprintOperationResult result = completed.GetAwaiter().GetResult();
            if (result.Entries is not null)
            {
                _blueprintEntries.Clear();
                _blueprintEntries.AddRange(result.Entries);
            }
            if (result.ReplaceSelection)
                _selectedBlueprintId = result.SelectedId;
            if (result.ReplacePreview)
            {
                _blueprintPreviewStructure = result.PreviewStructure;
                _blueprintPreviewDocument = result.PreviewDocument;
                _blueprintPreviewPending = false;
                if (_blueprintPreviewStructure is not null)
                {
                    ResetBuilderInteractionState();
                    ActiveTool = ShipBuilderTool.Select;
                    if (_networkClient is not null && _blueprintPreviewDocument is not null)
                        StartNetworkBlueprintPreview(_blueprintPreviewDocument);
                }
            }
            else
            {
                _blueprintPreviewPending = false;
            }
            _blueprintStatus = result.Status;
            if (_networkClient is not null && _blueprintImportPreviewRequestId > 0)
                _blueprintStatus = "Предпросмотр построен локально; ожидается проверка сервера...";
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or ArgumentException
                or InvalidOperationException
                or NotSupportedException
                or System.Security.SecurityException)
        {
            _blueprintPreviewPending = false;
            _blueprintStatus = $"Ошибка библиотеки чертежей: {exception.Message}";
        }
    }

    public void SetDebugTelemetryVisible(bool visible) => DebugTelemetryVisible = visible;

    /// <summary>Тип блока, который устанавливается левой кнопкой мыши.</summary>
    public BlockDefinition SelectedBlock { get; private set; }

    public IReadOnlyList<BlockDefinition> BuildableBlocks => _registry.Buildable;
    public int SelectedBlockCount => _selectedBlocks.Count + _selectedSpatialBlocks.Count;
    public bool BuilderRemovalPending => _pendingRemovalRequestId != 0;
    public int SelectedSpatialBlockCount => _selectedSpatialBlocks.Count;
    public bool HasSpatialTarget => IsSpatialTargetActive;
    public bool HasClipboard => _clipboard is { Length: > 0 } || _spatialClipboard is { Length: > 0 };
    public int GhostPreviewCount => _ghostPreview.Count + (_spatialGhostPreview.HasValue ? 1 : 0) + _spatialGhostPreviews.Count;
    public bool GhostPreviewValid => GhostPreviewCount > 0 && _ghostPreviewValid;
    public bool SpatialPlacementEnabled => Mode == ClientGameMode.Builder;
    public bool MatchSupportSize => _matchSupportSize;
    public bool MatchShape => _matchShape;
    public bool SpatialMirrorEnabled => _spatialMirrorEnabled;
    public BlockRotationAxis SpatialMirrorAxis => _spatialMirrorAxis;
    public Vector3 SpatialMirrorPlaneNormal => _spatialMirrorPlaneNormal;
    public float SpatialMirrorPlaneCoordinate => _spatialMirrorPlaneCoordinate;
    public float SpatialMirrorPlaneOffset => _spatialMirrorPlaneCoordinate;
    public Vector3 ClipboardMirrorPlaneNormal => _clipboardMirrorPlaneNormal;
    public float ClipboardMirrorPlaneOffset => _clipboardMirrorPlaneOffset;
    public Vector3 SpatialPlacementDimensions => _spatialPlacementDimensions;
    public SpatialBlockSnapMode SpatialPlacementSnapMode => _spatialPlacementSnapMode;
    public float SpatialPlacementGridSize => _spatialPlacementGridSize;
    public bool SpatialPlacementGridVisible => _spatialPlacementGridVisible;
    public bool CanUseSpatialPlacement => Mode == ClientGameMode.Builder
        && SelectedBlock.Buildable;
    public bool CanResizeSelectedSpatialBlock => TryGetSingleSelectedSpatialBlock(out SpatialBlock selected)
        && RegistryCanResize(selected.Block.Id);
    public float SpatialMoveSnap => _spatialMoveSnap;
    public float SpatialScaleStep => _spatialScaleStep;
    public bool SpatialScaleSnapEnabled => _spatialScaleSnapEnabled;
    public SpatialBlockFace SpatialResizeFace => _spatialResizeFace;
    public bool CanUseSpatialMoveGizmo => Mode == ClientGameMode.Builder
        && (ActiveTool == ShipBuilderTool.Move
            || ActiveTool == ShipBuilderTool.Transform && !_transformRotateMode && !_transformScaleMode)
        && _selectedSpatialBlocks.Count > 0
        && _selectedBlocks.Count == 0;
    public bool CanUseSpatialRotationGizmo => Mode == ClientGameMode.Builder
        && (ActiveTool == ShipBuilderTool.Rotate
            || ActiveTool == ShipBuilderTool.Transform && _transformRotateMode && !_transformScaleMode)
        && _selectedSpatialBlocks.Count > 0
        && _selectedBlocks.Count == 0;
    public bool CanUseSpatialScaleGizmo => Mode == ClientGameMode.Builder
        && ActiveTool == ShipBuilderTool.Transform
        && _transformScaleMode
        && _selectedSpatialBlocks.Count == 1
        && _selectedBlocks.Count == 0
        && CanResizeSelectedSpatialBlock;
    public bool CanUseLegacyMoveGizmo => Mode == ClientGameMode.Builder
        && (ActiveTool == ShipBuilderTool.Move
            || ActiveTool == ShipBuilderTool.Transform && !_transformRotateMode && !_transformScaleMode)
        && _selectedBlocks.Count > 0;
    public bool CanUseLegacyRotationGizmo => Mode == ClientGameMode.Builder
        && (ActiveTool == ShipBuilderTool.Rotate
            || ActiveTool == ShipBuilderTool.Transform && _transformRotateMode && !_transformScaleMode)
        && _selectedBlocks.Count > 0;
    public bool CanUseMoveGizmo => CanUseSpatialMoveGizmo || CanUseLegacyMoveGizmo;
    public bool CanUseRotationGizmo => CanUseSpatialRotationGizmo || CanUseLegacyRotationGizmo;
    public bool TransformRotateMode => _transformRotateMode;
    public bool TransformScaleMode => _transformScaleMode;
    public float LegacyMoveSnap => 1f;
    public float LegacyRotationSnapDegrees => 90f;
    public float SpatialRotationSnapDegrees => _spatialRotationSnapDegrees;

    public ShipBuilderTool ActiveTool { get; private set; } = ShipBuilderTool.Place;
    public BlockRotationAxis RotationAxis => _rotationAxis;

    public void SetRotationAxis(BlockRotationAxis axis)
    {
        if (!Enum.IsDefined(axis))
            return;
        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _rotationAxis = axis;
        SetTransformRotateMode(true);
    }

    /// <summary>Переключает подрежим единого инструмента Transform.</summary>
    public void SetTransformRotateMode(bool rotate)
    {
        if (Mode != ClientGameMode.Builder)
            return;

        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _transformRotateMode = rotate;
        _transformScaleMode = false;
        ActiveTool = ShipBuilderTool.Transform;
    }

    /// <summary>Переключает Transform в режим изменения физических габаритов блока.</summary>
    public void SetTransformScaleMode(bool scale)
    {
        if (Mode != ClientGameMode.Builder)
            return;

        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _transformRotateMode = false;
        _transformScaleMode = scale;
        ActiveTool = ShipBuilderTool.Transform;
    }

    /// <summary>Задаёт шаг привязки поворота OBB-группы в градусах.</summary>
    public void SetSpatialRotationSnapDegrees(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return;

        _spatialRotationSnapDegrees = Math.Clamp(value, 1f, 180f);
    }

    /// <summary>Задаёт шаг привязки перемещения свободной OBB-группы в метрах.</summary>
    public void SetSpatialMoveSnap(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return;

        _spatialMoveSnap = Math.Clamp(value, 0.01f, 1000f);
    }

    /// <summary>Задаёт отдельный шаг привязки изменения размера, не связанный с перемещением.</summary>
    public void SetSpatialScaleStep(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return;

        _spatialScaleStep = Math.Clamp(value, 0.001f, 1000f);
    }

    public void SetSpatialScaleSnapEnabled(bool enabled) =>
        _spatialScaleSnapEnabled = enabled;

    public void SetSpatialResizeFace(SpatialBlockFace face)
    {
        if (Enum.IsDefined(face))
            _spatialResizeFace = face;
    }

    public void SetBuilderTool(ShipBuilderTool tool)
    {
        if (!Enum.IsDefined(tool))
            return;

        if (tool == ShipBuilderTool.Move)
        {
            _transformRotateMode = false;
            _transformScaleMode = false;
            tool = ShipBuilderTool.Transform;
        }
        else if (tool == ShipBuilderTool.Rotate)
        {
            _transformRotateMode = true;
            _transformScaleMode = false;
            tool = ShipBuilderTool.Transform;
        }

        if (tool != ShipBuilderTool.Transform || _transformRotateMode || _transformScaleMode)
        {
            CancelSpatialMoveGizmo();
            CancelSpatialScaleGizmo();
            CancelLegacyMoveGizmo();
        }
        if (tool != ShipBuilderTool.Transform || !_transformRotateMode && !_transformScaleMode)
        {
            CancelSpatialRotationGizmo();
            CancelLegacyRotationGizmo();
        }

        if (tool == ShipBuilderTool.Paste)
        {
            BeginPastePreview();
            return;
        }

        ActiveTool = tool;
    }

    public void BeginPastePreview()
    {
        if (_clipboard is not { Length: > 0 } && _spatialClipboard is not { Length: > 0 })
        {
            Console.WriteLine("Буфер обмена пуст.");
            return;
        }

        ActiveTool = ShipBuilderTool.Paste;
        Console.WriteLine("Предпросмотр вставки: наведи курсор на грань корабля; зелёный — можно вставить, красный — нельзя. ЛКМ подтверждает.");
    }

    public void SelectBlock(BlockDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Buildable || !_registry.Buildable.Contains(definition))
            return;

        SelectedBlock = definition;
        _spatialPlacementDimensions = Vector3.Clamp(
            _spatialPlacementDimensions,
            definition.MinimumSize,
            definition.MaximumSize);
    }

    public void SetSpatialPlacementEnabled(bool enabled)
    {
        ActiveTool = ShipBuilderTool.Place;
        if (!enabled)
            Console.WriteLine("Размещение по фиксированной сетке отключено: используется точная привязка к граням.");
    }

    public void SetMatchSupportSize(bool enabled) => _matchSupportSize = enabled;
    public void SetMatchShape(bool enabled) => _matchShape = enabled;

    /// <summary>Включает парное зеркальное размещение новых блоков в личной верфи.</summary>
    public void SetSpatialMirrorEnabled(bool enabled)
    {
        if (Mode == ClientGameMode.Builder)
            _spatialMirrorEnabled = enabled;
    }

    /// <summary>Выбирает локальную ось плоскости зеркалирования.</summary>
    public void SetSpatialMirrorAxis(BlockRotationAxis axis)
    {
        if (Mode != ClientGameMode.Builder || !Enum.IsDefined(axis))
            return;

        _spatialMirrorAxis = axis;
        _spatialMirrorPlaneNormal = axis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => Vector3.UnitX
        };
    }

    /// <summary>Задаёт нормаль произвольной плоскости в ship-local координатах.</summary>
    public bool TrySetSpatialMirrorPlaneNormal(Vector3 normal)
    {
        float lengthSquared = normal.LengthSquared();
        if (!float.IsFinite(normal.X)
            || !float.IsFinite(normal.Y)
            || !float.IsFinite(normal.Z)
            || !float.IsFinite(lengthSquared)
            || lengthSquared < 1e-12f)
            return false;

        _spatialMirrorPlaneNormal = Vector3.Normalize(normal);
        return true;
    }

    /// <summary>Задаёт signed offset в уравнении dot(point, normal) = offset.</summary>
    public bool TrySetSpatialMirrorPlaneOffset(float value) =>
        TrySetSpatialMirrorPlaneCoordinate(value);

    /// <summary>Задаёт координату плоскости зеркалирования в метрах относительно корабля.</summary>
    public bool TrySetSpatialMirrorPlaneCoordinate(float value)
    {
        if (!float.IsFinite(value))
            return false;

        _spatialMirrorPlaneCoordinate = Math.Clamp(value, -1_000_000f, 1_000_000f);
        return true;
    }

    /// <summary>Выбирает ось нормали зеркала относительно корня clipboard.</summary>
    public void SetClipboardMirrorAxis(BlockRotationAxis axis)
    {
        if (!Enum.IsDefined(axis))
            return;

        _clipboardMirrorPlaneNormal = axis switch
        {
            BlockRotationAxis.X => Vector3.UnitX,
            BlockRotationAxis.Y => Vector3.UnitY,
            BlockRotationAxis.Z => Vector3.UnitZ,
            _ => Vector3.UnitX
        };
    }

    /// <summary>Задаёт произвольную нормаль зеркала в координатах корня clipboard.</summary>
    public bool TrySetClipboardMirrorPlaneNormal(Vector3 normal)
    {
        float lengthSquared = normal.LengthSquared();
        if (!float.IsFinite(normal.X)
            || !float.IsFinite(normal.Y)
            || !float.IsFinite(normal.Z)
            || !float.IsFinite(lengthSquared)
            || lengthSquared < 1e-12f)
            return false;

        _clipboardMirrorPlaneNormal = Vector3.Normalize(normal);
        return true;
    }

    /// <summary>Задаёт signed offset зеркала clipboard в метрах от его корня.</summary>
    public bool TrySetClipboardMirrorPlaneOffset(float value)
    {
        if (!float.IsFinite(value))
            return false;

        _clipboardMirrorPlaneOffset = Math.Clamp(value, -1_000_000f, 1_000_000f);
        return true;
    }

    public void SetSpatialPlacementSnapMode(SpatialBlockSnapMode mode)
    {
        if (Enum.IsDefined(mode))
            _spatialPlacementSnapMode = mode;
    }

    public bool TrySetSpatialPlacementGridSize(float gridSize)
    {
        if (!float.IsFinite(gridSize)
            || gridSize < SpatialBlockPlacementSettings.MinimumGridSize
            || gridSize > SpatialBlockPlacementSettings.MaximumGridSize)
            return false;
        _spatialPlacementGridSize = gridSize;
        return true;
    }

    public void SetSpatialPlacementGridVisible(bool visible) =>
        _spatialPlacementGridVisible = visible;

    public bool TrySetSpatialPlacementDimensions(Vector3 dimensions)
    {
        if (!SelectedBlock.AllowsSize(dimensions)
            || !BlockDimensions.TryCreate(dimensions, out _))
            return false;

        _spatialPlacementDimensions = dimensions;
        return true;
    }

    /// <summary>Запрашивает серверное или локальное изменение размеров одного выбранного свободного блока.</summary>
    public bool ResizeSelectedSpatialBlock(Vector3 dimensions) =>
        ResizeSelectedSpatialBlock(dimensions, _spatialResizeFace);

    /// <summary>Запрашивает изменение размера одного выбранного блока относительно явно выбранной грани.</summary>
    public bool ResizeSelectedSpatialBlock(Vector3 dimensions, SpatialBlockFace face)
    {
        if (Mode != ClientGameMode.Builder
            || !TryGetSingleSelectedSpatialBlock(out SpatialBlock selected))
        {
            Console.WriteLine("Для изменения размера выбери один свободный блок.");
            return false;
        }

        BlockDefinition? definition = _registry.Find(selected.Block.Id);
        if (definition is null || !definition.CanResize || !definition.AllowsSize(dimensions)
            || !Enum.IsDefined(face)
            || !BlockDimensions.TryCreate(dimensions, out BlockDimensions newDimensions))
        {
            Console.WriteLine("Размер или выбранная грань не разрешены прототипом блока.");
            return false;
        }

        if (_networkClient is not null)
        {
            if (!_networkClient.SendResizeSpatialBlock(selected.InstanceId, dimensions, face))
            {
                Console.WriteLine("Не удалось отправить изменение размера на сервер.");
                return false;
            }

            _spatialResizeFace = face;
            Console.WriteLine($"Запрошено изменение размера блока {selected.InstanceId} относительно грани {face}: {FormatDimensions(dimensions)} м.");
            return true;
        }

        if (!Ship.TryExecuteBuilderEdit(() => Ship.TryResizeSpatialBlock(selected.InstanceId, newDimensions, face)))
        {
            Console.WriteLine("Изменение размера отклонено: блок пересекается с другими или теряет связь с конструкцией.");
            return false;
        }

        _spatialResizeFace = face;
        _spatialPlacementDimensions = dimensions;
        PrintStats();
        Console.WriteLine($"Размер блока изменён относительно грани {face}: {FormatDimensions(dimensions)} м.");
        return true;
    }

    public bool CancelCurrentAction()
    {
        if (_blueprintPreviewPending)
        {
            _blueprintStatus = "Загрузка предпросмотра ещё выполняется. Дождитесь её завершения.";
            return true;
        }

        if (_blueprintPreviewStructure is not null)
        {
            CancelBlueprintPreview();
            return true;
        }

        if (_spatialMoveGizmoDragging || _spatialScaleGizmoDragging
            || _spatialRotationGizmoDragging || _legacyMoveGizmoDragging
            || _legacyRotationGizmoDragging)
        {
            CancelSpatialMoveGizmo();
            CancelSpatialScaleGizmo();
            CancelSpatialRotationGizmo();
            CancelLegacyMoveGizmo();
            CancelLegacyRotationGizmo();
            return true;
        }

        if (_spatialGhostPreview.HasValue || _spatialGhostPreviews.Count > 0
            || _ghostPreview.Count > 0 || ActiveTool == ShipBuilderTool.Paste)
        {
            _spatialGhostPreview = null;
            _spatialGhostPreviews.Clear();
            _ghostPreview.Clear();
            _ghostPreviewValid = false;
            ActiveTool = ShipBuilderTool.Select;
            return true;
        }

        if (Mode == ClientGameMode.Builder && ActiveTool != ShipBuilderTool.Select)
        {
            ActiveTool = ShipBuilderTool.Select;
            return true;
        }

        if (_selectedBlocks.Count > 0 || _selectedSpatialBlocks.Count > 0)
        {
            ClearSelection();
            return true;
        }

        return false;
    }

    public void ClearSelection()
    {
        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _selectedBlocks.Clear();
        _selectedSpatialBlocks.Clear();
        _selectionAnchor = default;
        _spatialSelectionAnchor = 0;
    }

    public void RequestModeChange(ClientGameMode mode) => SetMode(mode);

    public int CubeIndexCount => _cube.IndexCount;

    public Mesh? GetMesh(int meshId, out long revision)
    {
        if (ConvexBlockMeshBuilder.TryGetShapeForMeshId(meshId, out BlockShapeKind shapeKind))
        {
            revision = 0;
            if (!_convexMeshCache.TryGetValue(meshId, out Mesh? convexMesh))
            {
                convexMesh = ConvexBlockMeshBuilder.Build(shapeKind);
                _convexMeshCache.Add(meshId, convexMesh);
            }
            return convexMesh;
        }

        BlockStructure structure = meshId switch
        {
            1 => Ship,
            2 => Drone,
            _ => throw new ArgumentOutOfRangeException(nameof(meshId))
        };
        revision = structure.GeometryRevision;
        if (_adaptiveMeshCache.TryGetValue(meshId, out var cached)
            && ReferenceEquals(cached.Structure, structure)
            && cached.Revision == revision)
            return cached.Mesh;

        Mesh? mesh = AdaptiveVoxelMeshBuilder.BuildStructure(structure);
        _adaptiveMeshCache[meshId] = (structure, revision, mesh);
        return mesh;
    }

    /// <summary>
    /// Геометрия куба для загрузки на видеокарту: вершины как последовательность
    /// (позиция XYZ, нормаль XYZ) и индексы треугольников.
    /// </summary>
    public void GetCubeGeometry(out float[] vertexData, out uint[] indices)
    {
        var vertices = _cube.Vertices.Span;
        vertexData = new float[vertices.Length * 6];
        for (int i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            vertexData[i * 6 + 0] = v.Position.X;
            vertexData[i * 6 + 1] = v.Position.Y;
            vertexData[i * 6 + 2] = v.Position.Z;
            vertexData[i * 6 + 3] = v.Normal.X;
            vertexData[i * 6 + 4] = v.Normal.Y;
            vertexData[i * 6 + 5] = v.Normal.Z;
        }

        indices = _cube.Indices.ToArray();
    }

    /// <summary>Обработка ввода и действий игрока. Вызывается каждый кадр.</summary>
    public void Update(
        InputState input,
        float deltaSeconds,
        float viewportWidth = 1280f,
        float viewportHeight = 720f,
        bool uiWantsMouse = false,
        bool uiWantsKeyboard = false)
    {
        CompleteBlueprintOperationIfReady();

        bool toggleMode = input.ConsumeToggleMode();
        if (toggleMode && !uiWantsKeyboard)
            SetMode(Mode == ClientGameMode.Builder ? ClientGameMode.Gameplay : ClientGameMode.Builder);

        if (input.ConsumeToggleDebugArena() && !uiWantsKeyboard && Mode == ClientGameMode.Gameplay)
        {
            if (DebugArenaAvailable)
            {
                bool requestedVisibility = !DebugArenaVisible;
                SetDebugArenaVisible(requestedVisibility);
                Console.WriteLine(requestedVisibility
                    ? "Запрошено включение тестовой арены."
                    : "Запрошено отключение тестовой арены.");
            }
            else if (_networkClient is not null && !_pendingHomeReturn
                && _networkClient.SendSectorTransition(0, 0, 0))
            {
                _pendingHomeReturn = true;
                Console.WriteLine("Запрошен возврат в Home Sector для открытия тестовой арены.");
            }
        }

        if (input.ConsumeToggleDebugTelemetry() && !uiWantsKeyboard && Mode == ClientGameMode.Gameplay)
        {
            DebugTelemetryVisible = !DebugTelemetryVisible;
            Console.WriteLine(DebugTelemetryVisible ? "Телеметрия включена." : "Телеметрия скрыта.");
        }

        // Сначала применяем серверный snapshot. При переходе между секторами
        // он содержит новую принадлежность корабля и актуальное ECS-состояние.
        ApplyNetworkMessages();
        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f)
            _combatFeedbackTimer = Math.Max(0f, _combatFeedbackTimer - Math.Clamp(deltaSeconds, 0f, 0.25f));

        foreach (EntityTransformInterpolator entity in _networkEntities.Values)
            entity.Advance(deltaSeconds);

        // Блочная модель и камера синхронизируются с уже обновлённым ECS-состоянием.
        // Локальные координаты корабля не меняются только из-за смены сектора.
        if (Mode == ClientGameMode.Gameplay
            && _controlledEntityId > 0
            && _networkEntities.TryGetValue(_controlledEntityId, out EntityTransformInterpolator? ownShip))
        {
            EntityTransformState state = ownShip.Current;
            if (state.PrototypeId == "ship_scout")
            {
                Ship.Transform.Position = state.Position.ToVector3();
                Ship.Transform.Rotation = state.Rotation.ToQuaternion();
            }
        }

        UpdateDebugTelemetry(deltaSeconds);

        ShipControlState shipInput = ShipControlState.Neutral;
        if (Mode == ClientGameMode.Gameplay)
        {
            bool enteringGameplay = !_wasGameplayActive;
            if (enteringGameplay)
            {
                input.ResetCursorDelta();

                _gameplayCamera.SetOrientation(Ship.Transform.Rotation);
                _gameplayCamera.SetOrbitTarget(Ship.Transform.Position + _gameplayCamera.Up * 2.5f);
                _shipAimController.Reset(Ship.Transform.Rotation);
            }

            ShipControlState movementInput = uiWantsKeyboard
                ? ShipControlState.Neutral
                : input.GetShipControlState();

            // FPS-style mouselook: mouse delta immediately rotates the camera.
            // The camera forward vector is the aim target; only the ship's physical turn is smoothed.
            var (mouseDeltaX, mouseDeltaY) = input.ConsumeLookDelta();
            if (!uiWantsMouse)
                _gameplayCamera.Rotate(mouseDeltaX, mouseDeltaY);
            else
                input.DiscardMouseDelta();

            // X/Z rotate the camera's local horizon. The ship is then steered toward the
            // complete camera orientation instead of applying an independent hull-roll command.
            if (!uiWantsKeyboard && float.IsFinite(deltaSeconds) && deltaSeconds > 0f)
                _gameplayCamera.RollAroundForward(movementInput.Roll * 1.4f * deltaSeconds);

            (float aimPitch, float aimYaw, float aimRoll) = _shipAimController.UpdateOrientation(
                Ship.Transform.Rotation, _gameplayCamera.Orientation, deltaSeconds);
            shipInput = movementInput with
            {
                Pitch = aimPitch,
                Yaw = aimYaw,
                Roll = aimRoll
            };
        }
        _wasGameplayActive = Mode == ClientGameMode.Gameplay;
        if (float.IsFinite(deltaSeconds))
            _engineEffectTime += Math.Clamp(deltaSeconds, 0f, 0.1f);
        UpdateEngineFeedback(shipInput);
        if (_networkClient is not null && _lastSentShipInput != shipInput
            && _networkClient.SendShipInput(shipInput))
        {
            // Keep the previous state when the bounded outbound queue is full.
            // Update() will retry the latest input instead of silently losing a release/neutral command.
            _lastSentShipInput = shipInput;
        }

        // Камера верфи остаётся свободной. В полёте камера сохраняет собственную ориентацию
        // и нормаль, а корабль физически доворачивается к ней.
        if (Mode == ClientGameMode.Builder)
        {
            Camera = _builderCamera;
            HasAimCursorPosition = false;
            Camera.SetOrbitTarget(Ship.Transform.Position);
            var (mouseX, mouseY) = input.ConsumeOrbitDelta();
            if (!uiWantsMouse)
                Camera.Rotate(mouseX, mouseY);
            else
                input.DiscardMouseDelta();

            float zoomDelta = input.ConsumeZoomDelta();
            if (!uiWantsMouse)
                Camera.Zoom(zoomDelta);
        }
        else
        {
            Camera = _gameplayCamera;
            Vector3 cameraUp = Camera.Up;
            if (!float.IsFinite(cameraUp.LengthSquared()) || cameraUp.LengthSquared() < 1e-8f)
                cameraUp = Vector3.UnitY;
            else
                cameraUp = Vector3.Normalize(cameraUp);

            Camera.FollowTarget(Ship.Transform.Position + cameraUp * 2.5f, deltaSeconds);

            // The view direction is controlled directly by the captured mouse.
            // Keep the reticle hard-locked to the viewport center; the ship follows Camera.Forward.
            HasAimCursorPosition = viewportWidth > 0f && viewportHeight > 0f;
            if (HasAimCursorPosition)
                AimCursorPosition = (viewportWidth * 0.5f, viewportHeight * 0.5f);

            float zoomDelta = input.ConsumeZoomDelta();
            if (!uiWantsMouse)
                Camera.Zoom(zoomDelta);
        }

        // Цифры 1-9 выбирают тип блока из списка доступных для стройки.
        if (Mode == ClientGameMode.Builder && _blueprintPreviewStructure is not null)
        {
            // Preview визуально заменяет корабль. Не допускаем редактирование скрытой
            // исходной структуры и поглощаем клики, чтобы они не сработали после отмены.
            input.ConsumeSelectClick(out _, out _);
            input.ConsumeUndoBuilderEdit();
            input.ConsumeRedoBuilderEdit();
            input.ConsumeCopySelection();
            input.ConsumeRemoveClick();
            input.ConsumePasteSelection();
            input.ConsumePlaceClick(out _, out _);
            input.ConsumeFire();
            input.ConsumeMineAsteroid();
            FindTarget();
            return;
        }

        int selection = input.ConsumeBlockSelection();
        if (!uiWantsKeyboard && Mode == ClientGameMode.Gameplay && selection is >= 1 and <= 9)
        {
            _activeWeaponGroup = selection;
            Console.WriteLine($"Выбрана группа вооружения: {_activeWeaponGroup}");
        }
        else if (!uiWantsKeyboard && Mode == ClientGameMode.Builder
            && selection >= 1 && selection <= _registry.Buildable.Count)
        {
            SelectedBlock = _registry.Buildable[selection - 1];
            Console.WriteLine($"Выбран блок: {SelectedBlock.Name}");
        }

        if (input.ConsumeToggleInspect() && !uiWantsKeyboard)
        {
            _inspect = !_inspect;
            Console.WriteLine(_inspect ? "Осмотр: корабль вращается" : "Осмотр выключен");
        }

        if (_inspect && _networkClient is null)
        {
            _inspectAngle += 0.5f * deltaSeconds;
            Ship.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _inspectAngle);
        }

        // В Builder луч следует за свободным системным курсором.
        // В Gameplay направление всегда совпадает с центральным FPS-прицелом камеры.
        UpdateInteractionRay(input, viewportWidth, viewportHeight);
        FindTarget();

        // Используем луч текущего кадра, а не позицию курсора из предыдущего кадра.
        if (_spatialRotationGizmoDragging)
        {
            if (uiWantsMouse || !CanUseSpatialRotationGizmo)
                CancelSpatialRotationGizmo();
            else if (input.IsLeftMouseDown)
                UpdateSpatialRotationGizmoDrag();
            else
            {
                UpdateSpatialRotationGizmoDrag();
                CompleteSpatialRotationGizmoDrag();
            }
        }
        else if (_legacyRotationGizmoDragging)
        {
            if (uiWantsMouse || !CanUseLegacyRotationGizmo)
                CancelLegacyRotationGizmo();
            else if (input.IsLeftMouseDown)
                UpdateLegacyRotationGizmoDrag();
            else
            {
                UpdateLegacyRotationGizmoDrag();
                CompleteLegacyRotationGizmoDrag();
            }
        }
        else if (_spatialScaleGizmoDragging)
        {
            if (uiWantsMouse || !CanUseSpatialScaleGizmo)
                CancelSpatialScaleGizmo();
            else if (input.IsLeftMouseDown)
                UpdateSpatialScaleGizmoDrag();
            else
            {
                UpdateSpatialScaleGizmoDrag();
                CompleteSpatialScaleGizmoDrag();
            }
        }
        else if (_spatialMoveGizmoDragging)
        {
            if (uiWantsMouse || !CanUseSpatialMoveGizmo)
                CancelSpatialMoveGizmo();
            else if (input.IsLeftMouseDown)
                UpdateSpatialMoveGizmoDrag();
            else
            {
                UpdateSpatialMoveGizmoDrag();
                CompleteSpatialMoveGizmoDrag();
            }
        }
        else if (_legacyMoveGizmoDragging)
        {
            if (uiWantsMouse || !CanUseLegacyMoveGizmo)
                CancelLegacyMoveGizmo();
            else if (input.IsLeftMouseDown)
                UpdateLegacyMoveGizmoDrag();
            else
            {
                UpdateLegacyMoveGizmoDrag();
                CompleteLegacyMoveGizmoDrag();
            }
        }

        UpdateGhostPreview(uiWantsMouse);

        bool selectClicked = input.ConsumeSelectClick(out bool selectGroup, out bool addToSelection);
        if (Mode == ClientGameMode.Builder && !uiWantsMouse && selectClicked)
            SelectTarget(selectGroup, addToSelection);

        bool undoClicked = input.ConsumeUndoBuilderEdit();
        if (Mode == ClientGameMode.Builder && !uiWantsKeyboard && undoClicked)
        {
            bool queued;
            if (_networkClient is not null)
            {
                queued = _networkClient.SendBuilderHistory(redo: false, out long requestId);
                if (queued) _pendingBuilderHistory.Add(requestId);
            }
            else queued = Ship.UndoBuilderEdit();
            Console.WriteLine(queued
                ? "Запрошена отмена последней строительной операции."
                : "Отмена недоступна: история пуста или запрос не отправлен.");
        }

        bool redoClicked = input.ConsumeRedoBuilderEdit();
        if (Mode == ClientGameMode.Builder && !uiWantsKeyboard && redoClicked)
        {
            bool queued;
            if (_networkClient is not null)
            {
                queued = _networkClient.SendBuilderHistory(redo: true, out long requestId);
                if (queued) _pendingBuilderHistory.Add(requestId);
            }
            else queued = Ship.RedoBuilderEdit();
            Console.WriteLine(queued
                ? "Запрошен повтор строительной операции."
                : "Повтор недоступен: история пуста или запрос не отправлен.");
        }

        bool copyClicked = input.ConsumeCopySelection();
        if (Mode == ClientGameMode.Builder && !uiWantsKeyboard && copyClicked)
            CopySelection();

        bool removeClicked = input.ConsumeRemoveClick();
        if (Mode == ClientGameMode.Builder && !uiWantsKeyboard && removeClicked)
            RemoveSelection();

        bool pasteClicked = input.ConsumePasteSelection();
        if (Mode == ClientGameMode.Builder && !uiWantsKeyboard && pasteClicked)
            BeginPastePreview();

        // ЛКМ устанавливает блок. Удаление выполняется отдельной клавишей Delete,
        // чтобы ПКМ можно было использовать для вращения строительной камеры.
        bool placeClicked = input.ConsumePlaceClick(out bool placeSelectGroup, out bool placeAddToSelection);
        if (Mode == ClientGameMode.Builder && !uiWantsMouse && !uiWantsKeyboard && placeClicked)
        {
            switch (ActiveTool)
            {
                case ShipBuilderTool.Place:
                    PlaceSpatialBlockAtCursor();
                    break;

                case ShipBuilderTool.Select:
                    SelectTarget(placeSelectGroup, placeAddToSelection);
                    break;

                case ShipBuilderTool.Remove:
                    // Если пользователь заранее выделил блоки, удаляем именно выделение.
                    // Без выделения инструмент работает по блоку под курсором; Shift+ЛКМ
                    // в этом случае выбирает связанную группу перед удалением.
                    if (SelectedBlockCount == 0)
                        SelectTarget(placeSelectGroup, addToSelection: false);
                    RemoveSelection();
                    break;

                case ShipBuilderTool.Copy:
                    SelectTarget(placeSelectGroup, placeAddToSelection);
                    CopySelection();
                    break;

                case ShipBuilderTool.Transform:
                    if (_transformRotateMode)
                    {
                        if (!TryBeginSpatialRotationGizmoDrag()
                            && !TryBeginLegacyRotationGizmoDrag()
                            && _selectedSpatialBlocks.Count == 0)
                            RotateSelection();
                    }
                    else if (_transformScaleMode)
                    {
                        TryBeginSpatialScaleGizmoDrag();
                    }
                    else if (!TryBeginSpatialMoveGizmoDrag() && !TryBeginLegacyMoveGizmoDrag())
                    {
                        MoveSelection();
                    }
                    break;

                case ShipBuilderTool.Move:
                    if (!TryBeginSpatialMoveGizmoDrag() && !TryBeginLegacyMoveGizmoDrag())
                        MoveSelection();
                    break;

                case ShipBuilderTool.Paste:
                    PasteSelection();
                    break;

                case ShipBuilderTool.Rotate:
                    if (!TryBeginSpatialRotationGizmoDrag()
                        && !TryBeginLegacyRotationGizmoDrag()
                        && _selectedSpatialBlocks.Count == 0)
                        RotateSelection();
                    break;
            }
        }

        // Всегда поглощаем F, но UI-поля не должны случайно управлять кораблём или стрелять.
        bool fireKeyPressed = input.ConsumeFire();
        bool mineKeyPressed = input.ConsumeMineAsteroid();
        bool transferCargoKeyPressed = input.ConsumeTransferCargoToStation();
        bool repairShipKeyPressed = input.ConsumeRepairShipAtStation();
        if (Mode == ClientGameMode.Gameplay
            && !uiWantsMouse
            && !uiWantsKeyboard
            && (placeClicked | fireKeyPressed))
        {
            Fire();
        }

        FindTarget();
        if (mineKeyPressed && Mode == ClientGameMode.Gameplay
            && !uiWantsMouse && !uiWantsKeyboard)
        {
            MineAsteroidAtAim();
        }

        if (transferCargoKeyPressed && Mode == ClientGameMode.Gameplay
            && !uiWantsMouse && !uiWantsKeyboard)
        {
            TransferCargoToStationAtAim();
        }

        if (repairShipKeyPressed && Mode == ClientGameMode.Gameplay
            && !uiWantsMouse && !uiWantsKeyboard)
        {
            RepairShipAtStationAtAim();
        }
    }

    private void ApplyNetworkMessages()
    {
        if (_networkClient is null)
            return;

        while (_networkClient.TryDequeueMessage(out var message))
        {
            if (message.Type == NetworkMessageTypes.ConnectionClosed)
            {
                if (_pendingRemovalRequestId != 0)
                {
                    _pendingRemovalRequestId = 0;
                    _pendingRemovals.Clear();
                    Console.WriteLine(
                        "Удаление не подтверждено: соединение с сервером потеряно. Выделение сохранено.");
                }

                _pendingWeaponRequests.Clear();
                _pendingMiningRequests.Clear();
                _pendingChatRequests.Clear();
                _pendingStationTransferRequests.Clear();
                _pendingStationRepairRequests.Clear();
                _shipCargoState = null;
                _stationStorageState = null;
                ClearBlueprintNetworkState(notifyServer: false);
                _blueprintPreviewPending = false;
                AppendChatLine(DateTimeOffset.UtcNow, "SERVER", $"Соединение потеряно: {message.Message}");
                SetCombatFeedback($"СОЕДИНЕНИЕ ПОТЕРЯНО: {message.Message}", accepted: false, durationSeconds: 6f);
                Console.WriteLine(message.Message);
                continue;
            }

            if (message.Type == NetworkMessageTypes.ShipCargoSnapshot)
            {
                if (message.Cargo is null
                    || !message.Cargo.IsValid
                    || message.Cargo.EntityId != _controlledEntityId)
                {
                    Console.WriteLine("Отклонён снимок трюма: некорректное состояние или чужой корабль.");
                    continue;
                }

                _shipCargoState = message.Cargo;
                continue;
            }

            if (message.Type == NetworkMessageTypes.StationStorageSnapshot)
            {
                if (message.StationStorage is null || !message.StationStorage.IsValid
                    || !_networkEntities.TryGetValue(message.StationStorage.EntityId, out EntityTransformInterpolator? station)
                    || !string.Equals(station.Current.PrototypeId, "station_mining_outpost", StringComparison.Ordinal))
                {
                    Console.WriteLine("Отклонён снимок хранилища: станция отсутствует в текущем интересе или данные некорректны.");
                    continue;
                }

                _stationStorageState = message.StationStorage;
                continue;
            }

            if (message.Type == NetworkMessageTypes.ChatMessage)
            {
                if (message.SenderPlayerId == _networkClient.PlayerId)
                    _pendingChatRequests.Remove(message.RequestId);
                AppendChatLine(
                    message.SentAtUtc ?? DateTimeOffset.UtcNow,
                    string.IsNullOrWhiteSpace(message.SenderName) ? "UNKNOWN" : message.SenderName,
                    message.Message);
                continue;
            }

            if (message.Type == NetworkMessageTypes.CommandResult)
            {
                if (_blueprintImportPreviewRequestId > 0
                    && message.RequestId == _blueprintImportPreviewRequestId)
                {
                    _blueprintImportPreviewRequestId = 0;
                    _blueprintPreviewPending = false;
                    if (message.Accepted && message.BlueprintImportToken is Guid token && token != Guid.Empty)
                    {
                        _blueprintImportToken = token;
                        _blueprintImportExpectedRevision = message.Revision;
                        _blueprintStatus = message.Message
                            + $" Серверная проверка: {message.BlueprintBlockCount} блок(ов), масса {message.BlueprintMass:0.0}, "
                            + $"габариты {message.BlueprintBoundsX:0.0} × {message.BlueprintBoundsY:0.0} × {message.BlueprintBoundsZ:0.0} м.";
                    }
                    else
                    {
                        _blueprintImportToken = null;
                        _blueprintImportExpectedRevision = -1;
                        _blueprintStatus = $"Сервер отклонил чертёж: {message.Message}";
                    }
                }

                if (_blueprintImportCommitRequestId > 0
                    && message.RequestId == _blueprintImportCommitRequestId)
                {
                    _blueprintImportCommitRequestId = 0;
                    _blueprintPreviewPending = false;
                    if (message.Accepted)
                    {
                        _blueprintImportToken = null;
                        _blueprintImportCommittedRevision = message.Revision;
                        _blueprintStatus = message.Message + " Ожидается полная синхронизация структуры.";
                    }
                    else
                    {
                        _blueprintImportToken = null;
                        _blueprintImportExpectedRevision = -1;
                        _blueprintImportCommittedRevision = null;
                        _blueprintStatus = $"Сервер не применил чертёж: {message.Message}";
                    }
                }

                if (_pendingRemovals.Remove(message.RequestId, out PendingRemoval? pendingRemoval))
                {
                    if (_pendingRemovalRequestId == message.RequestId)
                        _pendingRemovalRequestId = 0;

                    if (message.Accepted)
                    {
                        // Do not clear a newer selection the player made while the
                        // server was processing this delete transaction.
                        bool selectionUnchanged =
                            _selectedBlocks.SetEquals(pendingRemoval.SelectedLegacyCells)
                            && _selectedSpatialBlocks.SetEquals(pendingRemoval.SelectedSpatialIds);
                        if (selectionUnchanged)
                            ClearSelection();

                        Console.WriteLine($"Сервер подтвердил удаление: {message.Message}");
                    }
                    else
                    {
                        Console.WriteLine(
                            $"Сервер отклонил удаление: {message.Message}. Текущее выделение сохранено.");
                    }
                }

                if (_pendingBlockReplacements.Remove(message.RequestId))
                {
                    Console.WriteLine(message.Message);
                    if (message.Accepted)
                        ClearSelection();
                }

                if (_pendingBlockMirrors.Remove(message.RequestId))
                {
                    Console.WriteLine(message.Message);
                    if (message.Accepted)
                        ClearSelection();
                }

                if (_pendingChatRequests.Remove(message.RequestId) && !message.Accepted)
                    AppendChatLine(DateTimeOffset.UtcNow, "SERVER", message.Message);

                if (_pendingWeaponGroupAssignments.Remove(message.RequestId, out var weaponGroupAssignment))
                {
                    if (message.Accepted)
                    {
                        foreach (long instanceId in ResolveLocalWeaponInstanceIds(
                                     weaponGroupAssignment.LegacyCells,
                                     weaponGroupAssignment.SpatialInstanceIds))
                        {
                            _ = Ship.SetSpatialBlockParameter(
                                instanceId,
                                ShipStructureComponent.ShipWeaponGroupParameterName,
                                ParameterValue.Number(weaponGroupAssignment.Group));
                        }

                        _weaponGroupAssignmentStatus = message.Message;
                    }
                    else
                    {
                        _weaponGroupAssignmentStatus = $"Отклонено сервером: {message.Message}";
                    }
                }

                if (_pendingWeaponRequests.Remove(message.RequestId))
                    SetCombatFeedback(message.Message, message.Accepted, durationSeconds: 4f);
                if (_pendingMiningRequests.Remove(message.RequestId))
                    SetCombatFeedback(message.Message, message.Accepted, durationSeconds: 4f);
                if (_pendingStationTransferRequests.Remove(message.RequestId))
                    SetCombatFeedback(message.Message, message.Accepted, durationSeconds: 5f);
                if (_pendingStationRepairRequests.Remove(message.RequestId))
                    SetCombatFeedback(message.Message, message.Accepted, durationSeconds: 6f);
                if (message.RequestId == 0
                    && message.Message.Contains("Ваш корабль уничтожен", StringComparison.Ordinal))
                    SetCombatFeedback(
                        "КОРАБЛЬ УНИЧТОЖЕН — НАЖМИТЕ B, ЧТОБЫ ВЕРНУТЬСЯ В ЛИЧНУЮ ВЕРФЬ",
                        accepted: false,
                        durationSeconds: 8f);
                if (_pendingDeveloperCommandRequests.Remove(message.RequestId))
                {
                    DeveloperCommandFeedback = (message.Accepted ? "OK: " : "ОТКЛОНЕНО: ") + message.Message;
                }

                if (_pendingArenaCollisionStates.Remove(message.RequestId, out bool requestedArenaVisibility))
                {
                    if (message.Accepted)
                        DebugArenaVisible = requestedArenaVisibility;
                    else
                        Console.WriteLine($"Переключение тестовой арены отклонено: {message.Message}");
                }

                foreach (long entityId in _remoteShipSnapshotRequests
                    .Where(request => request.Value == message.RequestId)
                    .Select(request => request.Key)
                    .ToArray())
                {
                    _remoteShipSnapshotRequests.Remove(entityId);
                }

                if (message.Accepted && _pendingMoves.Remove(message.RequestId, out PendingMove? pendingMove))
                {
                    if (!Ship.TryMoveBlocks(pendingMove.Sources, pendingMove.DeltaX, pendingMove.DeltaY, pendingMove.DeltaZ))
                        Console.WriteLine("Ошибка локальной синхронизации: сервер принял перенос, но клиент не смог повторить его.");
                }
                else if (message.Accepted && _pendingRotations.Remove(message.RequestId, out PendingRotation? pendingRotation))
                {
                    if (!Ship.TryRotateBlocks(
                        pendingRotation.Sources,
                        pendingRotation.Pivot,
                        pendingRotation.Axis,
                        pendingRotation.QuarterTurns))
                        Console.WriteLine("Ошибка локальной синхронизации: сервер принял поворот, но клиент не смог повторить его.");
                }
                else if (_pendingBuilderHistory.Remove(message.RequestId))
                {
                    Console.WriteLine(message.Message);
                }
                else
                {
                    _pendingMoves.Remove(message.RequestId);
                    _pendingRotations.Remove(message.RequestId);
                }

                if (_pendingHomeReturn && !message.Accepted)
                    _pendingHomeReturn = false;

                if (!message.Accepted && message.RequestId == 0 && _pendingModeChange.HasValue)
                {
                    _pendingModeChange = null;
                    Console.WriteLine($"Переключение пространства отклонено: {message.Message}");
                }
                else
                {
                    Console.WriteLine(message.Accepted
                        ? $"Сервер: {message.Message}"
                        : $"Команда отклонена: {message.Message}");
                }
                continue;
            }

            if (message.Type == NetworkMessageTypes.RemoteShipSnapshot)
            {
                if (message.RemoteShips is not null)
                {
                    foreach (RemoteShipState snapshot in message.RemoteShips)
                    {
                        // A recovery response can arrive after this entity left the interest set.
                        // Do not resurrect geometry for an entity that is no longer tracked.
                        if (_networkEntities.ContainsKey(snapshot.EntityId))
                            ApplyRemoteShipSnapshots([snapshot]);

                        _remoteShipSnapshotRequests.Remove(snapshot.EntityId);
                    }
                }
                continue;
            }

            if (message.Type == NetworkMessageTypes.EntitySnapshot)
            {
                if (message.Entities is null
                    || message.ControlledSectorId is not SectorId controlledSectorId
                    || !controlledSectorId.IsValid
                    || message.ControlledSectorCoordinates is not SectorCoordinates controlledSectorCoordinates
                    || message.EntityRevision <= _entityRevision
                    || message.ControlledEntityId <= 0)
                    continue;

                bool containsOwnedShip = message.Entities.Any(state =>
                    state.EntityId == message.ControlledEntityId
                    && state.PrototypeId == "ship_scout"
                    && state.IsValid);
                if (!containsOwnedShip)
                {
                    Console.WriteLine("Отклонён ECS snapshot: собственный корабль отсутствует в списке сущностей.");
                    continue;
                }

                _networkEntities.Clear();
                _remoteShipStates.Clear();
                _remoteShipSnapshotRequests.Clear();
                _stationStorageState = null;
                foreach (EntityTransformState state in message.Entities)
                {
                    if (!state.IsValid)
                        continue;

                    _networkEntities[state.EntityId] = new EntityTransformInterpolator(state);
                }

                ApplyRemoteShipSnapshots(message.RemoteShips);
                if (_controlledEntityId != message.ControlledEntityId)
                    _shipCargoState = null;
                _controlledEntityId = message.ControlledEntityId;
                _controlledSectorId = controlledSectorId;
                if (_pendingHomeReturn && controlledSectorId == GalaxyRegistry.HomeSectorId)
                {
                    _pendingHomeReturn = false;
                    SetDebugArenaVisible(true);
                    Console.WriteLine("Домашний сектор открыт. Тестовый полигон включён.");
                }

                _entityRevision = message.EntityRevision;
                Console.WriteLine($"Получен ECS snapshot: {_networkEntities.Count} сущн., revision {_entityRevision}.");
                continue;
            }

            if (message.Type == NetworkMessageTypes.EntityDelta)
            {
                if (message.EntityRevision <= _entityRevision)
                    continue;

                if (_entityRevision < 0 || message.EntityRevision != _entityRevision + 1)
                {
                    Console.WriteLine(
                        $"Пропущено обновление ECS: ожидалась revision {_entityRevision + 1}, получена {message.EntityRevision}.");
                    continue;
                }

                if (message.RemovedEntityIds is not null)
                {
                    foreach (long entityId in message.RemovedEntityIds)
                    {
                        if (entityId == _controlledEntityId)
                            _shipCargoState = null;
                        if (_stationStorageState?.EntityId == entityId)
                            _stationStorageState = null;
                        _networkEntities.Remove(entityId);
                        _remoteShipStates.Remove(entityId);
                        _remoteShipSnapshotRequests.Remove(entityId);
                    }
                }

                if (message.Entities is not null)
                {
                    foreach (EntityTransformState state in message.Entities)
                    {
                        if (!state.IsValid)
                            continue;

                        if (_networkEntities.TryGetValue(state.EntityId, out EntityTransformInterpolator? interpolator)
                            && string.Equals(interpolator.Current.PrototypeId, state.PrototypeId, StringComparison.Ordinal))
                        {
                            interpolator.Push(state);
                        }
                        else
                        {
                            _networkEntities[state.EntityId] = new EntityTransformInterpolator(state);
                        }
                    }
                }

                ApplyRemoteShipSnapshots(message.RemoteShips);
                ApplyRemoteShipGeometryDeltas(message.RemoteShipDeltas);
                _entityRevision = message.EntityRevision;
                continue;
            }

            if (message.Blocks is null || message.Revision <= _worldRevision)
                continue;

            SpatialBlockState[] spatialStates = message.SpatialBlocks ?? [];
            if (spatialStates.Length > BlockStructure.MaximumSpatialBlockCount)
            {
                Console.WriteLine("Отклонён снимок мира: слишком много свободных spatial-блоков.");
                continue;
            }

            var spatialIds = new HashSet<long>();
            var spatialBlocks = new SpatialBlock[spatialStates.Length];
            bool validSpatialState = true;
            for (int i = 0; i < spatialStates.Length; i++)
            {
                if (!spatialStates[i].TryToSpatialBlock(_registry, out spatialBlocks[i])
                    || !spatialIds.Add(spatialBlocks[i].InstanceId))
                {
                    validSpatialState = false;
                    break;
                }
            }

            if (!validSpatialState)
            {
                Console.WriteLine("Отклонён снимок мира: некорректная геометрия свободных блоков.");
                continue;
            }

            // Сервер присылает WorldSnapshot после смены пространства и после атомарного
            // импорта blueprint. Размеры и тип ядра могут отличаться от локальной заготовки.
            if (message.Type == NetworkMessageTypes.WorldSnapshot && _pendingModeChange is ClientGameMode confirmedMode)
            {
                ApplyModeLocally(confirmedMode);
                _pendingModeChange = null;
            }

            if (!TryEnsureNetworkWorldDimensions(message))
                continue;

            var grid = Ship.Grid;
            if (message.Type == NetworkMessageTypes.WorldSnapshot)
            {
                // Начальный снимок полностью заменяет локальное представление песочницы.
                for (int z = 0; z < grid.SizeZ; z++)
                for (int y = 0; y < grid.SizeY; y++)
                for (int x = 0; x < grid.SizeX; x++)
                    grid.RemoveBlock(x, y, z);
            }
            else if (message.Type == NetworkMessageTypes.WorldDelta)
            {
                // TCP сохраняет порядок. Пропуск revision означает рассинхронизацию, поэтому
                // не применяем частичное обновление поверх неизвестного состояния.
                if (message.Revision != _worldRevision + 1)
                {
                    Console.WriteLine(
                        $"Пропущено обновление мира: ожидалась revision {_worldRevision + 1}, получена {message.Revision}.");
                    continue;
                }
            }
            else
            {
                continue;
            }

            foreach (var state in message.Blocks)
            {
                if (!grid.IsInside(state.X, state.Y, state.Z))
                    continue;

                if (state.BlockId == 0)
                {
                    // В delta пустая ячейка является явной командой удаления.
                    if (message.Type == NetworkMessageTypes.WorldDelta)
                        grid.RemoveBlock(state.X, state.Y, state.Z);
                    continue;
                }

                if (_registry.Find(state.BlockId) is null || state.Health == 0)
                    continue;

                grid.SetBlock(state.X, state.Y, state.Z,
                    new Block(state.BlockId, state.Health));
            }

            Ship.Refresh();
            if (!Ship.TryReplaceSpatialBlocks(spatialBlocks))
            {
                Console.WriteLine("Снимок мира не применён: свободные блоки пересекаются или не связаны с ядром.");
                continue;
            }

            foreach (WeaponGroupState weaponGroup in message.WeaponGroups ?? [])
            {
                if (!weaponGroup.IsValid)
                    continue;

                long localInstanceId = weaponGroup.InstanceId;
                if (weaponGroup.LegacyCell is BlockCell cell)
                {
                    if (!Ship.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock legacyBlock))
                        continue;
                    localInstanceId = legacyBlock.InstanceId;
                }

                if (!Ship.TryGetSpatialBlock(localInstanceId, out SpatialBlock weaponBlock)
                    || !Ship.IsSpatialBlockConnected(localInstanceId)
                    || _registry.Find(weaponBlock.Block.Id)?.Weapon is null)
                {
                    continue;
                }

                if (Ship.TryGetSpatialBlockParameter(
                        localInstanceId,
                        ShipStructureComponent.ShipWeaponGroupParameterName,
                        out ParameterValue currentGroup)
                    && currentGroup.Type == ParameterType.Number
                    && currentGroup.AsNumber() == weaponGroup.Group)
                {
                    continue;
                }

                _ = Ship.SetSpatialBlockParameter(
                    localInstanceId,
                    ShipStructureComponent.ShipWeaponGroupParameterName,
                    ParameterValue.Number(weaponGroup.Group));
            }

            _worldRevision = message.Revision;
            if (_blueprintImportCommittedRevision is long committedRevision
                && message.Type == NetworkMessageTypes.WorldSnapshot
                && message.Revision >= committedRevision)
            {
                _blueprintImportCommittedRevision = null;
                _blueprintPreviewStructure = null;
                _blueprintPreviewDocument = null;
                _blueprintImportToken = null;
                _blueprintStatus = "Серверная верфь синхронизирована с импортированным чертежом.";
            }
            PrintStats();
        }
    }

    private bool TryEnsureNetworkWorldDimensions(ServerMessage message)
    {
        if (message.GridSizeX == 0 && message.GridSizeY == 0 && message.GridSizeZ == 0)
            return true;

        if (message.GridSizeX is < 3 or > 256
            || message.GridSizeY is < 3 or > 256
            || message.GridSizeZ is < 3 or > 256
            || string.IsNullOrWhiteSpace(message.CorePrototypeId))
        {
            Console.WriteLine("Отклонено сетевое состояние: некорректные размеры сетки или CorePrototypeId.");
            return false;
        }

        if (!_registry.TryGet(message.CorePrototypeId, out BlockDefinition coreDefinition)
            || !coreDefinition.IsCore)
        {
            Console.WriteLine("Отклонено сетевое состояние: сервер сообщил неизвестный или не-core прототип ядра.");
            return false;
        }

        // Для WorldDelta нельзя пересоздавать сетку только потому, что ядро уже уничтожено:
        // delta содержит лишь изменённые ячейки. CorePrototypeId нужен для проверки payload,
        // а полная замена ядра приходит через полный snapshot.
        bool sameGrid = Ship.Grid.SizeX == message.GridSizeX
            && Ship.Grid.SizeY == message.GridSizeY
            && Ship.Grid.SizeZ == message.GridSizeZ;
        if (sameGrid)
            return true;

        BlockStructure replacement;
        try
        {
            replacement = new BlockStructure(
                Mode == ClientGameMode.Builder ? "Строительный корабль" : "Игровой корабль",
                message.GridSizeX,
                message.GridSizeY,
                message.GridSizeZ,
                _registry,
                message.CorePrototypeId);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            Console.WriteLine($"Не удалось создать сетевую структуру с новыми размерами: {exception.Message}");
            return false;
        }

        replacement.Transform.Position = Ship.Transform.Position;
        replacement.Transform.Rotation = Ship.Transform.Rotation;
        if (Mode == ClientGameMode.Builder)
            _builderShip = replacement;
        else
            _gameplayShip = replacement;
        Ship = replacement;
        RefreshActiveStructures();
        ResetBuilderInteractionState();
        _adaptiveMeshCache.Clear();
        _feedbackStructureComponent = null;
        _blueprintPreviewStructure = null;
        _blueprintPreviewDocument = null;
        return true;
    }

    private void ApplyRemoteShipSnapshots(RemoteShipState[]? snapshots)
    {
        if (snapshots is null)
            return;

        foreach (RemoteShipState snapshot in snapshots)
        {
            if (!RemoteShipGeometrySynchronizer.IsValidSnapshot(snapshot, _registry))
            {
                Console.WriteLine($"Отклонён snapshot геометрии корабля #{snapshot.EntityId}: некорректные данные.");
                continue;
            }

            if (!_remoteShipStates.TryGetValue(snapshot.EntityId, out RemoteShipState? current)
                || current.GeometryRevision <= snapshot.GeometryRevision)
            {
                _remoteShipStates[snapshot.EntityId] = snapshot;
            }

            // Даже если ответ оказался старее уже применённого состояния, актуальная база у клиента есть.
            _remoteShipSnapshotRequests.Remove(snapshot.EntityId);
        }
    }

    private void ApplyRemoteShipGeometryDeltas(RemoteShipGeometryDelta[]? deltas)
    {
        if (deltas is null)
            return;

        foreach (RemoteShipGeometryDelta delta in deltas)
        {
            _remoteShipStates.TryGetValue(delta.EntityId, out RemoteShipState? current);
            RemoteShipGeometryApplyStatus status = RemoteShipGeometrySynchronizer.TryApplyDelta(
                current, delta, _registry, out RemoteShipState? updated);

            if (status == RemoteShipGeometryApplyStatus.Applied && updated is not null)
            {
                _remoteShipStates[delta.EntityId] = updated;
                continue;
            }

            Console.WriteLine(
                $"Геометрия корабля #{delta.EntityId} рассинхронизирована ({status}); запрашиваю полный snapshot.");
            RequestRemoteShipSnapshot(delta.EntityId, current?.GeometryRevision ?? 0);
        }
    }

    private void RequestRemoteShipSnapshot(long entityId, long knownGeometryRevision)
    {
        if (_remoteShipSnapshotRequests.ContainsKey(entityId))
            return;

        if (_networkClient is not null
            && _networkClient.SendRemoteShipSnapshotRequest(entityId, knownGeometryRevision, out long requestId))
        {
            _remoteShipSnapshotRequests[entityId] = requestId;
        }
    }

    /// <summary>
    /// Оценивает активность установленных двигателей для панели и пульсирующей подсветки блоков.
    /// Это клиентский прогноз по текущим командам, а не серверная телеметрия.
    /// </summary>
    private void UpdateEngineFeedback(ShipControlState input)
    {
        _activeEngineLevels.Clear();
        if (Mode != ClientGameMode.Gameplay)
        {
            EngineFeedback = ShipEngineFeedback.Empty;
            ManeuveringStats = ShipManeuveringStats.None;
            return;
        }

        // Компонент хранит кэш по GeometryRevision, поэтому не пересчитывает
        // характеристики каждого блока заново на каждом кадре.
        if (!ReferenceEquals(_feedbackStructure, Ship) || _feedbackStructureComponent is null)
        {
            _feedbackStructure = Ship;
            _feedbackStructureComponent = new ShipStructureComponent(Ship);
        }

        IReadOnlyList<ShipActuatorInstance> actuators = _feedbackStructureComponent.GetActuators();
        ManeuveringStats = _feedbackStructureComponent.GetManeuveringStats();
        EngineFeedback = ShipEngineFeedbackCalculator.Calculate(
            actuators,
            Ship.Stats.CenterOfMass,
            input);

        foreach (ShipActuatorInfluence actuator in EngineFeedback.ActiveActuators)
            _activeEngineLevels[actuator.InstanceId] = actuator.Activity;
    }

    private Vector3 ApplyEngineActivityTint(Vector3 color, long instanceId)
    {
        if (!_activeEngineLevels.TryGetValue(instanceId, out float activity))
            return color;

        // Тёплая пульсация обозначает блоки, которые сейчас влияют на движение.
        // Это чисто клиентская заглушка до появления отдельных exhaust/emissive-мешей.
        float pulse = 0.78f + 0.22f * (0.5f + 0.5f * MathF.Sin(_engineEffectTime * 12f));
        float blend = Math.Clamp(activity * pulse * 0.92f, 0f, 0.92f);
        return Vector3.Lerp(color, new Vector3(1f, 0.48f, 0.12f), blend);
    }

    /// <summary>
    /// Оценивает скорость по движению клиентского трансформа. Это диагностическое измерение,
    /// а не серверная скорость: отдельные PhysicsComponent ещё не передаются клиенту.
    /// Телепорты и смена сектора сбрасывают выборку, чтобы не показывать ложный пик скорости.
    /// </summary>
    private void UpdateDebugTelemetry(float deltaSeconds)
    {
        if (Mode != ClientGameMode.Gameplay || !float.IsFinite(deltaSeconds)
            || deltaSeconds <= 1e-5f || deltaSeconds > 1f)
        {
            _hasDebugTelemetrySample = false;
            _debugMeasuredVelocity = Vector3.Zero;
            _debugMeasuredAcceleration = Vector3.Zero;
            _debugAngularSpeedDegreesPerSecond = 0f;
            return;
        }

        Vector3 position = Ship.Transform.Position;
        Quaternion rotation = Ship.Transform.Rotation;
        if (!_hasDebugTelemetrySample)
        {
            _debugPreviousPosition = position;
            _debugPreviousRotation = rotation;
            _debugMeasuredVelocity = Vector3.Zero;
            _debugMeasuredAcceleration = Vector3.Zero;
            _debugAngularSpeedDegreesPerSecond = 0f;
            _hasDebugTelemetrySample = true;
            return;
        }

        Vector3 displacement = position - _debugPreviousPosition;
        // Переход/телепорт не является физическим ускорением.
        if (!IsFinite(displacement) || displacement.LengthSquared() > 10_000f)
        {
            _debugMeasuredVelocity = Vector3.Zero;
            _debugMeasuredAcceleration = Vector3.Zero;
            _debugAngularSpeedDegreesPerSecond = 0f;
            _debugPreviousPosition = position;
            _debugPreviousRotation = rotation;
            return;
        }

        Vector3 measuredVelocity = displacement / deltaSeconds;
        _debugMeasuredAcceleration = (measuredVelocity - _debugMeasuredVelocity) / deltaSeconds;
        _debugMeasuredVelocity = measuredVelocity;

        Quaternion deltaRotation = Quaternion.Normalize(
            rotation * Quaternion.Inverse(_debugPreviousRotation));
        float absoluteW = Math.Clamp(MathF.Abs(deltaRotation.W), 0f, 1f);
        float angleRadians = 2f * MathF.Acos(absoluteW);
        _debugAngularSpeedDegreesPerSecond =
            angleRadians / deltaSeconds * (180f / MathF.PI);

        _debugPreviousPosition = position;
        _debugPreviousRotation = rotation;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    /// <summary>Шаг симуляции с фиксированным интервалом.</summary>
    public void FixedUpdate(float stepSeconds)
    {
        // Скорость дрона берётся из параметра, который задан уже после создания объекта.
        float speed = Drone.Parameters.TryGet("OrbitSpeed", out var value) ? (float)value.AsNumber() : 0f;
        _droneAngle += speed * stepSeconds;

        Drone.Transform.Position = new Vector3(MathF.Cos(_droneAngle) * 11f, 3f, MathF.Sin(_droneAngle) * 11f);
        Drone.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -_droneAngle * 3f);
    }

    /// <summary>Собирает список всего, что нужно нарисовать в этом кадре.</summary>
    public void BuildDrawList(float aspectRatio, List<DrawItem> items)
    {
        items.Clear();

        var projection = Camera.CreateProjection(aspectRatio);
        projection.M22 *= -1f; // В Vulkan ось Y экрана направлена вниз, поэтому переворачиваем её.
        var viewProjection = Camera.ViewMatrix * projection;

        foreach (var structure in _structures)
        {
            // Отдельный preview-чертёж подменяет только визуальный слой активного
            // Builder-корабля. Состояние Ship и gameplayShip не меняется до Apply.
            if (Mode == ClientGameMode.Builder
                && ReferenceEquals(structure, Ship)
                && _blueprintPreviewStructure is not null)
            {
                AddStructure(_blueprintPreviewStructure, viewProjection, items, blueprintPreview: true);
            }
            else
            {
                AddStructure(structure, viewProjection, items);
            }
        }

        if (Mode == ClientGameMode.Gameplay && DebugArenaAvailable && DebugArenaVisible)
            DebugTestArena.AppendDrawItems(viewProjection, items, DebugSpeedKilometersPerHour);

        if (CanUseSpatialScaleGizmo)
            AddSpatialScaleGizmo(viewProjection, items);
        else if (CanUseSpatialMoveGizmo)
            AddSpatialMoveGizmo(viewProjection, items);
        else if (CanUseLegacyMoveGizmo)
            AddLegacyMoveGizmo(viewProjection, items);

        if (CanUseSpatialRotationGizmo)
        {
            AddSpatialRotationPreview(viewProjection, items);
            AddSpatialRotationGizmo(viewProjection, items);
        }
        else if (CanUseLegacyRotationGizmo)
        {
            AddLegacyRotationGizmo(viewProjection, items);
        }

        // ECS-сущности игрового мира не попадают в личную строительную комнату.
        if (Mode == ClientGameMode.Gameplay)
        foreach (EntityTransformInterpolator interpolator in _networkEntities.Values)
        {
            EntityTransformState state = interpolator.Current;
            if (state.EntityId == _controlledEntityId)
                continue;

            if (_remoteShipStates.TryGetValue(state.EntityId, out RemoteShipState? remoteShip))
            {
                Quaternion remoteRotation = state.Rotation.ToQuaternion();
                Vector3 remoteLight = Vector3.Transform(LightDirection, Quaternion.Inverse(remoteRotation));
                Matrix4x4 remoteTransform = Matrix4x4.CreateScale(state.Scale.ToVector3())
                    * Matrix4x4.CreateFromQuaternion(remoteRotation)
                    * Matrix4x4.CreateTranslation(state.Position.ToVector3());

                foreach (BlockState block in remoteShip.Blocks)
                {
                    BlockDefinition? definition = _registry.Find(block.BlockId);
                    if (definition is null)
                        continue;

                    float health = Math.Clamp(
                        block.Health / (float)definition.GetMaximumHealth(BlockDimensions.Unit), 0f, 1f);
                    Vector3 remoteColor = definition.Color * (0.4f + 0.6f * health);
                    Vector3 localPosition = new(
                        block.X + 0.5f - remoteShip.SizeX * 0.5f,
                        block.Y + 0.5f - remoteShip.SizeY * 0.5f,
                        block.Z + 0.5f - remoteShip.SizeZ * 0.5f);
                    Matrix4x4 remoteModel = Matrix4x4.CreateTranslation(localPosition) * remoteTransform;
                    items.Add(new DrawItem
                    {
                        Mvp = remoteModel * viewProjection,
                        Color = new Vector4(remoteColor, 1f),
                        LightTint = new Vector4(remoteLight, 0.25f),
                        NormalScale = Vector4.One,
                        MeshId = ConvexBlockMeshBuilder.GetMeshId(definition.Shape),
                    });
                }

                foreach (SpatialBlockState spatialState in remoteShip.SpatialBlocks ?? [])
                {
                    if (!spatialState.TryToSpatialBlock(_registry, out SpatialBlock spatial))
                        continue;

                    BlockDefinition? definition = _registry.Find(spatial.Block.Id);
                    if (definition is null)
                        continue;

                    BlockInstanceGeometry geometry = spatial.Geometry;
                    float health = Math.Clamp(
                        spatial.Block.Health / (float)definition.GetMaximumHealth(geometry.Dimensions, spatial.ShapeOverride), 0f, 1f);
                    Vector3 remoteColor = definition.Color * (0.4f + 0.6f * health);
                    Matrix4x4 remoteModel = Matrix4x4.CreateScale(geometry.Dimensions.Value)
                        * Matrix4x4.CreateFromQuaternion(geometry.Orientation)
                        * Matrix4x4.CreateTranslation(geometry.Center)
                        * remoteTransform;
                    Vector3 blockLight = Vector3.Transform(remoteLight, Quaternion.Inverse(geometry.Orientation));
                    items.Add(new DrawItem
                    {
                        Mvp = remoteModel * viewProjection,
                        Color = new Vector4(remoteColor, 1f),
                        LightTint = new Vector4(blockLight, 0.25f),
                        NormalScale = GetInverseScale(geometry.Dimensions.Value),
                        MeshId = ConvexBlockMeshBuilder.GetMeshId(spatial.ShapeOverride ?? definition.Shape),
                    });
                }

                continue;
            }

            Vector3 worldPosition = state.Position.ToVector3();
            Quaternion worldRotation = state.Rotation.ToQuaternion();
            if (state.PrototypeId == "projectile_slug")
                AddProjectileTrail(worldPosition, worldRotation, viewProjection, items);
            else if (state.PrototypeId == "effect_mining_beam")
            {
                AddMiningBeam(worldPosition, worldRotation, state.Scale.ToVector3(), viewProjection, items);
                continue;
            }
            else if (state.PrototypeId is "effect_muzzle_flash" or "effect_projectile_impact")
            {
                AddCombatEffect(worldPosition, worldRotation, state.PrototypeId, viewProjection, items);
                continue;
            }

            Vector3 proxyScale = state.Scale.ToVector3();
            if (state.PrototypeId == "ship_scout")
                proxyScale *= new Vector3(7f, 1f, 9f);

            var model = Matrix4x4.CreateScale(proxyScale)
                * Matrix4x4.CreateFromQuaternion(worldRotation)
                * Matrix4x4.CreateTranslation(worldPosition);

            // Generic ECS entities use lightweight proxies. The projectile core is bright
            // and its local trail is rendered separately behind the replicated transform.
            Vector4 color = state.PrototypeId switch
            {
                "ship_scout" => new Vector4(1f, 0.62f, 0.24f, 1f),
                "projectile_slug" => new Vector4(1f, 0.82f, 0.28f, 1f),
                _ => new Vector4(0.2f, 0.75f, 1f, 1f)
            };

            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = color,
                LightTint = new Vector4(LightDirection, 0.25f),
            });
        }

        if (Mode == ClientGameMode.Builder)
        {
            AddSpatialPlacementGrid(viewProjection, items);
            AddGhostPreview(viewProjection, items);
            AddSpatialGhostPreview(viewProjection, items);
        }

    }

    private static void AddProjectileTrail(
        Vector3 position,
        Quaternion rotation,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        const float length = 0.95f;
        const float width = 0.045f;
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, rotation);
        Vector3 center = position - forward * (length * 0.58f);
        Vector3 dimensions = new(width, width, length);
        Matrix4x4 model = Matrix4x4.CreateScale(dimensions)
            * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(center);

        items.Add(new DrawItem
        {
            Mvp = model * viewProjection,
            Color = new Vector4(1f, 0.3f, 0.035f, 1f),
            LightTint = new Vector4(LightDirection, 0.25f),
            NormalScale = GetInverseScale(dimensions),
            MeshId = ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.Box),
        });
    }

    private static void AddMiningBeam(
        Vector3 position,
        Quaternion rotation,
        Vector3 dimensions,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        float length = Math.Clamp(dimensions.Z, 0.1f, 24f);
        AddCombatEffectBox(
            position,
            rotation,
            new Vector3(0.12f, 0.12f, length),
            new Vector4(0.08f, 0.62f, 0.72f, 1f),
            viewProjection,
            items);
        AddCombatEffectBox(
            position,
            rotation,
            new Vector3(0.045f, 0.045f, length),
            new Vector4(0.78f, 1f, 0.96f, 1f),
            viewProjection,
            items);
    }

    private static void AddCombatEffect(
        Vector3 position,
        Quaternion rotation,
        string prototypeId,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        bool muzzleFlash = string.Equals(prototypeId, "effect_muzzle_flash", StringComparison.Ordinal);
        if (muzzleFlash)
        {
            AddCombatEffectBox(position, rotation, new Vector3(0.18f), new Vector4(1f, 0.96f, 0.68f, 1f), viewProjection, items);
            AddCombatEffectBox(position, rotation, new Vector3(0.07f, 0.07f, 0.52f), new Vector4(1f, 0.72f, 0.18f, 1f), viewProjection, items);
            AddCombatEffectBox(position, rotation, new Vector3(0.38f, 0.065f, 0.065f), new Vector4(1f, 0.56f, 0.09f, 1f), viewProjection, items);
            AddCombatEffectBox(position, rotation, new Vector3(0.065f, 0.38f, 0.065f), new Vector4(1f, 0.56f, 0.09f, 1f), viewProjection, items);
            return;
        }

        AddCombatEffectBox(position, rotation, new Vector3(0.24f), new Vector4(1f, 0.92f, 0.52f, 1f), viewProjection, items);
        AddCombatEffectBox(position, rotation, new Vector3(0.72f, 0.065f, 0.065f), new Vector4(1f, 0.34f, 0.055f, 1f), viewProjection, items);
        AddCombatEffectBox(position, rotation, new Vector3(0.065f, 0.72f, 0.065f), new Vector4(1f, 0.34f, 0.055f, 1f), viewProjection, items);
        AddCombatEffectBox(position, rotation, new Vector3(0.065f, 0.065f, 0.72f), new Vector4(1f, 0.5f, 0.08f, 1f), viewProjection, items);
    }

    private static void AddCombatEffectBox(
        Vector3 position,
        Quaternion rotation,
        Vector3 dimensions,
        Vector4 color,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        Matrix4x4 model = Matrix4x4.CreateScale(dimensions)
            * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(position);
        items.Add(new DrawItem
        {
            Mvp = model * viewProjection,
            Color = color,
            LightTint = new Vector4(LightDirection, 0.25f),
            NormalScale = GetInverseScale(dimensions),
            MeshId = ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.Box),
        });
    }
    /// <summary>
    /// Рисует все блоки структуры. Цвет берётся из прототипа блока, а яркость зависит от оставшегося здоровья:
    /// повреждённый блок темнее. Положение блока считается в системе структуры и переводится в мир её матрицей.
    /// </summary>
    private void AddStructure(
        BlockStructure structure,
        Matrix4x4 viewProjection,
        List<DrawItem> items,
        bool blueprintPreview = false)
    {
        var structureMatrix = structure.WorldMatrix;
        var lightInStructure = LightDirection;
        if (Matrix4x4.Decompose(structureMatrix, out _, out var rotation, out _))
            lightInStructure = Vector3.Transform(LightDirection, Quaternion.Inverse(rotation));

        var grid = structure.Grid;
        for (int z = 0; z < grid.SizeZ; z++)
        for (int y = 0; y < grid.SizeY; y++)
        for (int x = 0; x < grid.SizeX; x++)
        {
            var block = grid.GetBlock(x, y, z);
            var definition = _registry.Find(block.Id);
            if (definition is null) continue;
            if (structure.TryGetAdaptiveBlock(x, y, z, out _)) continue;
            if (definition.Shape == BlockShapeKind.Box && IsFullyEnclosed(structure, x, y, z)) continue;

            float healthFraction = Math.Clamp(
                block.Health / (float)definition.GetMaximumHealth(BlockDimensions.Unit), 0f, 1f);
            float brightness = 0.4f + 0.6f * healthFraction;

            // Выделение игрока показываем холодным голубым цветом; прицел остаётся отдельной подсветкой.
            bool hasSpatialInstance = structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock legacySpatial);
            bool selected = !blueprintPreview && structure == Ship
                && (_selectedBlocks.Contains((x, y, z))
                    || hasSpatialInstance && _selectedSpatialBlocks.Contains(legacySpatial.InstanceId));
            bool targeted = !blueprintPreview && !IsSpatialTargetActive && structure == _targetStructure
                && _target.X == x && _target.Y == y && _target.Z == z;
            if (!blueprintPreview && IsSpatialTargetActive
                && structure == _spatialTargetStructure && hasSpatialInstance)
                targeted = legacySpatial.InstanceId == _spatialTarget.Block.InstanceId;
            float tint = blueprintPreview ? 0.18f
                : !structure.IsConnected(x, y, z) ? 0.55f : targeted ? 0.45f : 0f;
            Vector3 blockColor = blueprintPreview
                ? new Vector3(0.12f, 0.82f, 1f)
                : definition.Color * brightness;
            if (selected)
                blockColor = Vector3.Lerp(blockColor, new Vector3(0.2f, 0.75f, 1f), 0.8f);
            if (!blueprintPreview && structure == Ship && hasSpatialInstance)
                blockColor = ApplyEngineActivityTint(blockColor, legacySpatial.InstanceId);

            var model = Matrix4x4.CreateTranslation(structure.CellToLocal(x, y, z)) * structureMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(blockColor, blueprintPreview ? 0.72f : 1f),
                LightTint = new Vector4(lightInStructure, tint),
                NormalScale = Vector4.One,
                MeshId = ConvexBlockMeshBuilder.GetMeshId(definition.Shape),
            });
        }

        // Freeform OBB-блоки рисуются отдельным проходом. Legacy-ячейки уже
        // отрисованы сеточным проходом выше, поэтому здесь пропускаются.
        foreach (SpatialBlock spatialBlock in structure.EnumerateSpatialBlocks())
        {
            if (structure.IsLegacySpatialBlock(spatialBlock.InstanceId))
                continue;

            BlockDefinition? definition = _registry.Find(spatialBlock.Block.Id);
            if (definition is null)
                continue;

            Vector3 dimensions = spatialBlock.Geometry.Dimensions.Value;
            float healthFraction = Math.Clamp(
                spatialBlock.Block.Health / (float)definition.GetMaximumHealth(
                    spatialBlock.Geometry.Dimensions, spatialBlock.ShapeOverride),
                0f, 1f);
            float brightness = 0.4f + 0.6f * healthFraction;
            bool selected = !blueprintPreview
                && structure == Ship && _selectedSpatialBlocks.Contains(spatialBlock.InstanceId);
            bool targeted = !blueprintPreview && IsSpatialTargetActive
                && structure == _spatialTargetStructure
                && spatialBlock.InstanceId == _spatialTarget.Block.InstanceId;
            float tint = blueprintPreview ? 0.18f
                : !structure.IsSpatialBlockConnected(spatialBlock.InstanceId)
                    ? 0.55f
                    : targeted ? 0.45f : 0f;
            Vector3 blockColor = blueprintPreview
                ? new Vector3(0.12f, 0.82f, 1f)
                : definition.Color * brightness;
            if (selected)
                blockColor = Vector3.Lerp(blockColor, new Vector3(0.2f, 0.75f, 1f), 0.8f);
            if (!blueprintPreview && structure == Ship)
                blockColor = ApplyEngineActivityTint(blockColor, spatialBlock.InstanceId);

            Matrix4x4 model = Matrix4x4.CreateScale(dimensions)
                * Matrix4x4.CreateFromQuaternion(spatialBlock.Geometry.Orientation)
                * Matrix4x4.CreateTranslation(spatialBlock.Geometry.Center)
                * structureMatrix;
            Vector3 blockLight = Vector3.Transform(
                lightInStructure, Quaternion.Inverse(spatialBlock.Geometry.Orientation));
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(blockColor, blueprintPreview ? 0.72f : 1f),
                LightTint = new Vector4(blockLight, tint),
                NormalScale = GetInverseScale(dimensions),
                MeshId = ConvexBlockMeshBuilder.GetMeshId(spatialBlock.ShapeOverride ?? definition.Shape),
            });
        }

    }

    private static Vector4 GetInverseScale(Vector3 dimensions) =>
        new(1f / dimensions.X, 1f / dimensions.Y, 1f / dimensions.Z, 0f);

    private static bool IsFullyEnclosed(BlockStructure structure, int x, int y, int z)
    {
        var grid = structure.Grid;
        return !grid.GetBlock(x + 1, y, z).IsAir && !grid.GetBlock(x - 1, y, z).IsAir &&
               !grid.GetBlock(x, y + 1, z).IsAir && !grid.GetBlock(x, y - 1, z).IsAir &&
               !grid.GetBlock(x, y, z + 1).IsAir && !grid.GetBlock(x, y, z - 1).IsAir;
    }

    /// <summary>Строит луч из курсора в верфи или из мирового направления прицела в полёте.</summary>
    private void UpdateInteractionRay(InputState input, float viewportWidth, float viewportHeight)
    {
        if (Mode == ClientGameMode.Gameplay)
        {
            // Выстрел и визуальный прицел используют одну и ту же мировую точку прицеливания.
            _interactionRayOrigin = Camera.Position;
            _interactionRayDirection = _shipAimController.TargetDirection;
            return;
        }

        var cursor = input.GetCursorPosition(viewportWidth, viewportHeight);
        if (!Camera.TryCreateScreenRay(
            cursor.Item1, cursor.Item2, viewportWidth, viewportHeight,
            out _interactionRayOrigin, out _interactionRayDirection))
        {
            _interactionRayOrigin = Camera.Position;
            _interactionRayDirection = Camera.Forward;
        }
    }

    /// <summary>Ищет ближайший к указателю блок среди активных структур.</summary>
    private void FindTarget()
    {
        _targetStructure = null;
        _target = default;
        _spatialTargetStructure = null;
        _spatialTarget = default;

        foreach (var structure in _structures)
        {
            if (Mode == ClientGameMode.Builder && structure != Ship)
                continue;

            // В верфи все блоки выбираются через единую точную spatial-геометрию.
            // Legacy grid raycast остаётся только для игровых систем старых сохранений.
            if (Mode != ClientGameMode.Builder
                && structure.Raycast(_interactionRayOrigin, _interactionRayDirection, Reach, out var hit)
                && (_targetStructure is null || hit.Distance < _target.Distance))
            {
                _targetStructure = structure;
                _target = hit;
            }

            if (structure.RaycastSpatial(
                    _interactionRayOrigin,
                    _interactionRayDirection,
                    Reach,
                    out var spatialHit,
                    includeLegacy: Mode == ClientGameMode.Builder)
                && (_spatialTargetStructure is null || spatialHit.Distance < _spatialTarget.Distance))
            {
                _spatialTargetStructure = structure;
                _spatialTarget = spatialHit;
            }
        }
    }

    private bool IsSpatialTargetActive =>
        _spatialTargetStructure is not null
        && (Mode == ClientGameMode.Builder || _targetStructure is null
            || _spatialTarget.Distance < _target.Distance);

    /// <summary>
    /// Выделяет все небазовые блоки корабля, совпадающие с текущим выбранным прототипом или convex-формой.
    /// При превышении лимита прежнее выделение остаётся нетронутым.
    /// </summary>
    public bool SelectMatchingBlocks(BlockSelectionFilterKind filter, bool additive = false)
    {
        if (Mode != ClientGameMode.Builder || !Enum.IsDefined(filter))
            return false;

        var nextLegacy = additive
            ? new HashSet<(int X, int Y, int Z)>(_selectedBlocks)
            : new HashSet<(int X, int Y, int Z)>();
        var nextSpatial = additive
            ? new HashSet<long>(_selectedSpatialBlocks)
            : new HashSet<long>();

        foreach (SpatialBlock candidate in Ship.EnumerateSpatialBlocks())
        {
            BlockDefinition? definition = _registry.Find(candidate.Block.Id);
            if (definition is null || definition.IsCore)
                continue;

            BlockShapeKind effectiveShape = candidate.ShapeOverride ?? definition.Shape;
            if (!BlockSelectionFilter.Matches(
                definition.PrototypeId,
                effectiveShape,
                SelectedBlock.PrototypeId,
                SelectedBlock.Shape,
                filter))
                continue;

            if (Ship.TryGetLegacyCell(candidate.InstanceId, out var legacyCell))
                nextLegacy.Add(legacyCell);
            else if (!Ship.IsLegacySpatialBlock(candidate.InstanceId))
                nextSpatial.Add(candidate.InstanceId);

            if (nextLegacy.Count + nextSpatial.Count > BlockStructure.MaximumBatchPlacementCount)
            {
                Console.WriteLine("Фильтр не применён: выделение ограничено 256 блоками; прежнее выделение сохранено.");
                return false;
            }
        }

        if (nextLegacy.Count + nextSpatial.Count == 0)
        {
            if (!additive)
                ClearSelection();
            Console.WriteLine("По текущему фильтру блоки не найдены.");
            return false;
        }

        _selectedBlocks.Clear();
        _selectedBlocks.UnionWith(nextLegacy);
        _selectedSpatialBlocks.Clear();
        _selectedSpatialBlocks.UnionWith(nextSpatial);

        if (_selectedBlocks.Count > 0 && !_selectedBlocks.Contains(_selectionAnchor))
            _selectionAnchor = _selectedBlocks.OrderBy(cell => cell.X)
                .ThenBy(cell => cell.Y).ThenBy(cell => cell.Z).First();
        else if (_selectedBlocks.Count == 0)
            _selectionAnchor = default;

        if (_selectedSpatialBlocks.Count > 0 && !_selectedSpatialBlocks.Contains(_spatialSelectionAnchor))
            _spatialSelectionAnchor = _selectedSpatialBlocks.Min();
        else if (_selectedSpatialBlocks.Count == 0)
            _spatialSelectionAnchor = 0;

        Console.WriteLine(
            $"Фильтр {filter}: выделено блоков {SelectedBlockCount} "
            + $"(legacy: {_selectedBlocks.Count}, spatial: {_selectedSpatialBlocks.Count}).");
        return true;
    }

    /// <summary>Назначает выбранным оружейным модулям индивидуальную группу 1–9.</summary>
    public void AssignSelectedWeaponGroup(int group)
    {
        if (Mode != ClientGameMode.Builder || group is < 1 or > 9)
            return;

        if (_pendingWeaponGroupAssignments.Count > 0)
        {
            _weaponGroupAssignmentStatus = "Дождитесь подтверждения предыдущего изменения группы.";
            return;
        }

        (BlockCell[] legacyCells, long[] spatialInstanceIds) = GetSelectedWeaponModuleSelection();
        int moduleCount = legacyCells.Length + spatialInstanceIds.Length;
        if (moduleCount == 0)
        {
            _weaponGroupAssignmentStatus = "В выделении нет подключённых оружейных модулей.";
            return;
        }

        if (_networkClient is not null)
        {
            if (!_networkClient.SendSetWeaponGroup(
                    legacyCells, spatialInstanceIds, group, out long requestId))
            {
                _weaponGroupAssignmentStatus = "Не удалось отправить команду назначения группы.";
                return;
            }

            _pendingWeaponGroupAssignments.Add(requestId, (legacyCells, spatialInstanceIds, group));
            _weaponGroupAssignmentStatus = $"Ожидается подтверждение сервера: группа {group}...";
            return;
        }

        long[] localInstanceIds = ResolveLocalWeaponInstanceIds(legacyCells, spatialInstanceIds);
        bool accepted = Ship.TryExecuteBuilderEdit(() =>
        {
            foreach (long instanceId in localInstanceIds)
                if (!Ship.SetSpatialBlockParameter(
                        instanceId,
                        ShipStructureComponent.ShipWeaponGroupParameterName,
                        ParameterValue.Number(group)))
                    return false;
            return true;
        });

        _weaponGroupAssignmentStatus = accepted
            ? $"Группа {group} назначена для {moduleCount} модулей."
            : "Не удалось назначить группу выбранным модулям.";
    }

    private (BlockCell[] LegacyCells, long[] SpatialInstanceIds) GetSelectedWeaponModuleSelection()
    {
        BlockCell[] legacyCells = _selectedBlocks
            .Where(cell =>
                Ship.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock block)
                && Ship.IsSpatialBlockConnected(block.InstanceId)
                && _registry.Find(block.Block.Id)?.Weapon is not null)
            .Select(cell => new BlockCell(cell.X, cell.Y, cell.Z))
            .OrderBy(cell => cell.Z)
            .ThenBy(cell => cell.Y)
            .ThenBy(cell => cell.X)
            .ToArray();

        long[] spatialInstanceIds = _selectedSpatialBlocks
            .Where(instanceId => !Ship.IsLegacySpatialBlock(instanceId))
            .Where(Ship.IsSpatialBlockConnected)
            .Where(instanceId =>
                Ship.TryGetSpatialBlock(instanceId, out SpatialBlock block)
                && _registry.Find(block.Block.Id)?.Weapon is not null)
            .Order()
            .ToArray();

        return (legacyCells, spatialInstanceIds);
    }

    private long[] GetSelectedWeaponInstanceIds()
    {
        (BlockCell[] legacyCells, long[] spatialInstanceIds) = GetSelectedWeaponModuleSelection();
        return ResolveLocalWeaponInstanceIds(legacyCells, spatialInstanceIds);
    }

    private long[] ResolveLocalWeaponInstanceIds(
        IReadOnlyList<BlockCell> legacyCells,
        IReadOnlyList<long> spatialInstanceIds)
    {
        var result = new HashSet<long>(spatialInstanceIds);
        foreach (BlockCell cell in legacyCells)
            if (Ship.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock legacyBlock))
                result.Add(legacyBlock.InstanceId);
        return result.Order().ToArray();
    }

    private string BuildSelectedWeaponGroupsSummary()
    {
        long[] instanceIds = GetSelectedWeaponInstanceIds();
        if (instanceIds.Length == 0)
            return "—";

        var counts = new SortedDictionary<int, int>();
        foreach (long instanceId in instanceIds)
        {
            int group = 1;
            if (Ship.TryGetSpatialBlock(instanceId, out SpatialBlock block)
                && _registry.Find(block.Block.Id)?.Weapon is { } profile)
            {
                group = profile.Group;
                if (Ship.TryGetSpatialBlockParameter(
                        instanceId,
                        ShipStructureComponent.ShipWeaponGroupParameterName,
                        out ParameterValue groupOverride)
                    && groupOverride.Type == ParameterType.Number)
                {
                    double configuredGroup = groupOverride.AsNumber();
                    if (double.IsFinite(configuredGroup)
                        && configuredGroup >= 1d
                        && configuredGroup <= 9d
                        && configuredGroup == Math.Truncate(configuredGroup))
                    {
                        group = (int)configuredGroup;
                    }
                }
            }

            counts[group] = counts.GetValueOrDefault(group) + 1;
        }

        return string.Join("  ", counts.Select(pair => $"G{pair.Key} × {pair.Value}"));
    }

    /// <summary>Заменяет тип всего текущего выделения на выбранный в каталоге блок.</summary>
    public bool ReplaceSelectedBlockTypes()
    {
        if (Mode != ClientGameMode.Builder)
        {
            Console.WriteLine("Массовая замена доступна только в личной верфи.");
            return false;
        }

        if (!SelectedBlock.Buildable || SelectedBlock.IsCore)
        {
            Console.WriteLine("Выбранный тип нельзя использовать для массовой замены.");
            return false;
        }

        var legacyCells = _selectedBlocks
            .OrderBy(cell => cell.Z)
            .ThenBy(cell => cell.Y)
            .ThenBy(cell => cell.X)
            .ToArray();
        long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
        int selectedCount = legacyCells.Length + spatialIds.Length;
        if (selectedCount is < 1 or > BlockStructure.MaximumBatchPlacementCount)
        {
            Console.WriteLine("Выбери от 1 до 256 блоков перед массовой заменой.");
            return false;
        }

        if (_networkClient is not null)
        {
            if (!_networkClient.SendReplaceBlockTypes(
                legacyCells, spatialIds, SelectedBlock.Id, out long requestId))
            {
                Console.WriteLine("Не удалось отправить запрос замены выбранных блоков.");
                return false;
            }

            _pendingBlockReplacements.Add(requestId);
            Console.WriteLine(
                $"Отправлена замена {selectedCount} блок(ов) на «{SelectedBlock.Name}»; ожидается подтверждение сервера.");
            return true;
        }

        if (!Ship.TryReplaceBlockTypes(legacyCells, spatialIds, SelectedBlock.Id, out string message))
        {
            Console.WriteLine(message);
            return false;
        }

        ClearSelection();
        PrintStats();
        Console.WriteLine(message);
        return true;
    }

    /// <summary>Отражает текущее смешанное выделение относительно выбранной ship-local плоскости.</summary>
    public bool MirrorSelectedBlocks()
    {
        if (Mode != ClientGameMode.Builder)
        {
            Console.WriteLine("Зеркалирование доступно только в личной верфи.");
            return false;
        }

        var legacyCells = _selectedBlocks
            .OrderBy(cell => cell.Z)
            .ThenBy(cell => cell.Y)
            .ThenBy(cell => cell.X)
            .ToArray();
        long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
        int selectedCount = legacyCells.Length + spatialIds.Length;
        if (selectedCount is < 1 or > BlockStructure.MaximumBatchPlacementCount)
        {
            Console.WriteLine("Выбери от 1 до 256 блоков перед зеркалированием.");
            return false;
        }

        if (_networkClient is not null)
        {
            if (!_networkClient.SendMirrorBlocks(
                legacyCells,
                spatialIds,
                _spatialMirrorPlaneNormal,
                _spatialMirrorPlaneCoordinate,
                out long requestId))
            {
                Console.WriteLine("Не удалось отправить запрос зеркалирования выбранной группы.");
                return false;
            }

            _pendingBlockMirrors.Add(requestId);
            Console.WriteLine(
                $"Отправлено зеркалирование {selectedCount} блок(ов): n = "
                + $"({_spatialMirrorPlaneNormal.X:0.###}, {_spatialMirrorPlaneNormal.Y:0.###}, "
                + $"{_spatialMirrorPlaneNormal.Z:0.###}), offset = {_spatialMirrorPlaneCoordinate:0.###} м; "
                + "ожидается подтверждение сервера.");
            return true;
        }

        if (!Ship.TryMirrorBlocks(
            legacyCells,
            spatialIds,
            _spatialMirrorPlaneNormal,
            _spatialMirrorPlaneCoordinate,
            out string message))
        {
            Console.WriteLine(message);
            return false;
        }

        ClearSelection();
        PrintStats();
        Console.WriteLine(message);
        return true;
    }

    private void SelectTarget(bool selectConnectedGroup, bool addToSelection)
    {
        if (!addToSelection)
        {
            _selectedBlocks.Clear();
            _selectedSpatialBlocks.Clear();
        }

        if (IsSpatialTargetActive)
        {
            if (_spatialTargetStructure != Ship)
                return;

            long anchorId = _spatialTarget.Block.InstanceId;
            if (!Ship.TryGetSpatialBlock(anchorId, out SpatialBlock anchorBlock))
                return;

            bool anchorIsLegacy = Ship.TryGetLegacyCell(anchorId, out var legacyAnchor);
            if (!selectConnectedGroup)
            {
                if (anchorIsLegacy)
                {
                    if (addToSelection && _selectedBlocks.Remove(legacyAnchor))
                    {
                        Console.WriteLine($"Блок снят с выделения. Осталось: {SelectedBlockCount}.");
                        return;
                    }

                    if (SelectedBlockCount >= BlockStructure.MaximumBatchPlacementCount
                        && !_selectedBlocks.Contains(legacyAnchor))
                    {
                        Console.WriteLine("Выделение ограничено 256 блоками.");
                        return;
                    }

                    _selectedBlocks.Add(legacyAnchor);
                    _selectionAnchor = legacyAnchor;
                }
                else
                {
                    if (addToSelection && _selectedSpatialBlocks.Remove(anchorId))
                    {
                        Console.WriteLine($"Блок снят с выделения. Осталось: {SelectedBlockCount}.");
                        return;
                    }

                    if (SelectedBlockCount >= BlockStructure.MaximumBatchPlacementCount
                        && !_selectedSpatialBlocks.Contains(anchorId))
                    {
                        Console.WriteLine("Выделение ограничено 256 блоками.");
                        return;
                    }

                    _selectedSpatialBlocks.Add(anchorId);
                    _spatialSelectionAnchor = anchorId;
                }

                if (RegistryCanResize(anchorBlock.Block.Id))
                    _spatialPlacementDimensions = anchorBlock.Geometry.Dimensions.Value;
                Console.WriteLine($"Выделено блоков: {SelectedBlockCount}.");
                return;
            }

            IReadOnlyList<long> spatialGroup = Ship.GetSpatialConnectedGroup(anchorId);
            if (spatialGroup.Count == 0)
                return;

            var legacyGroup = new HashSet<(int X, int Y, int Z)>();
            var freeformGroup = new HashSet<long>();
            foreach (long id in spatialGroup)
            {
                if (Ship.TryGetLegacyCell(id, out var legacyCell))
                    legacyGroup.Add(legacyCell);
                else
                    freeformGroup.Add(id);
            }

            int groupCount = legacyGroup.Count + freeformGroup.Count;
            int spatialSelectionResultingCount = addToSelection
                ? _selectedBlocks.Union(legacyGroup).Count()
                    + _selectedSpatialBlocks.Union(freeformGroup).Count()
                : groupCount;
            if (groupCount == 0
                || groupCount > BlockStructure.MaximumBatchPlacementCount
                || spatialSelectionResultingCount > BlockStructure.MaximumBatchPlacementCount)
            {
                Console.WriteLine("Выделение ограничено 256 блоками; прежнее выделение сохранено.");
                return;
            }

            bool wholeGroupSelected = legacyGroup.All(_selectedBlocks.Contains)
                && freeformGroup.All(_selectedSpatialBlocks.Contains);
            if (addToSelection && wholeGroupSelected)
            {
                _selectedBlocks.ExceptWith(legacyGroup);
                _selectedSpatialBlocks.ExceptWith(freeformGroup);
                if (legacyGroup.Contains(_selectionAnchor))
                    _selectionAnchor = _selectedBlocks.Count > 0 ? _selectedBlocks.Min() : default;
                if (freeformGroup.Contains(_spatialSelectionAnchor))
                    _spatialSelectionAnchor = _selectedSpatialBlocks.Count > 0 ? _selectedSpatialBlocks.Min() : 0;
            }
            else
            {
                _selectedBlocks.UnionWith(legacyGroup);
                _selectedSpatialBlocks.UnionWith(freeformGroup);
                if (legacyGroup.Contains(legacyAnchor))
                    _selectionAnchor = legacyAnchor;
                if (freeformGroup.Contains(anchorId))
                    _spatialSelectionAnchor = anchorId;
            }

            Console.WriteLine($"Выделено блоков: {SelectedBlockCount}.");
            return;
        }

        if (_targetStructure != Ship || Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir)
        {
            if (!addToSelection)
                Console.WriteLine("Выделение снято.");
            return;
        }

        var anchor = (_target.X, _target.Y, _target.Z);
        _selectionAnchor = anchor;
        ushort blockId = _target.Block.Id;

        if (!selectConnectedGroup)
        {
            if (addToSelection && _selectedBlocks.Remove(anchor))
            {
                Console.WriteLine($"Блок снят с выделения. Осталось: {_selectedBlocks.Count}.");
                return;
            }

            if (SelectedBlockCount >= BlockStructure.MaximumBatchPlacementCount
                && !_selectedBlocks.Contains(anchor))
            {
                Console.WriteLine("Выделение ограничено 256 блоками.");
                return;
            }

            _selectedBlocks.Add(anchor);
            Console.WriteLine($"Выделено блоков: {_selectedBlocks.Count}.");
            return;
        }

        // Сначала собираем группу отдельно: если лимит превышен, старое выделение
        // не повреждается и не остаётся частично добавленным.
        var group = new HashSet<(int X, int Y, int Z)> { anchor };
        var pending = new Queue<(int X, int Y, int Z)>();
        pending.Enqueue(anchor);

        while (pending.Count > 0 && group.Count <= BlockStructure.MaximumBatchPlacementCount)
        {
            var current = pending.Dequeue();
            foreach (var next in NeighborsOf(current))
            {
                if (!Ship.Grid.IsInside(next.X, next.Y, next.Z)
                    || Ship.Grid.GetBlock(next.X, next.Y, next.Z).Id != blockId
                    || !group.Add(next))
                    continue;

                pending.Enqueue(next);
            }
        }

        int resultingCount = addToSelection
            ? _selectedSpatialBlocks.Count + _selectedBlocks.Union(group).Count()
            : group.Count;
        if (group.Count > BlockStructure.MaximumBatchPlacementCount
            || resultingCount > BlockStructure.MaximumBatchPlacementCount)
        {
            Console.WriteLine("Выделение ограничено 256 блоками; прежнее выделение сохранено.");
            return;
        }

        if (addToSelection && group.All(_selectedBlocks.Contains))
        {
            _selectedBlocks.ExceptWith(group);
        }
        else
        {
            _selectedBlocks.UnionWith(group);
        }

        Console.WriteLine($"Выделено блоков: {_selectedBlocks.Count}.");
    }

    private static IEnumerable<(int X, int Y, int Z)> NeighborsOf((int X, int Y, int Z) cell)
    {
        yield return (cell.X + 1, cell.Y, cell.Z);
        yield return (cell.X - 1, cell.Y, cell.Z);
        yield return (cell.X, cell.Y + 1, cell.Z);
        yield return (cell.X, cell.Y - 1, cell.Z);
        yield return (cell.X, cell.Y, cell.Z + 1);
        yield return (cell.X, cell.Y, cell.Z - 1);
    }

    private void CopySelection()
    {
        if (_selectedBlocks.Count > 0 && _selectedSpatialBlocks.Count > 0)
        {
            if (!TryGetLegacySelectionAnchor(out var mixedAnchorCell, out SpatialBlock mixedAnchor)
                || _selectedBlocks.Count + _selectedSpatialBlocks.Count > BlockStructure.MaximumBatchPlacementCount)
            {
                Console.WriteLine("Не удалось определить общий якорь смешанной группы.");
                return;
            }

            ClipboardBlock[] legacyClipboard = _selectedBlocks
                .Where(cell => cell != Ship.Core)
                .Select(cell =>
                {
                    Block block = Ship.Grid.GetBlock(cell.X, cell.Y, cell.Z);
                    return new ClipboardBlock(
                        cell.X - mixedAnchorCell.X,
                        cell.Y - mixedAnchorCell.Y,
                        cell.Z - mixedAnchorCell.Z,
                        block.Id);
                })
                .Where(block => block.BlockId != 0)
                .ToArray();

            var spatialClipboard = new List<SpatialClipboardBlock>(_selectedSpatialBlocks.Count);
            foreach (long instanceId in _selectedSpatialBlocks.Order())
            {
                if (!Ship.TryGetSpatialBlock(instanceId, out SpatialBlock block))
                {
                    Console.WriteLine("Смешанный буфер поддерживает только свободные OBB-блоки с разрешённым размером.");
                    return;
                }

                spatialClipboard.Add(new SpatialClipboardBlock(
                    block.Block.Id,
                    block.Geometry.Center - mixedAnchor.Geometry.Center,
                    block.Geometry.Dimensions,
                    block.Geometry.Orientation,
                    block.ShapeOverride));
            }

            if (legacyClipboard.Length == 0 || spatialClipboard.Count == 0)
            {
                Console.WriteLine("Смешанный буфер пуст: ядро копировать нельзя.");
                return;
            }

            _clipboard = legacyClipboard;
            _spatialClipboard = spatialClipboard.ToArray();
            _selectionAnchor = mixedAnchorCell;
            Console.WriteLine(
                $"Скопирована смешанная группа: {_clipboard.Length} legacy + {_spatialClipboard.Length} OBB блок(ов).");
            return;
        }

        if (_selectedSpatialBlocks.Count > 0)
        {
            if (_selectedBlocks.Count > 0)
            {
                Console.WriteLine("Копируй legacy- и свободные OBB-блоки отдельно.");
                return;
            }

            long rootId = _selectedSpatialBlocks.Contains(_spatialSelectionAnchor)
                ? _spatialSelectionAnchor
                : _selectedSpatialBlocks.Min();
            if (!Ship.TryGetSpatialBlock(rootId, out SpatialBlock root))
            {
                Console.WriteLine("Не удалось определить опорный OBB-блок для копирования.");
                return;
            }

            Quaternion inverseRoot = Quaternion.Inverse(root.Geometry.Orientation);
            var orderedIds = _selectedSpatialBlocks.Where(id => id != rootId).Order().Prepend(rootId);
            var copied = new List<SpatialClipboardBlock>(_selectedSpatialBlocks.Count);
            foreach (long instanceId in orderedIds)
            {
                if (!Ship.TryGetSpatialBlock(instanceId, out SpatialBlock block))
                {
                    Console.WriteLine("Буфер OBB поддерживает только выбранные свободные блоки с произвольной геометрией.");
                    return;
                }

                copied.Add(new SpatialClipboardBlock(
                    block.Block.Id,
                    Vector3.Transform(block.Geometry.Center - root.Geometry.Center, inverseRoot),
                    block.Geometry.Dimensions,
                    Quaternion.Normalize(inverseRoot * block.Geometry.Orientation),
                    block.ShapeOverride));
            }

            _clipboard = null;
            _spatialClipboard = copied.ToArray();
            Console.WriteLine($"Скопировано свободных OBB-блоков: {_spatialClipboard.Length}. Наведи курсор на грань и нажми Ctrl+V.");
            return;
        }

        if (_selectedBlocks.Count == 0)
        {
            Console.WriteLine("Сначала выдели блок или группу средней кнопкой мыши.");
            return;
        }

        _spatialClipboard = null;
        _clipboard = _selectedBlocks
            .Where(cell => cell != Ship.Core)
            .Select(cell =>
            {
                var block = Ship.Grid.GetBlock(cell.X, cell.Y, cell.Z);
                return new ClipboardBlock(
                    cell.X - _selectionAnchor.X,
                    cell.Y - _selectionAnchor.Y,
                    cell.Z - _selectionAnchor.Z,
                    block.Id);
            })
            .Where(block => block.BlockId != 0)
            .ToArray();

        Console.WriteLine(_clipboard.Length == 0
            ? "В буфере нет копируемых блоков (ядро корабля копировать нельзя)."
            : $"Скопировано блоков: {_clipboard.Length}. Наведи прицел на грань и нажми Ctrl+V.");
    }

    private void UpdateGhostPreview(bool uiWantsMouse)
    {
        _ghostPreview.Clear();
        _spatialGhostPreview = null;
        _spatialGhostPreviews.Clear();
        _ghostPreviewValid = false;
        if (Mode != ClientGameMode.Builder || uiWantsMouse)
            return;

        if (ActiveTool == ShipBuilderTool.Paste
            && _clipboard is { Length: > 0 }
            && _spatialClipboard is { Length: > 0 })
        {
            if (!TryCreateMixedClipboardPlacements(
                out BlockEdit[] mixedEdits,
                out SpatialBlockPlacement[] mixedPlacements))
                return;

            foreach (BlockEdit edit in mixedEdits)
                _ghostPreview.Add((edit.X, edit.Y, edit.Z, edit.BlockId));
            _spatialGhostPreviews.AddRange(mixedPlacements);
            var legacyPlacements = mixedEdits
                .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
                .ToArray();
            _ghostPreviewValid = Ship.CanPlaceMixedBlocks(legacyPlacements, mixedPlacements);
            return;
        }

        if (ActiveTool == ShipBuilderTool.Paste && _spatialClipboard is { Length: > 0 })
        {
            if (!TryCreateSpatialClipboardPlacements(out SpatialBlockPlacement[] placements))
                return;

            _spatialGhostPreviews.AddRange(placements);
            _ghostPreviewValid = Ship.CanPlaceSpatialBlocks(placements);
            return;
        }

        if (ActiveTool == ShipBuilderTool.Place)
        {
            if (!TryCreateSpatialPlacements(_spatialPlacementBuffer))
                return;

            _spatialGhostPreview = _spatialPlacementBuffer[0];
            if (_spatialPlacementBuffer.Count > 1)
                _spatialGhostPreviews.Add(_spatialPlacementBuffer[1]);
            _ghostPreviewValid = Ship.CanPlaceSpatialBlocks(_spatialPlacementBuffer);
            return;
        }

        if (_selectedBlocks.Count > 0 && _selectedSpatialBlocks.Count > 0)
        {
            var legacySources = _selectedBlocks.OrderBy(block => block.Z)
                .ThenBy(block => block.Y)
                .ThenBy(block => block.X)
                .ToArray();
            long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
            bool rotateMode = ActiveTool == ShipBuilderTool.Rotate
                || ActiveTool == ShipBuilderTool.Transform && _transformRotateMode;
            bool moveMode = ActiveTool == ShipBuilderTool.Move
                || ActiveTool == ShipBuilderTool.Transform && !_transformRotateMode;
            if (!rotateMode && !moveMode)
                return;

            if (rotateMode)
            {
                if (!TryGetLegacySelectionAnchor(out var pivotCell, out _))
                    return;

                int quarterTurns = _legacyRotationGizmoDragging
                    ? _legacyRotationGizmoQuarterTurns
                    : 1;
                if (quarterTurns == 0)
                    return;

                Vector3 pivot = Ship.CellToLocal(pivotCell.X, pivotCell.Y, pivotCell.Z);
                BlockRotationAxis previewAxis = _legacyRotationGizmoDragging
                    ? _legacyRotationGizmoAxis
                    : _rotationAxis;
                Vector3 axis = GetRotationAxisVector(previewAxis);
                Quaternion rotation = Quaternion.CreateFromAxisAngle(axis, quarterTurns * (MathF.PI / 2f));
                foreach (var source in legacySources)
                {
                    if (!BlockStructure.TryGetRotatedCell(source, pivotCell, previewAxis, quarterTurns, out var destination))
                        return;
                    Block block = Ship.Grid.GetBlock(source.X, source.Y, source.Z);
                    if (!block.IsAir)
                        _ghostPreview.Add((destination.X, destination.Y, destination.Z, block.Id));
                }

                foreach (long id in spatialIds)
                {
                    if (!Ship.TryGetSpatialBlock(id, out SpatialBlock block))
                        return;
                    var geometry = new BlockInstanceGeometry(
                        pivot + Vector3.Transform(block.Geometry.Center - pivot, rotation),
                        block.Geometry.Dimensions,
                        Quaternion.Normalize(rotation * block.Geometry.Orientation));
                    _spatialGhostPreviews.Add(new SpatialBlockPlacement(block.Block.Id, geometry, block.ShapeOverride));
                }

                _ghostPreviewValid = Ship.CanRotateMixedBlocks(
                    legacySources, spatialIds, pivotCell, previewAxis, quarterTurns);
                return;
            }

            Vector3 offset;
            if (_legacyMoveGizmoDragging)
            {
                offset = _legacyMoveGizmoOffset;
            }
            else if (TryGetLegacySelectionAnchor(out var anchorCell, out _)
                && _targetStructure == Ship && !IsSpatialTargetActive
                && Ship.Grid.IsInside(_target.X, _target.Y, _target.Z)
                && !Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir)
            {
                offset = new Vector3(
                    _target.X + (int)_target.Normal.X - anchorCell.X,
                    _target.Y + (int)_target.Normal.Y - anchorCell.Y,
                    _target.Z + (int)_target.Normal.Z - anchorCell.Z);
            }
            else
            {
                return;
            }

            offset = new Vector3(
                MathF.Round(offset.X),
                MathF.Round(offset.Y),
                MathF.Round(offset.Z));
            if (offset.LengthSquared() < 1e-8f)
                return;

            foreach (var source in legacySources)
            {
                Block block = Ship.Grid.GetBlock(source.X, source.Y, source.Z);
                if (!block.IsAir)
                    _ghostPreview.Add((
                        source.X + (int)offset.X,
                        source.Y + (int)offset.Y,
                        source.Z + (int)offset.Z,
                        block.Id));
            }

            foreach (long id in spatialIds)
            {
                if (!Ship.TryGetSpatialBlock(id, out SpatialBlock block))
                    return;
                var geometry = new BlockInstanceGeometry(
                    block.Geometry.Center + offset,
                    block.Geometry.Dimensions,
                    block.Geometry.Orientation);
                _spatialGhostPreviews.Add(new SpatialBlockPlacement(block.Block.Id, geometry, block.ShapeOverride));
            }

            _ghostPreviewValid = Ship.CanMoveMixedBlocks(legacySources, spatialIds, offset);
            return;
        }

        if ((ActiveTool == ShipBuilderTool.Rotate
                || ActiveTool == ShipBuilderTool.Transform && _transformRotateMode)
            && _selectedSpatialBlocks.Count > 0)
        {
            if (!TryGetSpatialSelectionAnchor(out SpatialBlock spatialRotateAnchor))
                return;

            Vector3 axis = GetRotationAxisVector(_rotationAxis);
            Quaternion rotation = Quaternion.CreateFromAxisAngle(axis, MathF.PI / 2f);
            Vector3 pivot = spatialRotateAnchor.Geometry.Center;
            var previews = new List<SpatialBlockPlacement>(_selectedSpatialBlocks.Count);
            foreach (long id in _selectedSpatialBlocks)
            {
                if (!Ship.TryGetSpatialBlock(id, out SpatialBlock block))
                    return;

                var geometry = new BlockInstanceGeometry(
                    pivot + Vector3.Transform(block.Geometry.Center - pivot, rotation),
                    block.Geometry.Dimensions,
                    Quaternion.Normalize(rotation * block.Geometry.Orientation));
                previews.Add(new SpatialBlockPlacement(block.Block.Id, geometry, block.ShapeOverride));
            }

            _spatialGhostPreviews.AddRange(previews);
            _ghostPreviewValid = Ship.CanRotateSpatialBlocks(
                _selectedSpatialBlocks.Order().ToArray(), pivot, _rotationAxis, 1);
            return;
        }

        if (_transformScaleMode && _spatialScaleGizmoDragging
            && TryGetSingleSelectedSpatialBlock(out SpatialBlock scaleAnchor))
        {
            Vector3 dimensions = scaleAnchor.Geometry.Dimensions.Value;
            switch (_spatialScaleGizmoFace)
            {
                case SpatialBlockFace.NegativeX:
                case SpatialBlockFace.PositiveX:
                    dimensions.X += _spatialScaleGizmoDelta;
                    break;
                case SpatialBlockFace.NegativeY:
                case SpatialBlockFace.PositiveY:
                    dimensions.Y += _spatialScaleGizmoDelta;
                    break;
                case SpatialBlockFace.NegativeZ:
                case SpatialBlockFace.PositiveZ:
                    dimensions.Z += _spatialScaleGizmoDelta;
                    break;
            }

            if (BlockDimensions.TryCreate(dimensions, out BlockDimensions resizedDimensions)
                && Ship.TryCreateSpatialResizeGeometry(
                    scaleAnchor.InstanceId, resizedDimensions, _spatialScaleGizmoFace,
                    out BlockInstanceGeometry resizedGeometry))
            {
                _spatialGhostPreviews.Add(new SpatialBlockPlacement(
                    scaleAnchor.Block.Id, resizedGeometry, scaleAnchor.ShapeOverride));
                _ghostPreviewValid = Ship.CanSetSpatialGeometry(scaleAnchor.InstanceId, resizedGeometry);
            }
            return;
        }

        if ((ActiveTool == ShipBuilderTool.Move
                || ActiveTool == ShipBuilderTool.Transform && !_transformRotateMode && !_transformScaleMode)
            && _selectedSpatialBlocks.Count > 0)
        {
            if (!TryGetSpatialSelectionAnchor(out SpatialBlock spatialMoveAnchor))
                return;

            Vector3 offset;
            if (_spatialMoveGizmoDragging)
            {
                offset = _spatialMoveGizmoOffset;
                if (offset.LengthSquared() < 1e-10f)
                    return;
            }
            else if (!TryGetSpatialMoveOffset(spatialMoveAnchor, out offset))
            {
                return;
            }

            var previews = new List<SpatialBlockPlacement>(_selectedSpatialBlocks.Count);
            foreach (long id in _selectedSpatialBlocks)
            {
                if (!Ship.TryGetSpatialBlock(id, out SpatialBlock block))
                    return;
                previews.Add(new SpatialBlockPlacement(
                    block.Block.Id,
                    new BlockInstanceGeometry(
                        block.Geometry.Center + offset,
                        block.Geometry.Dimensions,
                        block.Geometry.Orientation),
                    block.ShapeOverride));
            }

            _spatialGhostPreviews.AddRange(previews);
            _ghostPreviewValid = Ship.CanMoveSpatialBlocks(_selectedSpatialBlocks.Order().ToArray(), offset);
            return;
        }

        if (ActiveTool == ShipBuilderTool.Rotate
            || ActiveTool == ShipBuilderTool.Transform && _transformRotateMode && !_transformScaleMode)
        {
            if (_selectedBlocks.Count == 0)
                return;

            var pivot = _selectedBlocks.Contains(_selectionAnchor) ? _selectionAnchor : _selectedBlocks
                .OrderBy(block => block.Z).ThenBy(block => block.Y).ThenBy(block => block.X).First();
            var rotateSources = _selectedBlocks.ToArray();
            BlockRotationAxis previewAxis = _legacyRotationGizmoDragging ? _legacyRotationGizmoAxis : _rotationAxis;
            int previewTurns = _legacyRotationGizmoDragging ? _legacyRotationGizmoQuarterTurns : 1;
            if (previewTurns == 0)
                return;
            _ghostPreviewValid = Ship.CanRotateBlocks(rotateSources, pivot, previewAxis, previewTurns);
            foreach (var source in rotateSources)
            {
                if (!BlockStructure.TryGetRotatedCell(source, pivot, previewAxis, previewTurns, out var destination))
                    continue;
                Block block = Ship.Grid.GetBlock(source.X, source.Y, source.Z);
                if (!block.IsAir)
                    _ghostPreview.Add((destination.X, destination.Y, destination.Z, block.Id));
            }
            return;
        }

        if (_legacyMoveGizmoDragging && _selectedBlocks.Count > 0)
        {
            int previewDeltaX = (int)MathF.Round(_legacyMoveGizmoOffset.X);
            int previewDeltaY = (int)MathF.Round(_legacyMoveGizmoOffset.Y);
            int previewDeltaZ = (int)MathF.Round(_legacyMoveGizmoOffset.Z);
            if (previewDeltaX == 0 && previewDeltaY == 0 && previewDeltaZ == 0)
                return;

            var previewSources = _selectedBlocks.ToArray();
            _ghostPreviewValid = Ship.CanMoveBlocks(
                previewSources, previewDeltaX, previewDeltaY, previewDeltaZ);
            foreach (var source in previewSources)
            {
                Block block = Ship.Grid.GetBlock(source.X, source.Y, source.Z);
                if (!block.IsAir)
                    _ghostPreview.Add((
                        source.X + previewDeltaX,
                        source.Y + previewDeltaY,
                        source.Z + previewDeltaZ,
                        block.Id));
            }
            return;
        }

        if (_targetStructure != Ship || IsSpatialTargetActive)
            return;

        int targetX = _target.X + (int)_target.Normal.X;
        int targetY = _target.Y + (int)_target.Normal.Y;
        int targetZ = _target.Z + (int)_target.Normal.Z;

        if (ActiveTool == ShipBuilderTool.Place)
        {
            _ghostPreviewValid = Ship.CanPlaceBlockAt(targetX, targetY, targetZ, SelectedBlock.Id);
            _ghostPreview.Add((targetX, targetY, targetZ, SelectedBlock.Id));
            return;
        }

        if (ActiveTool == ShipBuilderTool.Paste)
        {
            if (_clipboard is not { Length: > 0 })
                return;

            BlockEdit[] edits = BuildPasteEditsAt(targetX, targetY, targetZ);
            var placements = edits
                .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
                .ToArray();
            _ghostPreviewValid = Ship.CanPlaceBlocks(placements);
            foreach (var edit in edits)
                _ghostPreview.Add((edit.X, edit.Y, edit.Z, edit.BlockId));
            return;
        }

        if ((ActiveTool != ShipBuilderTool.Move
                && !(ActiveTool == ShipBuilderTool.Transform && !_transformRotateMode))
            || _selectedBlocks.Count == 0)
            return;

        var anchor = _selectedBlocks.Contains(_selectionAnchor) ? _selectionAnchor : _selectedBlocks.First();
        int deltaX = targetX - anchor.X;
        int deltaY = targetY - anchor.Y;
        int deltaZ = targetZ - anchor.Z;
        if (deltaX == 0 && deltaY == 0 && deltaZ == 0)
            return;

        var sources = _selectedBlocks.ToArray();
        _ghostPreviewValid = Ship.CanMoveBlocks(sources, deltaX, deltaY, deltaZ);
        foreach (var source in sources)
        {
            Block block = Ship.Grid.GetBlock(source.X, source.Y, source.Z);
            if (!block.IsAir)
                _ghostPreview.Add((source.X + deltaX, source.Y + deltaY, source.Z + deltaZ, block.Id));
        }
    }

    private void AddGhostPreview(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (_ghostPreview.Count == 0)
            return;

        Vector3 color = _ghostPreviewValid
            ? new Vector3(0.18f, 0.95f, 0.42f)
            : new Vector3(1f, 0.16f, 0.12f);
        Matrix4x4 structureMatrix = Ship.WorldMatrix;
        foreach (var ghost in _ghostPreview)
        {
            BlockDefinition? definition = _registry.Find(ghost.BlockId);
            if (definition is null)
                continue;
            Matrix4x4 model = Matrix4x4.CreateTranslation(Ship.CellToLocal(ghost.X, ghost.Y, ghost.Z))
                * structureMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(color, 0.34f),
                LightTint = new Vector4(LightDirection, 0.12f),
                NormalScale = Vector4.One,
                MeshId = ConvexBlockMeshBuilder.GetDrawMeshId(definition.Shape, ghost: true),
            });
        }
    }

    private void AddSpatialGhostPreview(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        Vector3 color = _ghostPreviewValid
            ? new Vector3(0.18f, 0.95f, 0.42f)
            : new Vector3(1f, 0.16f, 0.12f);

        void Add(SpatialBlockPlacement placement)
        {
            BlockDefinition? definition = _registry.Find(placement.BlockId);
            if (definition is null)
                return;
            BlockInstanceGeometry geometry = placement.Geometry;
            Matrix4x4 model = Matrix4x4.CreateScale(geometry.Dimensions.Value)
                * Matrix4x4.CreateFromQuaternion(geometry.Orientation)
                * Matrix4x4.CreateTranslation(geometry.Center)
                * Ship.WorldMatrix;
            Vector3 blockLight = Vector3.Transform(
                LightDirection,
                Quaternion.Inverse(geometry.Orientation));
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(color, 0.34f),
                LightTint = new Vector4(blockLight, 0.12f),
                NormalScale = GetInverseScale(geometry.Dimensions.Value),
                MeshId = ConvexBlockMeshBuilder.GetDrawMeshId(
                    placement.ShapeOverride ?? definition.Shape, ghost: true),
            });
        }

        if (_spatialGhostPreview is SpatialBlockPlacement placement)
            Add(placement);
        foreach (SpatialBlockPlacement ghost in _spatialGhostPreviews)
            Add(ghost);
    }

    private void AddSpatialMoveGizmo(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (TryGetSpatialSelectionAnchor(out SpatialBlock anchor))
            AddMoveGizmoAtPivot(anchor.Geometry.Center, _spatialMoveGizmoDragging, _spatialMoveGizmoAxis, viewProjection, items);
    }

    private void AddLegacyMoveGizmo(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (TryGetLegacySelectionAnchor(out _, out SpatialBlock anchor))
            AddMoveGizmoAtPivot(anchor.Geometry.Center, _legacyMoveGizmoDragging, _legacyMoveGizmoAxis, viewProjection, items);
    }

    private void AddMoveGizmoAtPivot(
        Vector3 pivot,
        bool dragging,
        BlockRotationAxis draggingAxis,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        Matrix4x4 structureMatrix = Ship.WorldMatrix;
        float length = GetSpatialMoveGizmoLength(pivot, structureMatrix);
        float thickness = Math.Clamp(length * 0.035f, 0.045f, 0.18f);

        AddAxis(BlockRotationAxis.X, Vector3.UnitX, new Vector4(0.95f, 0.18f, 0.16f, 1f));
        AddAxis(BlockRotationAxis.Y, Vector3.UnitY, new Vector4(0.2f, 0.9f, 0.28f, 1f));
        AddAxis(BlockRotationAxis.Z, Vector3.UnitZ, new Vector4(0.2f, 0.48f, 1f, 1f));

        void AddAxis(BlockRotationAxis axis, Vector3 direction, Vector4 color)
        {
            if (dragging && draggingAxis == axis)
                color = Vector4.One;

            Vector3 barScale = axis switch
            {
                BlockRotationAxis.X => new Vector3(length, thickness, thickness),
                BlockRotationAxis.Y => new Vector3(thickness, length, thickness),
                _ => new Vector3(thickness, thickness, length)
            };
            Vector3 barCenter = pivot + direction * (length * 0.5f);
            Matrix4x4 barModel = Matrix4x4.CreateScale(barScale)
                * Matrix4x4.CreateTranslation(barCenter)
                * structureMatrix;
            items.Add(new DrawItem
            {
                Mvp = barModel * viewProjection,
                Color = color,
                LightTint = new Vector4(LightDirection, 1f),
            });

            float tipSize = thickness * 2.5f;
            Matrix4x4 tipModel = Matrix4x4.CreateScale(tipSize)
                * Matrix4x4.CreateTranslation(pivot + direction * length)
                * structureMatrix;
            items.Add(new DrawItem
            {
                Mvp = tipModel * viewProjection,
                Color = color,
                LightTint = new Vector4(LightDirection, 1f),
            });
        }
    }

    private void AddSpatialScaleGizmo(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (!TryGetSpatialSelectionAnchor(out SpatialBlock anchor))
            return;

        Matrix4x4 structureMatrix = Ship.WorldMatrix;
        float length = GetSpatialMoveGizmoLength(anchor.Geometry.Center, structureMatrix);
        float thickness = Math.Clamp(length * 0.035f, 0.045f, 0.18f);
        Vector3 halfSize = anchor.Geometry.Dimensions.Value * 0.5f;
        AddAxis(BlockRotationAxis.X, new Vector4(1f, 0.78f, 0.08f, 1f));
        AddAxis(BlockRotationAxis.Y, new Vector4(1f, 0.24f, 0.72f, 1f));
        AddAxis(BlockRotationAxis.Z, new Vector4(0.08f, 0.86f, 0.82f, 1f));

        void AddAxis(BlockRotationAxis axis, Vector4 baseColor)
        {
            for (int sign = -1; sign <= 1; sign += 2)
            {
                SpatialBlockFace face = ToSpatialBlockFace(axis, sign);
                Vector4 color = _spatialScaleGizmoDragging && _spatialScaleGizmoFace == face
                    ? Vector4.One
                    : baseColor;
                Vector3 localDirection = GetRotationAxisVector(axis) * sign;
                Vector3 direction = Vector3.Normalize(Vector3.Transform(
                    localDirection, anchor.Geometry.Orientation));
                Vector3 facePivot = anchor.Geometry.Center
                    + direction * GetAxisExtent(halfSize, axis);
                Quaternion axisRotation = RotationFromUnitX(direction);

                Matrix4x4 barModel = Matrix4x4.CreateScale(length, thickness, thickness)
                    * Matrix4x4.CreateFromQuaternion(axisRotation)
                    * Matrix4x4.CreateTranslation(facePivot + direction * (length * 0.5f))
                    * structureMatrix;
                items.Add(new DrawItem
                {
                    Mvp = barModel * viewProjection,
                    Color = color,
                    LightTint = new Vector4(LightDirection, 1f),
                });

                float tipSize = thickness * 2.7f;
                Matrix4x4 tipModel = Matrix4x4.CreateScale(tipSize)
                    * Matrix4x4.CreateTranslation(facePivot + direction * length)
                    * structureMatrix;
                items.Add(new DrawItem
                {
                    Mvp = tipModel * viewProjection,
                    Color = color,
                    LightTint = new Vector4(LightDirection, 1f),
                });
            }
        }
    }

    private static float GetAxisExtent(Vector3 value, BlockRotationAxis axis) => axis switch
    {
        BlockRotationAxis.X => value.X,
        BlockRotationAxis.Y => value.Y,
        BlockRotationAxis.Z => value.Z,
        _ => throw new ArgumentOutOfRangeException(nameof(axis))
    };

    private static SpatialBlockFace ToSpatialBlockFace(BlockRotationAxis axis, int sign) =>
        (axis, sign) switch
        {
            (BlockRotationAxis.X, -1) => SpatialBlockFace.NegativeX,
            (BlockRotationAxis.X, 1) => SpatialBlockFace.PositiveX,
            (BlockRotationAxis.Y, -1) => SpatialBlockFace.NegativeY,
            (BlockRotationAxis.Y, 1) => SpatialBlockFace.PositiveY,
            (BlockRotationAxis.Z, -1) => SpatialBlockFace.NegativeZ,
            (BlockRotationAxis.Z, 1) => SpatialBlockFace.PositiveZ,
            _ => throw new ArgumentOutOfRangeException(nameof(sign))
        };

    private static Quaternion RotationFromUnitX(Vector3 direction)
    {
        direction = Vector3.Normalize(direction);
        float dot = Vector3.Dot(Vector3.UnitX, direction);
        if (dot < -0.9999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        Vector3 cross = Vector3.Cross(Vector3.UnitX, direction);
        return Quaternion.Normalize(new Quaternion(cross, 1f + dot));
    }

    private void AddSpatialRotationGizmo(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (TryGetSpatialSelectionAnchor(out SpatialBlock anchor))
            AddRotationGizmoAtPivot(anchor.Geometry.Center, _spatialRotationGizmoDragging, _spatialRotationGizmoAxis, viewProjection, items);
    }

    private void AddLegacyRotationGizmo(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (TryGetLegacySelectionAnchor(out _, out SpatialBlock anchor))
            AddRotationGizmoAtPivot(anchor.Geometry.Center, _legacyRotationGizmoDragging, _legacyRotationGizmoAxis, viewProjection, items);
    }

    private void AddRotationGizmoAtPivot(
        Vector3 pivot,
        bool dragging,
        BlockRotationAxis draggingAxis,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        Matrix4x4 structureMatrix = Ship.WorldMatrix;
        float radius = GetSpatialMoveGizmoLength(pivot, structureMatrix);
        float thickness = Math.Clamp(radius * 0.035f, 0.045f, 0.16f);
        const int segmentCount = 48;
        float segmentLength = MathF.Tau * radius / segmentCount * 1.2f;

        // Поворот использует отдельную палитру, чтобы не путать кольца с осями перемещения.
        AddRing(BlockRotationAxis.X, Vector3.UnitY, Vector3.UnitZ, Vector3.UnitX,
            new Vector4(1f, 0.48f, 0.08f, 1f));
        AddRing(BlockRotationAxis.Y, Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY,
            new Vector4(0.72f, 0.28f, 1f, 1f));
        AddRing(BlockRotationAxis.Z, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ,
            new Vector4(0.05f, 0.86f, 0.92f, 1f));

        void AddRing(
            BlockRotationAxis axis,
            Vector3 firstBasis,
            Vector3 secondBasis,
            Vector3 normal,
            Vector4 color)
        {
            if (dragging && draggingAxis == axis)
                color = Vector4.One;

            for (int i = 0; i < segmentCount; i++)
            {
                float angle = MathF.Tau * i / segmentCount;
                float cosine = MathF.Cos(angle);
                float sine = MathF.Sin(angle);
                Vector3 radial = firstBasis * cosine + secondBasis * sine;
                Vector3 tangent = -firstBasis * sine + secondBasis * cosine;
                Vector3 bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));
                Vector3 center = pivot + radial * radius;

                Matrix4x4 orientationMatrix = new(
                    tangent.X, tangent.Y, tangent.Z, 0f,
                    bitangent.X, bitangent.Y, bitangent.Z, 0f,
                    normal.X, normal.Y, normal.Z, 0f,
                    0f, 0f, 0f, 1f);
                Quaternion orientation = Quaternion.CreateFromRotationMatrix(orientationMatrix);
                Matrix4x4 model = Matrix4x4.CreateScale(segmentLength, thickness, thickness)
                    * Matrix4x4.CreateFromQuaternion(orientation)
                    * Matrix4x4.CreateTranslation(center)
                    * structureMatrix;
                items.Add(new DrawItem
                {
                    Mvp = model * viewProjection,
                    Color = color,
                    LightTint = new Vector4(LightDirection, 1f),
                });
            }
        }
    }

    private void AddSpatialRotationPreview(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (!_spatialRotationGizmoDragging
            || MathF.Abs(_spatialRotationGizmoAngle) < 1e-5f
            || !TryGetSpatialSelectionAnchor(out _))
            return;

        long[] ids = _selectedSpatialBlocks.Order().ToArray();
        if (ids.Length == 0)
            return;

        Vector3 axis = GetRotationAxisVector(_spatialRotationGizmoAxis);
        Quaternion rotation = Quaternion.CreateFromAxisAngle(axis, _spatialRotationGizmoAngle);
        bool valid = Ship.CanRotateSpatialBlocks(
            ids, _spatialRotationGizmoPivot, _spatialRotationGizmoAxis, _spatialRotationGizmoAngle);
        Vector3 previewColor = valid
            ? new Vector3(0.18f, 0.95f, 0.34f)
            : new Vector3(1f, 0.16f, 0.12f);

        foreach (SpatialBlock block in Ship.EnumerateSpatialBlocks())
        {
            if (!_selectedSpatialBlocks.Contains(block.InstanceId))
                continue;

            BlockDefinition? definition = _registry.Find(block.Block.Id);
            if (definition is null)
                continue;

            Vector3 center = _spatialRotationGizmoPivot
                + Vector3.Transform(block.Geometry.Center - _spatialRotationGizmoPivot, rotation);
            Quaternion orientation = Quaternion.Normalize(rotation * block.Geometry.Orientation);
            Matrix4x4 model = Matrix4x4.CreateScale(block.Geometry.Dimensions.Value)
                * Matrix4x4.CreateFromQuaternion(orientation)
                * Matrix4x4.CreateTranslation(center)
                * Ship.WorldMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(Vector3.Lerp(definition.Color, previewColor, 0.78f), 0.38f),
                LightTint = new Vector4(
                    Vector3.Transform(LightDirection, Quaternion.Inverse(orientation)), 0.12f),
                NormalScale = GetInverseScale(block.Geometry.Dimensions.Value),
                MeshId = ConvexBlockMeshBuilder.GetDrawMeshId(block.ShapeOverride ?? definition.Shape, ghost: true),
            });
        }
    }

    private bool TryBeginSpatialScaleGizmoDrag()
    {
        if (!CanUseSpatialScaleGizmo
            || !TryGetSingleSelectedSpatialBlock(out SpatialBlock anchor)
            || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
            return false;

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (rayDirection.LengthSquared() < 1e-10f)
            return false;
        rayDirection = Vector3.Normalize(rayDirection);

        float length = GetSpatialMoveGizmoLength(anchor.Geometry.Center, Ship.WorldMatrix);
        float hitRadius = Math.Max(0.08f, length * 0.055f);
        Vector3 halfSize = anchor.Geometry.Dimensions.Value * 0.5f;
        bool found = false;
        SpatialBlockFace selectedFace = SpatialBlockFace.PositiveX;
        Vector3 selectedDirection = Vector3.UnitX;
        Vector3 selectedPivot = anchor.Geometry.Center;
        float nearestDistance = float.PositiveInfinity;

        foreach (BlockRotationAxis axis in Enum.GetValues<BlockRotationAxis>())
        for (int sign = -1; sign <= 1; sign += 2)
        {
            Vector3 localDirection = GetRotationAxisVector(axis) * sign;
            Vector3 direction = Vector3.Normalize(Vector3.Transform(
                localDirection, anchor.Geometry.Orientation));
            float halfExtent = GetAxisExtent(halfSize, axis);
            Vector3 facePivot = anchor.Geometry.Center + direction * halfExtent;

            if (!ShipBuilderGizmoMath.TryRaycastAxisSegment(
                rayOrigin, rayDirection, facePivot, direction, length, hitRadius, out float distance)
                || distance >= nearestDistance)
                continue;

            found = true;
            nearestDistance = distance;
            selectedFace = ToSpatialBlockFace(axis, sign);
            selectedDirection = direction;
            selectedPivot = facePivot;
        }

        if (!found)
            return false;

        Vector3 planeNormal = Vector3.TransformNormal(Camera.Forward, inverseWorld);
        if (planeNormal.LengthSquared() < 1e-8f)
            return false;
        planeNormal = Vector3.Normalize(planeNormal);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection, selectedPivot, planeNormal, out Vector3 startPoint, out _))
            return false;

        _spatialScaleGizmoFace = selectedFace;
        _spatialResizeFace = selectedFace;
        _spatialScaleGizmoDirection = selectedDirection;
        _spatialScaleGizmoPivot = selectedPivot;
        _spatialScaleGizmoPlaneNormal = planeNormal;
        _spatialScaleGizmoStartCoordinate = Vector3.Dot(startPoint - selectedPivot, selectedDirection);
        _spatialScaleGizmoDelta = 0f;
        _spatialScaleGizmoDragging = true;
        return true;
    }

    private void UpdateSpatialScaleGizmoDrag()
    {
        if (!Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
        {
            CancelSpatialScaleGizmo();
            return;
        }

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection,
            _spatialScaleGizmoPivot,
            _spatialScaleGizmoPlaneNormal,
            out Vector3 currentPoint,
            out _))
            return;

        float currentCoordinate = Vector3.Dot(
            currentPoint - _spatialScaleGizmoPivot,
            _spatialScaleGizmoDirection);
        float rawDelta = currentCoordinate - _spatialScaleGizmoStartCoordinate;
        _spatialScaleGizmoDelta = _spatialScaleSnapEnabled
            ? ShipBuilderGizmoMath.SnapOffset(rawDelta, _spatialScaleStep)
            : rawDelta;
    }

    private void CompleteSpatialScaleGizmoDrag()
    {
        if (!TryGetSingleSelectedSpatialBlock(out SpatialBlock selected)
            || MathF.Abs(_spatialScaleGizmoDelta) < 1e-5f)
        {
            CancelSpatialScaleGizmo();
            return;
        }

        Vector3 dimensions = selected.Geometry.Dimensions.Value;
        switch (_spatialScaleGizmoFace)
        {
            case SpatialBlockFace.NegativeX:
            case SpatialBlockFace.PositiveX:
                dimensions.X += _spatialScaleGizmoDelta;
                break;
            case SpatialBlockFace.NegativeY:
            case SpatialBlockFace.PositiveY:
                dimensions.Y += _spatialScaleGizmoDelta;
                break;
            case SpatialBlockFace.NegativeZ:
            case SpatialBlockFace.PositiveZ:
                dimensions.Z += _spatialScaleGizmoDelta;
                break;
            default:
                CancelSpatialScaleGizmo();
                return;
        }

        if (!BlockDimensions.TryCreate(dimensions, out _))
        {
            Console.WriteLine("Новый размер выходит за допустимые границы.");
            CancelSpatialScaleGizmo();
            return;
        }

        ResizeSelectedSpatialBlock(dimensions, _spatialScaleGizmoFace);
        CancelSpatialScaleGizmo();
    }

    private void CancelSpatialScaleGizmo()
    {
        _spatialScaleGizmoDragging = false;
        _spatialScaleGizmoDirection = Vector3.Zero;
        _spatialScaleGizmoDelta = 0f;
    }

    private bool TryBeginSpatialRotationGizmoDrag()
    {
        if (!CanUseSpatialRotationGizmo
            || !TryGetSpatialSelectionAnchor(out SpatialBlock anchor)
            || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
            return false;

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (rayDirection.LengthSquared() < 1e-10f)
            return false;
        rayDirection = Vector3.Normalize(rayDirection);

        Vector3 pivot = anchor.Geometry.Center;
        float radius = GetSpatialMoveGizmoLength(pivot, Ship.WorldMatrix);
        float hitTolerance = Math.Max(0.12f, radius * 0.1f);
        (BlockRotationAxis Axis, Vector3 Normal)[] rings =
        [
            (BlockRotationAxis.X, Vector3.UnitX),
            (BlockRotationAxis.Y, Vector3.UnitY),
            (BlockRotationAxis.Z, Vector3.UnitZ)
        ];

        bool found = false;
        BlockRotationAxis selectedAxis = BlockRotationAxis.X;
        Vector3 selectedVector = Vector3.Zero;
        float nearestDistance = float.PositiveInfinity;
        foreach ((BlockRotationAxis axis, Vector3 normal) in rings)
        {
            if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
                rayOrigin, rayDirection, pivot, normal, out Vector3 point, out float distance)
                || distance >= nearestDistance)
                continue;

            Vector3 radial = point - pivot;
            radial -= normal * Vector3.Dot(radial, normal);
            float radialLength = radial.Length();
            if (radialLength < 1e-5f || MathF.Abs(radialLength - radius) > hitTolerance)
                continue;

            found = true;
            nearestDistance = distance;
            selectedAxis = axis;
            selectedVector = radial / radialLength;
        }

        if (!found)
            return false;

        _spatialRotationGizmoAxis = selectedAxis;
        _spatialRotationGizmoPivot = pivot;
        _spatialRotationGizmoPreviousVector = selectedVector;
        _spatialRotationGizmoAccumulatedAngle = 0f;
        _spatialRotationGizmoAngle = 0f;
        _spatialRotationGizmoDragging = true;
        return true;
    }

    private void UpdateSpatialRotationGizmoDrag()
    {
        if (!Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
        {
            CancelSpatialRotationGizmo();
            return;
        }

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        Vector3 axis = GetRotationAxisVector(_spatialRotationGizmoAxis);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection, _spatialRotationGizmoPivot, axis,
            out Vector3 currentPoint, out _))
            return;

        Vector3 currentVector = currentPoint - _spatialRotationGizmoPivot;
        currentVector -= axis * Vector3.Dot(currentVector, axis);
        if (!ShipBuilderGizmoMath.TryGetSignedAngle(
            _spatialRotationGizmoPreviousVector, currentVector, axis, out float deltaAngle))
            return;

        _spatialRotationGizmoAccumulatedAngle += deltaAngle;
        _spatialRotationGizmoPreviousVector = Vector3.Normalize(currentVector);
        float snapRadians = _spatialRotationSnapDegrees * (MathF.PI / 180f);
        float snappedAngle = ShipBuilderGizmoMath.SnapAngleRadians(
            _spatialRotationGizmoAccumulatedAngle, snapRadians);
        _spatialRotationGizmoAngle = MathF.IEEERemainder(snappedAngle, MathF.Tau);
    }

    private void CompleteSpatialRotationGizmoDrag()
    {
        float angleRadians = _spatialRotationGizmoAngle;
        Vector3 pivot = _spatialRotationGizmoPivot;
        BlockRotationAxis axis = _spatialRotationGizmoAxis;
        long[] ids = _selectedSpatialBlocks.Order().ToArray();
        if (ids.Length == 0 || MathF.Abs(angleRadians) < 1e-5f)
        {
            CancelSpatialRotationGizmo();
            return;
        }

        bool accepted = _networkClient is not null
            ? _networkClient.SendRotateSpatialBlocks(ids, pivot, axis, angleRadians)
            : Ship.TryExecuteBuilderEdit(() => Ship.TryRotateSpatialBlocks(ids, pivot, axis, angleRadians));

        if (accepted)
        {
            if (_networkClient is null)
                PrintStats();
            Console.WriteLine(
                $"Поворот OBB-группы отправлен: {ids.Length} блок(ов), ось {axis}, " +
                $"{angleRadians * (180f / MathF.PI):0.##}° (snap {_spatialRotationSnapDegrees:0.##}°).");
        }
        else
        {
            Console.WriteLine("Поворот OBB-группы отклонён: коллизия, потеря связности или некорректная геометрия.");
        }

        CancelSpatialRotationGizmo();
    }

    private void CancelSpatialRotationGizmo()
    {
        _spatialRotationGizmoDragging = false;
        _spatialRotationGizmoPreviousVector = Vector3.Zero;
        _spatialRotationGizmoAccumulatedAngle = 0f;
        _spatialRotationGizmoAngle = 0f;
    }

    private float GetSpatialMoveGizmoLength(Vector3 pivot, Matrix4x4 structureMatrix)
    {
        Vector3 worldPivot = Vector3.Transform(pivot, structureMatrix);
        float cameraDistance = Vector3.Distance(Camera.Position, worldPivot);
        return Math.Clamp(cameraDistance * 0.12f, 1.25f, 5f);
    }

    private bool TryBeginSpatialMoveGizmoDrag()
    {
        if (!CanUseSpatialMoveGizmo
            || !TryGetSpatialSelectionAnchor(out SpatialBlock anchor)
            || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
            return false;

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (rayDirection.LengthSquared() < 1e-10f)
            return false;
        rayDirection = Vector3.Normalize(rayDirection);

        Vector3 pivot = anchor.Geometry.Center;
        float length = GetSpatialMoveGizmoLength(pivot, Ship.WorldMatrix);
        float hitRadius = Math.Max(0.08f, length * 0.055f);
        (BlockRotationAxis Axis, Vector3 Direction)[] axes =
        [
            (BlockRotationAxis.X, Vector3.UnitX),
            (BlockRotationAxis.Y, Vector3.UnitY),
            (BlockRotationAxis.Z, Vector3.UnitZ)
        ];

        bool found = false;
        BlockRotationAxis selectedAxis = BlockRotationAxis.X;
        float nearestDistance = float.PositiveInfinity;
        foreach ((BlockRotationAxis axis, Vector3 direction) in axes)
        {
            if (!ShipBuilderGizmoMath.TryRaycastAxisSegment(
                rayOrigin, rayDirection, pivot, direction, length, hitRadius, out float distance)
                || distance >= nearestDistance)
                continue;

            found = true;
            nearestDistance = distance;
            selectedAxis = axis;
        }

        if (!found)
            return false;

        Vector3 axisVector = GetRotationAxisVector(selectedAxis);
        // Плоскость drag перпендикулярна направлению взгляда. Проекция точки на ось
        // даёт устойчивое смещение в экранной плоскости; когда ось направлена прямо
        // в камеру, её экранная проекция исчезает и ray/plane корректно не двигается.
        Vector3 planeNormal = Vector3.TransformNormal(Camera.Forward, inverseWorld);
        if (planeNormal.LengthSquared() < 1e-8f)
            return false;
        planeNormal = Vector3.Normalize(planeNormal);

        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection, pivot, planeNormal,
            out Vector3 startPoint, out _))
            return false;

        _spatialMoveGizmoAxis = selectedAxis;
        _spatialMoveGizmoPivot = pivot;
        _spatialMoveGizmoPlaneNormal = planeNormal;
        _spatialMoveGizmoStartCoordinate = Vector3.Dot(startPoint - pivot, axisVector);
        _spatialMoveGizmoOffset = Vector3.Zero;
        _spatialMoveGizmoDragging = true;
        return true;
    }

    private void UpdateSpatialMoveGizmoDrag()
    {
        if (!Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
        {
            CancelSpatialMoveGizmo();
            return;
        }

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection,
            _spatialMoveGizmoPivot,
            _spatialMoveGizmoPlaneNormal,
            out Vector3 currentPoint,
            out _))
            return;

        Vector3 axis = GetRotationAxisVector(_spatialMoveGizmoAxis);
        float currentCoordinate = Vector3.Dot(currentPoint - _spatialMoveGizmoPivot, axis);
        float rawOffset = currentCoordinate - _spatialMoveGizmoStartCoordinate;
        float snappedOffset = ShipBuilderGizmoMath.SnapOffset(rawOffset, _spatialMoveSnap);
        _spatialMoveGizmoOffset = axis * snappedOffset;
    }

    private void CompleteSpatialMoveGizmoDrag()
    {
        Vector3 offset = _spatialMoveGizmoOffset;
        long[] instanceIds = _selectedSpatialBlocks.Order().ToArray();
        if (offset.LengthSquared() < 1e-8f || instanceIds.Length == 0)
        {
            CancelSpatialMoveGizmo();
            return;
        }

        bool accepted = _networkClient is not null
            ? _networkClient.SendMoveSpatialBlocks(instanceIds, offset)
            : Ship.TryExecuteBuilderEdit(() => Ship.TryMoveSpatialBlocks(instanceIds, offset));

        if (accepted)
        {
            if (_networkClient is null)
                PrintStats();
            Console.WriteLine(
                $"Перенос OBB-группы через gizmo подтверждён: {instanceIds.Length} блок(ов), смещение {FormatDimensions(offset)} м, snap {_spatialMoveSnap:0.##} м.");
        }
        else
        {
            Console.WriteLine("Перенос OBB-группы отклонён сервером или проверкой геометрии.");
        }

        CancelSpatialMoveGizmo();
    }

    private void CancelSpatialMoveGizmo()
    {
        _spatialMoveGizmoDragging = false;
        _spatialMoveGizmoOffset = Vector3.Zero;
    }

    private bool TryBeginLegacyMoveGizmoDrag()
    {
        if (!CanUseLegacyMoveGizmo
            || !TryGetLegacySelectionAnchor(out _, out SpatialBlock anchor)
            || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
            return false;

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (rayDirection.LengthSquared() < 1e-10f)
            return false;
        rayDirection = Vector3.Normalize(rayDirection);

        Vector3 pivot = anchor.Geometry.Center;
        float length = GetSpatialMoveGizmoLength(pivot, Ship.WorldMatrix);
        float hitRadius = Math.Max(0.08f, length * 0.055f);
        (BlockRotationAxis Axis, Vector3 Direction)[] axes =
        [
            (BlockRotationAxis.X, Vector3.UnitX),
            (BlockRotationAxis.Y, Vector3.UnitY),
            (BlockRotationAxis.Z, Vector3.UnitZ)
        ];

        bool found = false;
        BlockRotationAxis selectedAxis = BlockRotationAxis.X;
        float nearestDistance = float.PositiveInfinity;
        foreach ((BlockRotationAxis axis, Vector3 direction) in axes)
        {
            if (!ShipBuilderGizmoMath.TryRaycastAxisSegment(
                rayOrigin, rayDirection, pivot, direction, length, hitRadius, out float distance)
                || distance >= nearestDistance)
                continue;

            found = true;
            nearestDistance = distance;
            selectedAxis = axis;
        }

        if (!found)
            return false;

        Vector3 planeNormal = Vector3.TransformNormal(Camera.Forward, inverseWorld);
        if (planeNormal.LengthSquared() < 1e-8f)
            return false;
        planeNormal = Vector3.Normalize(planeNormal);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection, pivot, planeNormal, out Vector3 startPoint, out _))
            return false;

        _legacyMoveGizmoAxis = selectedAxis;
        _legacyMoveGizmoPivot = pivot;
        _legacyMoveGizmoPlaneNormal = planeNormal;
        _legacyMoveGizmoStartCoordinate = Vector3.Dot(
            startPoint - pivot, GetRotationAxisVector(selectedAxis));
        _legacyMoveGizmoOffset = Vector3.Zero;
        _legacyMoveGizmoDragging = true;
        return true;
    }

    private void UpdateLegacyMoveGizmoDrag()
    {
        if (!Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
        {
            CancelLegacyMoveGizmo();
            return;
        }

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection,
            _legacyMoveGizmoPivot,
            _legacyMoveGizmoPlaneNormal,
            out Vector3 currentPoint,
            out _))
            return;

        Vector3 axis = GetRotationAxisVector(_legacyMoveGizmoAxis);
        float coordinate = Vector3.Dot(currentPoint - _legacyMoveGizmoPivot, axis);
        float snappedOffset = ShipBuilderGizmoMath.SnapOffset(
            coordinate - _legacyMoveGizmoStartCoordinate, LegacyMoveSnap);
        _legacyMoveGizmoOffset = axis * snappedOffset;
    }

    private void CompleteLegacyMoveGizmoDrag()
    {
        int deltaX = (int)MathF.Round(_legacyMoveGizmoOffset.X);
        int deltaY = (int)MathF.Round(_legacyMoveGizmoOffset.Y);
        int deltaZ = (int)MathF.Round(_legacyMoveGizmoOffset.Z);
        bool hasAnchor = TryGetLegacySelectionAnchor(out var anchorCell, out _);
        var sources = _selectedBlocks.OrderBy(block => block.Z)
            .ThenBy(block => block.Y)
            .ThenBy(block => block.X)
            .ToArray();

        if (sources.Length == 0 || !hasAnchor || (deltaX == 0 && deltaY == 0 && deltaZ == 0))
        {
            CancelLegacyMoveGizmo();
            return;
        }

        if (_selectedSpatialBlocks.Count > 0)
        {
            long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
            bool mixedAccepted = _networkClient is not null
                ? _networkClient.SendMoveMixedBlocks(sources, spatialIds, deltaX, deltaY, deltaZ)
                : Ship.TryMoveMixedBlocks(sources, spatialIds, new Vector3(deltaX, deltaY, deltaZ));

            if (mixedAccepted)
            {
                if (_networkClient is null)
                {
                    _selectedBlocks.Clear();
                    foreach (var source in sources)
                        _selectedBlocks.Add((source.X + deltaX, source.Y + deltaY, source.Z + deltaZ));
                    _selectionAnchor = (
                        anchorCell.X + deltaX,
                        anchorCell.Y + deltaY,
                        anchorCell.Z + deltaZ);
                    PrintStats();
                }
                else
                {
                    ClearSelection();
                }
            }

            Console.WriteLine(mixedAccepted
                ? $"Смешанная группа перемещена gizmo: {sources.Length + spatialIds.Length} блок(ов), смещение ({deltaX}, {deltaY}, {deltaZ})."
                : "Смешанное перемещение gizmo отклонено: проверь коллизии и связность.");
            CancelLegacyMoveGizmo();
            return;
        }

        bool accepted;
        if (_networkClient is not null)
        {
            accepted = _networkClient.SendMoveBlocks(sources, deltaX, deltaY, deltaZ, out long requestId);
            if (accepted)
            {
                _pendingMoves[requestId] = new PendingMove(sources, deltaX, deltaY, deltaZ);
                // Старые grid-координаты перестанут быть верными после server ACK.
                _selectedBlocks.Clear();
            }
        }
        else
        {
            accepted = Ship.TryExecuteBuilderEdit(() => Ship.TryMoveBlocks(sources, deltaX, deltaY, deltaZ));
            if (accepted)
            {
                _selectedBlocks.Clear();
                foreach (var source in sources)
                    _selectedBlocks.Add((source.X + deltaX, source.Y + deltaY, source.Z + deltaZ));
                _selectionAnchor = (
                    anchorCell.X + deltaX,
                    anchorCell.Y + deltaY,
                    anchorCell.Z + deltaZ);
                PrintStats();
            }
        }

        Console.WriteLine(accepted
            ? $"Legacy-группа перемещена gizmo: {sources.Length} блок(ов), смещение ({deltaX}, {deltaY}, {deltaZ}) ячеек."
            : "Перемещение legacy-группы отклонено: проверь границы, коллизии и связность.");

        CancelLegacyMoveGizmo();
    }

    private void CancelLegacyMoveGizmo()
    {
        _legacyMoveGizmoDragging = false;
        _legacyMoveGizmoOffset = Vector3.Zero;
    }

    private bool TryBeginLegacyRotationGizmoDrag()
    {
        if (!CanUseLegacyRotationGizmo
            || !TryGetLegacySelectionAnchor(out _, out SpatialBlock anchor)
            || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
            return false;

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        if (rayDirection.LengthSquared() < 1e-10f)
            return false;
        rayDirection = Vector3.Normalize(rayDirection);

        Vector3 pivot = anchor.Geometry.Center;
        float radius = GetSpatialMoveGizmoLength(pivot, Ship.WorldMatrix);
        float hitTolerance = Math.Max(0.12f, radius * 0.1f);
        (BlockRotationAxis Axis, Vector3 Normal)[] rings =
        [
            (BlockRotationAxis.X, Vector3.UnitX),
            (BlockRotationAxis.Y, Vector3.UnitY),
            (BlockRotationAxis.Z, Vector3.UnitZ)
        ];

        bool found = false;
        BlockRotationAxis selectedAxis = BlockRotationAxis.X;
        Vector3 selectedVector = Vector3.Zero;
        float nearestDistance = float.PositiveInfinity;
        foreach ((BlockRotationAxis axis, Vector3 normal) in rings)
        {
            if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
                rayOrigin, rayDirection, pivot, normal, out Vector3 point, out float distance)
                || distance >= nearestDistance)
                continue;

            Vector3 radial = point - pivot;
            radial -= normal * Vector3.Dot(radial, normal);
            float radialLength = radial.Length();
            if (radialLength < 1e-5f || MathF.Abs(radialLength - radius) > hitTolerance)
                continue;

            found = true;
            nearestDistance = distance;
            selectedAxis = axis;
            selectedVector = radial / radialLength;
        }

        if (!found)
            return false;

        _legacyRotationGizmoAxis = selectedAxis;
        _legacyRotationGizmoPivot = pivot;
        _legacyRotationGizmoPreviousVector = selectedVector;
        _legacyRotationGizmoAccumulatedAngle = 0f;
        _legacyRotationGizmoQuarterTurns = 0;
        _legacyRotationGizmoDragging = true;
        return true;
    }

    private void UpdateLegacyRotationGizmoDrag()
    {
        if (!Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
        {
            CancelLegacyRotationGizmo();
            return;
        }

        Vector3 rayOrigin = Vector3.Transform(_interactionRayOrigin, inverseWorld);
        Vector3 rayDirection = Vector3.TransformNormal(_interactionRayDirection, inverseWorld);
        Vector3 axis = GetRotationAxisVector(_legacyRotationGizmoAxis);
        if (!ShipBuilderGizmoMath.TryIntersectRayPlane(
            rayOrigin, rayDirection, _legacyRotationGizmoPivot, axis,
            out Vector3 currentPoint, out _))
            return;

        Vector3 currentVector = currentPoint - _legacyRotationGizmoPivot;
        currentVector -= axis * Vector3.Dot(currentVector, axis);
        if (!ShipBuilderGizmoMath.TryGetSignedAngle(
            _legacyRotationGizmoPreviousVector, currentVector, axis, out float deltaAngle))
            return;

        _legacyRotationGizmoAccumulatedAngle += deltaAngle;
        _legacyRotationGizmoPreviousVector = Vector3.Normalize(currentVector);
        _legacyRotationGizmoQuarterTurns =
            ShipBuilderGizmoMath.SnapQuarterTurns(_legacyRotationGizmoAccumulatedAngle);
    }

    private void CompleteLegacyRotationGizmoDrag()
    {
        int quarterTurns = _legacyRotationGizmoQuarterTurns;
        BlockRotationAxis axis = _legacyRotationGizmoAxis;
        bool hasAnchor = TryGetLegacySelectionAnchor(out var pivot, out _);
        var sources = _selectedBlocks.OrderBy(block => block.Z)
            .ThenBy(block => block.Y)
            .ThenBy(block => block.X)
            .ToArray();

        if (sources.Length == 0 || !hasAnchor || quarterTurns == 0 || !sources.Contains(pivot))
        {
            CancelLegacyRotationGizmo();
            return;
        }

        var rotated = new List<(int X, int Y, int Z)>(sources.Length);
        foreach (var source in sources)
        {
            if (!BlockStructure.TryGetRotatedCell(source, pivot, axis, quarterTurns, out var destination))
            {
                CancelLegacyRotationGizmo();
                return;
            }
            rotated.Add(destination);
        }

        if (_selectedSpatialBlocks.Count > 0)
        {
            long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
            bool mixedAccepted = _networkClient is not null
                ? _networkClient.SendRotateMixedBlocks(sources, spatialIds, pivot, axis, quarterTurns)
                : Ship.TryRotateMixedBlocks(sources, spatialIds, pivot, axis, quarterTurns);

            if (mixedAccepted)
            {
                if (_networkClient is null)
                {
                    _selectedBlocks.Clear();
                    foreach (var destination in rotated)
                        _selectedBlocks.Add(destination);
                    _selectionAnchor = pivot;
                    PrintStats();
                }
                else
                {
                    ClearSelection();
                }
            }

            Console.WriteLine(mixedAccepted
                ? $"Смешанная группа повернута gizmo: {sources.Length + spatialIds.Length} блок(ов), ось {axis}, {quarterTurns * 90}°."
                : "Смешанный поворот gizmo отклонён: проверь коллизии и связность.");
            CancelLegacyRotationGizmo();
            return;
        }

        bool accepted;
        if (_networkClient is not null)
        {
            accepted = _networkClient.SendRotateBlocks(sources, pivot, axis, quarterTurns, out long requestId);
            if (accepted)
            {
                _pendingRotations[requestId] = new PendingRotation(sources, pivot, axis, quarterTurns);
                // После вращения координаты выбранных legacy-ячеек изменятся.
                _selectedBlocks.Clear();
            }
        }
        else
        {
            accepted = Ship.TryExecuteBuilderEdit(() => Ship.TryRotateBlocks(sources, pivot, axis, quarterTurns));
            if (accepted)
            {
                _selectedBlocks.Clear();
                foreach (var destination in rotated)
                    _selectedBlocks.Add(destination);
                _selectionAnchor = pivot;
                PrintStats();
            }
        }

        Console.WriteLine(accepted
            ? $"Legacy-группа повернута gizmo: {sources.Length} блок(ов), ось {axis}, {quarterTurns * 90}°."
            : "Поворот legacy-группы отклонён: проверь границы, коллизии и связность.");

        CancelLegacyRotationGizmo();
    }

    private void CancelLegacyRotationGizmo()
    {
        _legacyRotationGizmoDragging = false;
        _legacyRotationGizmoPreviousVector = Vector3.Zero;
        _legacyRotationGizmoAccumulatedAngle = 0f;
        _legacyRotationGizmoQuarterTurns = 0;
    }

    private void MoveSelection()
    {
        if (_selectedBlocks.Count > 0 && _selectedSpatialBlocks.Count > 0)
        {
            if (_targetStructure != Ship || IsSpatialTargetActive
                || Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir)
            {
                Console.WriteLine("Для смешанного переноса наведи курсор на грань legacy-сетки корабля.");
                return;
            }

            var mixedAnchor = _selectedBlocks.Contains(_selectionAnchor)
                ? _selectionAnchor
                : _selectedBlocks.OrderBy(block => block.Z)
                    .ThenBy(block => block.Y)
                    .ThenBy(block => block.X)
                    .First();
            int mixedDeltaX = _target.X + (int)_target.Normal.X - mixedAnchor.X;
            int mixedDeltaY = _target.Y + (int)_target.Normal.Y - mixedAnchor.Y;
            int mixedDeltaZ = _target.Z + (int)_target.Normal.Z - mixedAnchor.Z;
            if (mixedDeltaX == 0 && mixedDeltaY == 0 && mixedDeltaZ == 0)
            {
                Console.WriteLine("Смешанная группа уже находится в выбранной позиции.");
                return;
            }

            var legacySources = _selectedBlocks.OrderBy(block => block.Z)
                .ThenBy(block => block.Y)
                .ThenBy(block => block.X)
                .ToArray();
            long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
            bool accepted = _networkClient is not null
                ? _networkClient.SendMoveMixedBlocks(legacySources, spatialIds, mixedDeltaX, mixedDeltaY, mixedDeltaZ)
                : Ship.TryMoveMixedBlocks(legacySources, spatialIds, new Vector3(mixedDeltaX, mixedDeltaY, mixedDeltaZ));

            if (!accepted)
            {
                Console.WriteLine("Смешанное перемещение отклонено: проверь границы, коллизии и связность всей конструкции.");
                return;
            }

            if (_networkClient is null)
            {
                _selectedBlocks.Clear();
                foreach (var source in legacySources)
                    _selectedBlocks.Add((source.X + mixedDeltaX, source.Y + mixedDeltaY, source.Z + mixedDeltaZ));
                _selectionAnchor = (mixedAnchor.X + mixedDeltaX, mixedAnchor.Y + mixedDeltaY, mixedAnchor.Z + mixedDeltaZ);
                PrintStats();
            }
            else
            {
                // Координаты legacy-ячеек обновятся из авторитетного снимка.
                ClearSelection();
            }

            Console.WriteLine(
                $"Смешанная группа перемещена: {legacySources.Length + spatialIds.Length} блок(ов), смещение ({mixedDeltaX}, {mixedDeltaY}, {mixedDeltaZ}).");
            return;
        }

        if (_selectedSpatialBlocks.Count > 0)
        {
            if (_selectedBlocks.Count > 0
                || !TryGetSpatialSelectionAnchor(out SpatialBlock spatialMoveAnchor)
                || !TryGetSpatialMoveOffset(spatialMoveAnchor, out Vector3 offset))
            {
                Console.WriteLine("Для переноса OBB-группы выбери только свободные блоки и наведи курсор на грань корабля.");
                return;
            }

            bool accepted = _networkClient is not null
                ? _networkClient.SendMoveSpatialBlocks(_selectedSpatialBlocks.Order().ToArray(), offset)
                : Ship.TryExecuteBuilderEdit(() => Ship.TryMoveSpatialBlocks(_selectedSpatialBlocks.Order().ToArray(), offset));
            if (accepted)
            {
                if (_networkClient is null)
                    PrintStats();
                Console.WriteLine($"Перенос OBB-группы отправлен: {_selectedSpatialBlocks.Count} блок(ов), смещение {FormatDimensions(offset)} м.");
            }
            else
            {
                Console.WriteLine("Перенос OBB-группы отклонён: проверь коллизии и контакт группы с кораблём.");
            }
            return;
        }

        if (_selectedBlocks.Count == 0)
        {
            Console.WriteLine("Сначала выдели блок или группу инструментом Select.");
            return;
        }

        if (_targetStructure != Ship || IsSpatialTargetActive
            || Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir)
        {
            Console.WriteLine("Для переноса наведи курсор на грань legacy-сетки корабля.");
            return;
        }

        int targetX = _target.X + (int)_target.Normal.X;
        int targetY = _target.Y + (int)_target.Normal.Y;
        int targetZ = _target.Z + (int)_target.Normal.Z;
        var anchor = _selectedBlocks.Contains(_selectionAnchor) ? _selectionAnchor : _selectedBlocks.First();
        int deltaX = targetX - anchor.X;
        int deltaY = targetY - anchor.Y;
        int deltaZ = targetZ - anchor.Z;
        if (deltaX == 0 && deltaY == 0 && deltaZ == 0)
        {
            Console.WriteLine("Группа уже находится в выбранной позиции.");
            return;
        }

        var sources = _selectedBlocks.ToArray();
        bool queued;
        if (_networkClient is not null)
        {
            queued = _networkClient.SendMoveBlocks(sources, deltaX, deltaY, deltaZ, out long requestId);
            if (queued)
                _pendingMoves[requestId] = new PendingMove(sources, deltaX, deltaY, deltaZ);
        }
        else
        {
            queued = Ship.TryExecuteBuilderEdit(() => Ship.TryMoveBlocks(sources, deltaX, deltaY, deltaZ));
        }

        if (queued)
        {
            _selectedBlocks.Clear();
            if (_networkClient is null)
                PrintStats();
            Console.WriteLine($"Перенос группы отправлен: {sources.Length} блок(ов), смещение ({deltaX}, {deltaY}, {deltaZ}).");
        }
        else
        {
            Console.WriteLine("Перенос отклонён: проверь свободное место и соединение всей конструкции с ядром.");
        }
    }

    private void RotateSelection()
    {
        if (_selectedBlocks.Count > 0 && _selectedSpatialBlocks.Count > 0)
        {
            var mixedPivot = _selectedBlocks.Contains(_selectionAnchor)
                ? _selectionAnchor
                : _selectedBlocks.OrderBy(block => block.Z)
                    .ThenBy(block => block.Y)
                    .ThenBy(block => block.X)
                    .First();
            var legacySources = _selectedBlocks.OrderBy(block => block.Z)
                .ThenBy(block => block.Y)
                .ThenBy(block => block.X)
                .ToArray();
            long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
            var rotatedLegacy = new List<(int X, int Y, int Z)>(legacySources.Length);
            foreach (var source in legacySources)
            {
                if (!BlockStructure.TryGetRotatedCell(source, mixedPivot, _rotationAxis, 1, out var destination))
                {
                    Console.WriteLine("Не удалось вычислить смешанный поворот.");
                    return;
                }
                rotatedLegacy.Add(destination);
            }

            bool mixedAccepted = _networkClient is not null
                ? _networkClient.SendRotateMixedBlocks(
                    legacySources, spatialIds, mixedPivot, _rotationAxis, 1)
                : Ship.TryRotateMixedBlocks(
                    legacySources, spatialIds, mixedPivot, _rotationAxis, 1);
            if (!mixedAccepted)
            {
                Console.WriteLine("Смешанный поворот отклонён: проверь pivot, коллизии и связность всей конструкции.");
                return;
            }

            if (_networkClient is null)
            {
                _selectedBlocks.Clear();
                foreach (var cell in rotatedLegacy)
                    _selectedBlocks.Add(cell);
                _selectionAnchor = mixedPivot;
                PrintStats();
            }
            else
            {
                ClearSelection();
            }

            Console.WriteLine(
                $"Смешанная группа повернута: {legacySources.Length + spatialIds.Length} блок(ов), ось {_rotationAxis}, 90°.");
            return;
        }

        if (_selectedSpatialBlocks.Count > 0)
        {
            if (_selectedBlocks.Count > 0 || !TryGetSpatialSelectionAnchor(out SpatialBlock spatialAnchor))
            {
                Console.WriteLine("Для поворота OBB-группы выбери только свободные блоки.");
                return;
            }

            Vector3 spatialPivot = spatialAnchor.Geometry.Center;
            long[] ids = _selectedSpatialBlocks.Order().ToArray();
            bool spatialAccepted = _networkClient is not null
                ? _networkClient.SendRotateSpatialBlocks(ids, spatialPivot, _rotationAxis, 1)
                : Ship.TryExecuteBuilderEdit(() => Ship.TryRotateSpatialBlocks(ids, spatialPivot, _rotationAxis, 1));
            if (!spatialAccepted)
            {
                Console.WriteLine("Поворот OBB-группы отклонён: проверь коллизии и связность корабля.");
                return;
            }

            if (_networkClient is null)
                PrintStats();
            Console.WriteLine($"Поворот OBB-группы отправлен: {ids.Length} блок(ов), ось {_rotationAxis}, 90°.");
            return;
        }

        if (_selectedBlocks.Count == 0)
        {
            Console.WriteLine("Сначала выдели блок или группу инструментом Select.");
            return;
        }

        var sources = _selectedBlocks.ToArray();
        var pivot = _selectedBlocks.Contains(_selectionAnchor) ? _selectionAnchor : _selectedBlocks.First();
        var rotated = new List<(int X, int Y, int Z)>(sources.Length);
        foreach (var source in sources)
        {
            if (!BlockStructure.TryGetRotatedCell(source, pivot, _rotationAxis, 1, out var destination))
            {
                Console.WriteLine("Не удалось вычислить координаты поворота.");
                return;
            }
            rotated.Add(destination);
        }

        bool accepted;
        if (_networkClient is not null)
        {
            accepted = _networkClient.SendRotateBlocks(sources, pivot, _rotationAxis, 1, out long requestId);
            if (accepted)
                _pendingRotations[requestId] = new PendingRotation(sources, pivot, _rotationAxis, 1);
        }
        else
        {
            accepted = Ship.TryExecuteBuilderEdit(() => Ship.TryRotateBlocks(sources, pivot, _rotationAxis, 1));
        }

        if (!accepted)
        {
            Console.WriteLine("Поворот отклонён: проверь коллизии, границы сетки и связность корабля.");
            return;
        }

        _selectedBlocks.Clear();
        if (_networkClient is null)
        {
            foreach (var cell in rotated)
                _selectedBlocks.Add(cell);
            _selectionAnchor = pivot;
            PrintStats();
        }
        else
        {
            // До подтверждения сервера не переносим выделение на новые координаты.
            _selectedBlocks.Clear();
        }

        Console.WriteLine($"Поворот группы отправлен: {sources.Length} блок(ов), ось {_rotationAxis}, 90°.");
    }

    private void RemoveSelection()
    {
        if (_selectedBlocks.Count == 0 && _selectedSpatialBlocks.Count == 0)
        {
            Console.WriteLine("Нет выделенных блоков. Выбери блок средней кнопкой мыши.");
            return;
        }

        if (_networkClient is not null && _pendingRemovalRequestId != 0)
        {
            Console.WriteLine("Предыдущее удаление ещё проверяется сервером.");
            return;
        }

        BlockEdit[] edits = _selectedBlocks
            .Where(cell => cell != Ship.Core && !Ship.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir)
            .Select(cell => new BlockEdit(cell.X, cell.Y, cell.Z, 0))
            .ToArray();
        (int X, int Y, int Z)[] legacyCells = edits
            .Select(edit => (edit.X, edit.Y, edit.Z))
            .ToArray();
        long[] spatialIds = _selectedSpatialBlocks.Order().ToArray();
        int requested = legacyCells.Length + spatialIds.Length;
        if (requested == 0)
        {
            Console.WriteLine("Удаление не выполнено: выбранные блоки отсутствуют или выбрано ядро.");
            ClearSelection();
            return;
        }

        if (_networkClient is not null)
        {
            bool queued;
            long requestId;
            if (legacyCells.Length > 0 && spatialIds.Length > 0)
                queued = _networkClient.SendRemoveMixedBlocks(legacyCells, spatialIds, out requestId);
            else if (legacyCells.Length > 0)
                queued = _networkClient.SendBatchEdits(edits, out requestId);
            else
                queued = _networkClient.SendRemoveSpatialBlocks(spatialIds, out requestId);

            if (!queued)
            {
                Console.WriteLine("Не удалось отправить удаление выбранных блоков на сервер.");
                return;
            }

            _pendingRemovals[requestId] = new PendingRemoval(
                _selectedBlocks.ToArray(),
                _selectedSpatialBlocks.ToArray());
            _pendingRemovalRequestId = requestId;
            Console.WriteLine(
                $"Удаление отправлено на сервер ({requested} блок(ов)); выделение останется до подтверждения.");
            return;
        }

        int removed = 0;
        bool changed = Ship.TryExecuteBuilderEdit(() =>
        {
            removed = Ship.RemoveMixedBlocks(legacyCells, spatialIds);
            return removed >= requested;
        });
        if (!changed)
        {
            Console.WriteLine("Удаление отклонено: блоки изменились или структура потеряет допустимую связность.");
            return;
        }

        PrintStats();
        ClearSelection();
        Console.WriteLine($"Удаление выполнено: {removed} блок(ов), включая отсоединённые части.");
    }

    private BlockEdit[] BuildPasteEditsAt(int anchorX, int anchorY, int anchorZ)
    {
        if (_clipboard is not { Length: > 0 })
            return [];

        return _clipboard
            .Select(block => new BlockEdit(
                anchorX + block.X,
                anchorY + block.Y,
                anchorZ + block.Z,
                block.BlockId))
            .ToArray();
    }

    /// <summary>
    /// Отражает данные clipboard относительно его локального начала координат.
    /// У spatial clipboard это система корневого OBB; у legacy/mixed clipboard — корневая grid-система.
    /// Legacy-элементы повышаются до spatial, если отражение нельзя точно сохранить в целочисленной сетке.
    /// </summary>
    public bool MirrorClipboard()
    {
        if (Mode != ClientGameMode.Builder)
        {
            Console.WriteLine("Зеркалирование clipboard доступно только в личной верфи.");
            return false;
        }

        if (_clipboard is not { Length: > 0 } && _spatialClipboard is not { Length: > 0 })
        {
            Console.WriteLine("Буфер обмена пуст.");
            return false;
        }

        BlockClipboardLegacyEntry[] legacyEntries = _clipboard?
            .Select(block => new BlockClipboardLegacyEntry(
                block.X, block.Y, block.Z, block.BlockId))
            .ToArray() ?? [];
        BlockClipboardSpatialEntry[] spatialEntries = _spatialClipboard?
            .Select(block => new BlockClipboardSpatialEntry(
                block.BlockId,
                block.RelativeCenter,
                block.Dimensions,
                block.RelativeOrientation,
                block.ShapeOverride))
            .ToArray() ?? [];

        if (!BlockClipboardMirrorBuilder.TryMirror(
            _registry,
            legacyEntries,
            spatialEntries,
            _clipboardMirrorPlaneNormal,
            _clipboardMirrorPlaneOffset,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message))
        {
            Console.WriteLine(message);
            return false;
        }

        _clipboard = mirroredLegacy.Length == 0
            ? null
            : mirroredLegacy.Select(block => new ClipboardBlock(
                block.X, block.Y, block.Z, block.BlockId)).ToArray();
        _spatialClipboard = mirroredSpatial.Length == 0
            ? null
            : mirroredSpatial.Select(block => new SpatialClipboardBlock(
                block.BlockId,
                block.RelativeCenter,
                block.Dimensions,
                block.RelativeOrientation,
                block.ShapeOverride)).ToArray();

        Console.WriteLine(message);
        return true;
    }

    private void PasteSelection()
    {
        if (_clipboard is { Length: > 0 } && _spatialClipboard is { Length: > 0 })
        {
            if (!TryCreateMixedClipboardPlacements(
                out BlockEdit[] legacyEdits,
                out SpatialBlockPlacement[] spatialPlacements))
            {
                Console.WriteLine("Для смешанной вставки наведи курсор на свободную грань legacy-сетки.");
                return;
            }

            var legacyPlacements = legacyEdits
                .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
                .ToArray();
            if (!Ship.CanPlaceMixedBlocks(legacyPlacements, spatialPlacements))
            {
                Console.WriteLine("Смешанная вставка отклонена: проверь коллизии, границы и связность всей группы.");
                return;
            }

            bool mixedQueued = _networkClient is not null
                ? _networkClient.SendPlaceMixedBlocks(legacyEdits, spatialPlacements)
                : Ship.TryPlaceMixedBlocks(legacyPlacements, spatialPlacements);
            if (mixedQueued)
            {
                ActiveTool = ShipBuilderTool.Place;
                if (_networkClient is null)
                    PrintStats();
            }

            Console.WriteLine(mixedQueued
                ? $"Смешанная вставка отправлена: {legacyEdits.Length} legacy + {spatialPlacements.Length} OBB блок(ов)."
                : "Смешанная вставка отклонена сервером или локальной проверкой.");
            return;
        }

        if (_spatialClipboard is { Length: > 0 })
        {
            if (!TryCreateSpatialClipboardPlacements(out SpatialBlockPlacement[] spatialPlacements)
                || !Ship.CanPlaceSpatialBlocks(spatialPlacements))
            {
                Console.WriteLine("Вставка OBB-группы отклонена: проверь коллизии и контакт группы с ядром.");
                return;
            }

            bool spatialQueued = _networkClient is not null
                ? _networkClient.SendPlaceSpatialBlocks(spatialPlacements)
                : Ship.TryExecuteBuilderEdit(() => Ship.TryPlaceSpatialBlocks(spatialPlacements, out _));
            if (spatialQueued)
            {
                ActiveTool = ShipBuilderTool.Place;
                if (_networkClient is null)
                    PrintStats();
            }

            Console.WriteLine(spatialQueued
                ? $"Вставка OBB-группы отправлена: {spatialPlacements.Length} блок(ов)."
                : "Вставка OBB-группы не выполнена: сервер или локальная структура отклонили операцию.");
            return;
        }

        if (_clipboard is not { Length: > 0 })
        {
            Console.WriteLine("Буфер обмена пуст.");
            return;
        }

        if (_targetStructure != Ship || IsSpatialTargetActive)
        {
            Console.WriteLine("Для вставки наведи прицел на подходящую поверхность старого grid-редактора.");
            return;
        }

        int anchorX = _target.X + (int)_target.Normal.X;
        int anchorY = _target.Y + (int)_target.Normal.Y;
        int anchorZ = _target.Z + (int)_target.Normal.Z;
        BlockEdit[] edits = BuildPasteEditsAt(anchorX, anchorY, anchorZ);
        var placements = edits
            .Select(edit => (edit.X, edit.Y, edit.Z, edit.BlockId))
            .ToArray();

        if (!Ship.CanPlaceBlocks(placements))
        {
            Console.WriteLine("Вставка отклонена: проверь коллизии, границы сетки и связность всей группы.");
            return;
        }

        bool queued;
        if (_networkClient is not null)
        {
            queued = _networkClient.SendBatchEdits(edits);
        }
        else
        {
            GameShared.Systems.BlockConnectivitySystem.DestroyDisconnected(Ship);
            queued = Ship.TryExecuteBuilderEdit(() => Ship.TryPlaceBlocks(placements));
            if (queued)
                PrintStats();
        }

        if (queued)
            ActiveTool = ShipBuilderTool.Place;

        Console.WriteLine(queued
            ? $"Вставка группы отправлена: {edits.Length} блок(ов)."
            : "Вставка не выполнена: группа должна помещаться в пустые ячейки и соединяться с ядром.");
    }

    private bool TryGetSpatialSelectionAnchor(out SpatialBlock anchor)
    {
        anchor = default;
        long anchorId = _selectedSpatialBlocks.Contains(_spatialSelectionAnchor)
            ? _spatialSelectionAnchor
            : _selectedSpatialBlocks.Count > 0 ? _selectedSpatialBlocks.Min() : 0;
        return anchorId != 0
            && Ship.TryGetSpatialBlock(anchorId, out anchor);
    }

    private bool TryGetLegacySelectionAnchor(
        out (int X, int Y, int Z) cell,
        out SpatialBlock anchor)
    {
        cell = default;
        anchor = default;
        if (_selectedBlocks.Count == 0)
            return false;

        cell = _selectedBlocks.Contains(_selectionAnchor)
            ? _selectionAnchor
            : _selectedBlocks
                .OrderBy(block => block.Z)
                .ThenBy(block => block.Y)
                .ThenBy(block => block.X)
                .First();

        return Ship.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out anchor);
    }

        private bool TryGetSpatialTargetFace(
        out BlockInstanceGeometry targetGeometry,
        out Vector3 hitPoint,
        out Vector3 outwardNormal)
    {
        targetGeometry = default;
        hitPoint = default;
        outwardNormal = default;
        if (IsSpatialTargetActive)
        {
            if (_spatialTargetStructure != Ship
                || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
                return false;

            targetGeometry = _spatialTarget.Block.Geometry;
            hitPoint = Vector3.Transform(_spatialTarget.Position, inverseWorld);
            outwardNormal = Vector3.TransformNormal(_spatialTarget.Normal, inverseWorld);
            return outwardNormal.LengthSquared() > 1e-12f;
        }

        if (_targetStructure != Ship
            || !Ship.TryGetLegacySpatialBlock(_target.X, _target.Y, _target.Z, out SpatialBlock legacyTarget))
            return false;

        targetGeometry = legacyTarget.Geometry;
        Vector3 gridCenter = new(
            Ship.Grid.SizeX * 0.5f,
            Ship.Grid.SizeY * 0.5f,
            Ship.Grid.SizeZ * 0.5f);
        hitPoint = _target.Point - gridCenter;
        outwardNormal = _target.Normal;
        return outwardNormal.LengthSquared() > 1e-12f;
    }

    private bool TryCreateSpatialClipboardPlacements(out SpatialBlockPlacement[] placements)
    {
        placements = [];
        if (_spatialClipboard is not { Length: > 0 }
            || !TryGetSpatialTargetFace(
                out BlockInstanceGeometry targetGeometry,
                out Vector3 hitPoint,
                out Vector3 outwardNormal))
            return false;

        SpatialClipboardBlock root = _spatialClipboard[0];
        var placementSettings = new SpatialBlockPlacementSettings(
            _spatialPlacementSnapMode,
            _spatialPlacementGridSize,
            GetSpatialPlacementGridOrigin());
        if (!SpatialBlockPlacementBuilder.TryCreateOnFace(
            root.BlockId,
            targetGeometry,
            hitPoint,
            outwardNormal,
            root.Dimensions,
            placementSettings,
            out SpatialBlockPlacement rootPlacement))
            return false;

        rootPlacement = rootPlacement with { ShapeOverride = root.ShapeOverride };
        Quaternion rootOrientation = rootPlacement.Geometry.Orientation;
        var result = new SpatialBlockPlacement[_spatialClipboard.Length];
        for (int i = 0; i < _spatialClipboard.Length; i++)
        {
            SpatialClipboardBlock block = _spatialClipboard[i];
            Vector3 center = rootPlacement.Geometry.Center
                + Vector3.Transform(block.RelativeCenter, rootOrientation);
            Quaternion orientation = Quaternion.Normalize(rootOrientation * block.RelativeOrientation);
            var geometry = new BlockInstanceGeometry(center, block.Dimensions, orientation);
            result[i] = new SpatialBlockPlacement(block.BlockId, geometry, block.ShapeOverride);
        }

        placements = result;
        return true;
    }

    private bool TryCreateMixedClipboardPlacements(out BlockEdit[] legacyEdits, out SpatialBlockPlacement[] spatialPlacements)
    {
        legacyEdits = [];
        spatialPlacements = [];
        if (_clipboard is not { Length: > 0 } || _spatialClipboard is not { Length: > 0 }
            || _targetStructure != Ship || IsSpatialTargetActive
            || !Ship.Grid.IsInside(_target.X, _target.Y, _target.Z)
            || Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir)
            return false;

        int anchorX = _target.X + (int)_target.Normal.X;
        int anchorY = _target.Y + (int)_target.Normal.Y;
        int anchorZ = _target.Z + (int)_target.Normal.Z;
        if (!Ship.Grid.IsInside(anchorX, anchorY, anchorZ))
            return false;

        legacyEdits = BuildPasteEditsAt(anchorX, anchorY, anchorZ);
        Vector3 anchorCenter = Ship.CellToLocal(anchorX, anchorY, anchorZ);
        var placements = new SpatialBlockPlacement[_spatialClipboard.Length];
        for (int i = 0; i < _spatialClipboard.Length; i++)
        {
            SpatialClipboardBlock block = _spatialClipboard[i];
            var geometry = new BlockInstanceGeometry(
                anchorCenter + block.RelativeCenter,
                block.Dimensions,
                block.RelativeOrientation);
            placements[i] = new SpatialBlockPlacement(block.BlockId, geometry, block.ShapeOverride);
        }

        spatialPlacements = placements;
        return legacyEdits.Length > 0 && spatialPlacements.Length > 0;
    }

    private bool TryGetSpatialMoveOffset(SpatialBlock anchor, out Vector3 offset)
    {
        offset = default;
        if (!TryGetSpatialTargetFace(
            out _,
            out Vector3 hitPoint,
            out Vector3 outwardNormal))
            return false;

        outwardNormal = Vector3.Normalize(outwardNormal);
        Vector3 localNormal = Vector3.Transform(
            outwardNormal, Quaternion.Inverse(anchor.Geometry.Orientation));
        Vector3 half = anchor.Geometry.Dimensions.Value * 0.5f;
        float extent = MathF.Abs(localNormal.X) * half.X
            + MathF.Abs(localNormal.Y) * half.Y
            + MathF.Abs(localNormal.Z) * half.Z;
        Vector3 targetCenter = hitPoint + outwardNormal * extent;
        offset = targetCenter - anchor.Geometry.Center;
        return float.IsFinite(offset.X) && float.IsFinite(offset.Y) && float.IsFinite(offset.Z)
            && offset.LengthSquared() >= 1e-12f;
    }

    private static Vector3 GetRotationAxisVector(BlockRotationAxis axis) => axis switch
    {
        BlockRotationAxis.X => Vector3.UnitX,
        BlockRotationAxis.Y => Vector3.UnitY,
        BlockRotationAxis.Z => Vector3.UnitZ,
        _ => Vector3.UnitZ
    };

    private bool TryGetSpatialPlacementTarget(
        out BlockInstanceGeometry targetGeometry,
        out Vector3 hitPoint,
        out Vector3 outwardNormal,
        out BlockShapeKind supportShape)
    {
        targetGeometry = default;
        hitPoint = default;
        outwardNormal = default;
        supportShape = BlockShapeKind.Box;
        if (Mode != ClientGameMode.Builder)
            return false;

        if (IsSpatialTargetActive)
        {
            if (_spatialTargetStructure != Ship
                || !Matrix4x4.Invert(Ship.WorldMatrix, out Matrix4x4 inverseWorld))
                return false;

            targetGeometry = _spatialTarget.Block.Geometry;
            supportShape = ResolveSpatialShape(_spatialTarget.Block);
            hitPoint = Vector3.Transform(_spatialTarget.Position, inverseWorld);
            outwardNormal = Vector3.TransformNormal(_spatialTarget.Normal, inverseWorld);
            return outwardNormal.LengthSquared() > 1e-12f;
        }

        if (_targetStructure != Ship
            || !Ship.Grid.IsInside(_target.X, _target.Y, _target.Z)
            || Ship.Grid.GetBlock(_target.X, _target.Y, _target.Z).IsAir
            || !Ship.TryGetLegacySpatialBlock(
                _target.X, _target.Y, _target.Z, out SpatialBlock legacyTarget))
            return false;

        targetGeometry = legacyTarget.Geometry;
        supportShape = ResolveSpatialShape(legacyTarget);
        Vector3 gridCenter = new(
            Ship.Grid.SizeX * 0.5f,
            Ship.Grid.SizeY * 0.5f,
            Ship.Grid.SizeZ * 0.5f);
        hitPoint = _target.Point - gridCenter;
        outwardNormal = _target.Normal;
        return outwardNormal.LengthSquared() > 1e-12f;
    }

    private BlockShapeKind ResolveSpatialShape(SpatialBlock block) =>
        block.ShapeOverride ?? _registry.Find(block.Block.Id)?.Shape ?? BlockShapeKind.Box;

    private bool TryCreateSpatialPlacement(out SpatialBlockPlacement placement)
    {
        placement = default;
        if (Mode != ClientGameMode.Builder
            || !SelectedBlock.AllowsSize(_spatialPlacementDimensions)
            || !BlockDimensions.TryCreate(_spatialPlacementDimensions, out BlockDimensions dimensions)
            || !TryGetSpatialPlacementTarget(
                out BlockInstanceGeometry targetGeometry,
                out Vector3 hitPoint,
                out Vector3 outwardNormal,
                out BlockShapeKind supportShape))
            return false;

        Vector3 placementDimensions = _matchSupportSize
            ? targetGeometry.Dimensions.Value
            : dimensions.Value;
        if (!SelectedBlock.AllowsSize(placementDimensions)
            || !BlockDimensions.TryCreate(placementDimensions, out BlockDimensions finalDimensions))
            return false;

        var settings = new SpatialBlockPlacementSettings(
            _spatialPlacementSnapMode,
            _spatialPlacementGridSize,
            GetSpatialPlacementGridOrigin());
        if (!SpatialBlockPlacementBuilder.TryCreateOnFace(
            SelectedBlock.Id, targetGeometry, hitPoint, outwardNormal,
            finalDimensions, settings, out placement))
            return false;

        placement = placement with
        {
            ShapeOverride = _matchShape && supportShape != SelectedBlock.Shape
                ? supportShape
                : null
        };
        return true;
    }

    private bool TryCreateSpatialPlacements(List<SpatialBlockPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        placements.Clear();
        if (!TryCreateSpatialPlacement(out SpatialBlockPlacement original))
            return false;

        placements.Add(original);
        if (!_spatialMirrorEnabled)
            return true;

        BlockShapeKind sourceShape = original.ShapeOverride ?? SelectedBlock.Shape;
        if (!SpatialBlockMirrorBuilder.TryCreateMirror(
            original, sourceShape, _spatialMirrorPlaneNormal, _spatialMirrorPlaneCoordinate,
            out SpatialBlockPlacement mirrored))
            return false;

        BlockShapeKind mirroredShape = SpatialBlockMirrorBuilder.GetMirroredShape(sourceShape);
        if (!SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
            original, sourceShape, mirrored, mirroredShape))
            placements.Add(mirrored);

        return true;
    }

    private Vector3 GetSpatialPlacementGridOrigin() =>
        Ship.TryGetSpatialBlock(Ship.CoreSpatialInstanceId, out SpatialBlock core)
            ? core.Geometry.Center
            : Vector3.Zero;

    private void AddSpatialPlacementGrid(Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (!_spatialPlacementGridVisible
            || Mode != ClientGameMode.Builder
            || ActiveTool != ShipBuilderTool.Place
            || !TryGetSpatialPlacementTarget(
                out BlockInstanceGeometry targetGeometry,
                out _,
                out Vector3 outwardNormal,
                out _))
            return;

        float normalLengthSquared = outwardNormal.LengthSquared();
        if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-12f)
            return;

        Vector3 normal = Vector3.Normalize(outwardNormal);
        bool useGlobalAxes = _spatialPlacementSnapMode is
            SpatialBlockSnapMode.Global or SpatialBlockSnapMode.VoxelGrid;
        Vector3 tangentU;
        Vector3 tangentV;

        if (useGlobalAxes)
        {
            if (!TryGetGlobalPlacementGridBasis(normal, out tangentU, out tangentV))
                return;
        }
        else
        {
            Vector3 localNormal = Vector3.Normalize(Vector3.Transform(
                normal, Quaternion.Inverse(targetGeometry.Orientation)));
            int normalAxis = MathF.Abs(localNormal.X) >= MathF.Abs(localNormal.Y)
                && MathF.Abs(localNormal.X) >= MathF.Abs(localNormal.Z) ? 0
                : MathF.Abs(localNormal.Y) >= MathF.Abs(localNormal.Z) ? 1
                : 2;
            if (MathF.Abs(GetSpatialAxisComponent(localNormal, normalAxis)) < 0.999f)
                return;

            Vector3 localTangent = normalAxis switch
            {
                0 => Vector3.UnitY,
                1 => Vector3.UnitZ,
                _ => Vector3.UnitX
            };
            tangentU = Vector3.Normalize(Vector3.Transform(localTangent, targetGeometry.Orientation));
            tangentV = Vector3.Normalize(Vector3.Cross(normal, tangentU));
        }

        float gridSize = _spatialPlacementGridSize;
        if (!float.IsFinite(gridSize)
            || gridSize < SpatialBlockPlacementSettings.MinimumGridSize
            || gridSize > SpatialBlockPlacementSettings.MaximumGridSize)
            return;

        Vector3 half = targetGeometry.Dimensions.Value * 0.5f;
        float extentU = GetProjectedHalfExtent(half, targetGeometry.Orientation, tangentU);
        float extentV = GetProjectedHalfExtent(half, targetGeometry.Orientation, tangentV);
        float extentNormal = GetProjectedHalfExtent(half, targetGeometry.Orientation, normal);
        Vector3 faceCenter = targetGeometry.Center + normal * (extentNormal + 0.006f);
        Vector3 gridOrigin = useGlobalAxes
            ? GetSpatialPlacementGridOrigin()
            : targetGeometry.Center;
        Vector3 faceRelativeToOrigin = faceCenter - gridOrigin;
        float faceU = Vector3.Dot(faceRelativeToOrigin, tangentU);
        float faceV = Vector3.Dot(faceRelativeToOrigin, tangentV);

        float thickness = Math.Clamp(gridSize * 0.018f, 0.0015f, 0.012f);
        const int maximumLinesPerDirection = 31;

        var basis = new Matrix4x4(
            tangentU.X, tangentU.Y, tangentU.Z, 0f,
            tangentV.X, tangentV.Y, tangentV.Z, 0f,
            normal.X, normal.Y, normal.Z, 0f,
            0f, 0f, 0f, 1f);
        Quaternion lineOrientation = Quaternion.Normalize(
            Quaternion.CreateFromRotationMatrix(basis));

        void AddLineAlongU(float gridCoordinate)
        {
            float offset = gridCoordinate - faceV;
            Vector3 center = faceCenter + tangentV * offset;
            Matrix4x4 model = Matrix4x4.CreateScale(extentU * 2f, thickness, thickness)
                * Matrix4x4.CreateFromQuaternion(lineOrientation)
                * Matrix4x4.CreateTranslation(center)
                * Ship.WorldMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(0.15f, 0.72f, 0.96f, 0.42f),
                LightTint = new Vector4(LightDirection, 1f),
                NormalScale = Vector4.One,
            });
        }

        void AddLineAlongV(float gridCoordinate)
        {
            float offset = gridCoordinate - faceU;
            Vector3 center = faceCenter + tangentU * offset;
            Matrix4x4 model = Matrix4x4.CreateScale(extentV * 2f, thickness, thickness)
                * Matrix4x4.CreateFromQuaternion(lineOrientation)
                * Matrix4x4.CreateRotationZ(MathF.PI / 2f)
                * Matrix4x4.CreateTranslation(center)
                * Ship.WorldMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(0.15f, 0.72f, 0.96f, 0.42f),
                LightTint = new Vector4(LightDirection, 1f),
                NormalScale = Vector4.One,
            });
        }

        void AddLinesAlongU()
        {
            double minimumIndex = Math.Ceiling((faceV - extentV) / gridSize);
            double maximumIndex = Math.Floor((faceV + extentV) / gridSize);
            if (!double.IsFinite(minimumIndex) || !double.IsFinite(maximumIndex)
                || maximumIndex < minimumIndex)
                return;

            double lineCount = maximumIndex - minimumIndex + 1d;
            double stride = Math.Max(1d, Math.Ceiling(lineCount / maximumLinesPerDirection));
            for (double index = minimumIndex; index <= maximumIndex; index += stride)
                AddLineAlongU((float)(index * gridSize));
        }

        void AddLinesAlongV()
        {
            double minimumIndex = Math.Ceiling((faceU - extentU) / gridSize);
            double maximumIndex = Math.Floor((faceU + extentU) / gridSize);
            if (!double.IsFinite(minimumIndex) || !double.IsFinite(maximumIndex)
                || maximumIndex < minimumIndex)
                return;

            double lineCount = maximumIndex - minimumIndex + 1d;
            double stride = Math.Max(1d, Math.Ceiling(lineCount / maximumLinesPerDirection));
            for (double index = minimumIndex; index <= maximumIndex; index += stride)
                AddLineAlongV((float)(index * gridSize));
        }

        AddLinesAlongU();
        AddLinesAlongV();
    }

    private static bool TryGetGlobalPlacementGridBasis(
        Vector3 normal,
        out Vector3 tangentU,
        out Vector3 tangentV)
    {
        tangentU = default;
        tangentV = default;
        Vector3 normalized = Vector3.Normalize(normal);
        Vector3 reference = Vector3.UnitX;
        float smallestAlignment = MathF.Abs(Vector3.Dot(reference, normalized));
        float alignmentY = MathF.Abs(Vector3.Dot(Vector3.UnitY, normalized));
        if (alignmentY < smallestAlignment)
        {
            reference = Vector3.UnitY;
            smallestAlignment = alignmentY;
        }
        float alignmentZ = MathF.Abs(Vector3.Dot(Vector3.UnitZ, normalized));
        if (alignmentZ < smallestAlignment)
            reference = Vector3.UnitZ;

        Vector3 projected = reference - normalized * Vector3.Dot(reference, normalized);
        if (projected.LengthSquared() < 1e-10f)
            return false;

        tangentU = Vector3.Normalize(projected);
        tangentV = Vector3.Normalize(Vector3.Cross(normalized, tangentU));
        return true;
    }

    private static float GetProjectedHalfExtent(
        Vector3 halfDimensions,
        Quaternion orientation,
        Vector3 axis)
    {
        Vector3 blockX = Vector3.Transform(Vector3.UnitX, orientation);
        Vector3 blockY = Vector3.Transform(Vector3.UnitY, orientation);
        Vector3 blockZ = Vector3.Transform(Vector3.UnitZ, orientation);
        return halfDimensions.X * MathF.Abs(Vector3.Dot(axis, blockX))
            + halfDimensions.Y * MathF.Abs(Vector3.Dot(axis, blockY))
            + halfDimensions.Z * MathF.Abs(Vector3.Dot(axis, blockZ));
    }

    private static float GetSpatialAxisComponent(Vector3 value, int axis) => axis switch
    {
        0 => value.X,
        1 => value.Y,
        _ => value.Z
    };

    private void PlaceSpatialBlockAtCursor()
    {
        if (!TryCreateSpatialPlacements(_spatialPlacementBuffer))
        {
            Console.WriteLine("Не удалось построить блок или его зеркальную копию: проверь наведение, плоскость и размеры.");
            return;
        }

        if (_networkClient is not null)
        {
            if (!_networkClient.SendPlaceSpatialBlocks(_spatialPlacementBuffer))
                Console.WriteLine("Не удалось отправить пакет размещения на сервер.");
            else
                Console.WriteLine(
                    $"Отправлено размещение блока {SelectedBlock.Name}: {_spatialPlacementBuffer.Count} шт., "
                    + $"размер {FormatDimensions(_spatialPlacementDimensions)} м.");
            return;
        }

        long[] instanceIds = [];
        if (!Ship.TryExecuteBuilderEdit(() => Ship.TryPlaceSpatialBlocks(_spatialPlacementBuffer, out instanceIds)))
        {
            Console.WriteLine("Размещение отклонено: проверь пересечения обеих копий и их соединение с ядром.");
            return;
        }

        _selectedBlocks.Clear();
        _selectedSpatialBlocks.Clear();
        foreach (long instanceId in instanceIds)
            _selectedSpatialBlocks.Add(instanceId);

        PrintStats();
    }

    private bool TryGetSingleSelectedSpatialBlock(out SpatialBlock block)
    {
        block = default;
        if (_selectedBlocks.Count != 0
            || _selectedSpatialBlocks.Count != 1)
            return false;

        long instanceId = _selectedSpatialBlocks.First();
        return Ship.TryGetSpatialBlock(instanceId, out block);
    }

    private bool RegistryCanResize(ushort blockId)
    {
        BlockDefinition? definition = _registry.Find(blockId);
        return definition is not null && definition.CanResize;
    }

    private static string FormatDimensions(Vector3 dimensions) =>
        $"{dimensions.X:0.##} × {dimensions.Y:0.##} × {dimensions.Z:0.##}";

    private void SetMode(ClientGameMode mode)
    {
        if (Mode == mode || _pendingModeChange.HasValue)
            return;

        if (mode == ClientGameMode.Gameplay
            && (_blueprintPreviewPending || _blueprintPreviewStructure is not null))
        {
            _blueprintStatus = _blueprintPreviewPending
                ? "Дождитесь завершения предпросмотра или отмените его перед выходом из верфи."
                : "Сначала отмените предпросмотр или примените чертёж в автономной верфи.";
            return;
        }

        if (_networkClient is not null)
        {
            // Не переключаем локальный режим до подтверждения сервера. Иначе при отказе
            // публикации клиент показывает пустой игровой корабль, хотя сервер остался в Builder.
            if (!_networkClient.SendModeChange(mode))
            {
                Console.WriteLine("Не удалось отправить переключение пространства на сервер.");
                return;
            }

            _pendingModeChange = mode;
            Console.WriteLine("Ожидание подтверждения сервера о смене пространства...");
            return;
        }

        // В автономном режиме нет сервера, который перенесёт постройку между мирами.
        if (mode == ClientGameMode.Gameplay && !_gameplayShip.TryReplaceContentsFrom(_builderShip))
        {
            Console.WriteLine("Запуск отклонён: корабль должен содержать ядро и все блоки должны быть связаны с ним.");
            return;
        }

        ApplyModeLocally(mode);
    }

    private void ApplyModeLocally(ClientGameMode mode)
    {
        Mode = mode;
        Ship = mode == ClientGameMode.Builder ? _builderShip : _gameplayShip;
        if (mode == ClientGameMode.Builder)
        {
            Ship.Transform.Position = Vector3.Zero;
            Ship.Transform.Rotation = Quaternion.Identity;
        }

        RefreshActiveStructures();
        CancelSpatialMoveGizmo();
        CancelSpatialScaleGizmo();
        CancelSpatialRotationGizmo();
        CancelLegacyMoveGizmo();
        CancelLegacyRotationGizmo();
        _selectedBlocks.Clear();
        _selectedSpatialBlocks.Clear();
        _spatialGhostPreview = null;
        _clipboard = null;
        _targetStructure = null;
        _spatialTargetStructure = null;

        Console.WriteLine(mode == ClientGameMode.Builder
            ? "Личное пространство строительства: курсор свободен, урон отключён."
            : "Игровой мир: свободный курсор задаёт мировой прицел; камера догоняет его, корпус доворачивается автоматически.");
    }

    private void RefreshActiveStructures()
    {
        _structures.Clear();
        _structures.Add(Ship);
        if (_networkClient is null && Mode == ClientGameMode.Gameplay)
            _structures.Add(Drone);
    }

    private void MineAsteroidAtAim()
    {
        if (_networkClient is null)
        {
            SetCombatFeedback("ДОБЫЧА ДОСТУПНА В СЕТЕВОМ ИГРОВОМ МИРЕ", accepted: false, durationSeconds: 3f);
            return;
        }

        Vector3 direction = _interactionRayDirection;
        float directionLengthSquared = direction.LengthSquared();
        if (!float.IsFinite(directionLengthSquared) || directionLengthSquared < 1e-8f)
        {
            SetCombatFeedback("НЕКОРРЕКТНОЕ НАПРАВЛЕНИЕ ПРИЦЕЛА", accepted: false, durationSeconds: 3f);
            return;
        }

        direction = Vector3.Normalize(direction);
        const float maximumAimDistance = 80f;
        long targetId = 0;
        float bestProjection = float.PositiveInfinity;
        foreach (EntityTransformInterpolator entity in _networkEntities.Values)
        {
            EntityTransformState state = entity.Current;
            if (!string.Equals(state.PrototypeId, "asteroid_small", StringComparison.Ordinal))
                continue;

            Vector3 offset = state.Position.ToVector3() - _interactionRayOrigin;
            float projection = Vector3.Dot(offset, direction);
            if (!float.IsFinite(projection) || projection <= 0f || projection > maximumAimDistance
                || projection >= bestProjection)
            {
                continue;
            }

            Vector3 closestPoint = _interactionRayOrigin + direction * projection;
            float scale = Math.Max(Math.Abs(state.Scale.X), Math.Max(Math.Abs(state.Scale.Y), Math.Abs(state.Scale.Z)));
            float hitRadius = Math.Clamp(scale * 1.8f + 0.5f, 1.5f, 4f);
            if (Vector3.DistanceSquared(closestPoint, state.Position.ToVector3()) > hitRadius * hitRadius)
                continue;

            targetId = state.EntityId;
            bestProjection = projection;
        }

        if (targetId == 0)
        {
            SetCombatFeedback("АСТЕРОИД НЕ ПОПАЛ В ПРИЦЕЛ — НАВЕДИТЕСЬ НА КАМЕНЬ И НАЖМИТЕ E", accepted: false, durationSeconds: 3f);
            return;
        }

        if (_networkClient.SendMineAsteroid(targetId, out long requestId))
        {
            _pendingMiningRequests.Add(requestId);
            SetCombatFeedback("ЗАПРОС ДОБЫЧИ ОТПРАВЛЕН — ОЖИДАНИЕ СЕРВЕРА", accepted: true, durationSeconds: 2f);
        }
        else
        {
            SetCombatFeedback("НЕ УДАЛОСЬ ОТПРАВИТЬ ЗАПРОС ДОБЫЧИ", accepted: false, durationSeconds: 3f);
        }
    }

    private bool TryFindOutpostAtAim(out long stationEntityId)
    {
        stationEntityId = 0;
        Vector3 direction = _interactionRayDirection;
        float directionLengthSquared = direction.LengthSquared();
        if (!float.IsFinite(directionLengthSquared) || directionLengthSquared < 1e-8f)
            return false;

        direction = Vector3.Normalize(direction);
        const float maximumAimDistance = 80f;
        float bestProjection = float.PositiveInfinity;
        foreach (EntityTransformInterpolator entity in _networkEntities.Values)
        {
            EntityTransformState state = entity.Current;
            if (!string.Equals(state.PrototypeId, "station_mining_outpost", StringComparison.Ordinal))
                continue;

            Vector3 offset = state.Position.ToVector3() - _interactionRayOrigin;
            float projection = Vector3.Dot(offset, direction);
            if (!float.IsFinite(projection) || projection <= 0f || projection > maximumAimDistance
                || projection >= bestProjection)
            {
                continue;
            }

            Vector3 closestPoint = _interactionRayOrigin + direction * projection;
            float scale = Math.Max(Math.Abs(state.Scale.X), Math.Max(Math.Abs(state.Scale.Y), Math.Abs(state.Scale.Z)));
            float hitRadius = Math.Clamp(scale * 0.9f, 4f, 10f);
            if (Vector3.DistanceSquared(closestPoint, state.Position.ToVector3()) > hitRadius * hitRadius)
                continue;

            stationEntityId = state.EntityId;
            bestProjection = projection;
        }

        return stationEntityId > 0;
    }

    private void TransferCargoToStationAtAim()
    {
        if (_networkClient is null)
        {
            SetCombatFeedback("ДОСТАВКА РЕСУРСОВ ДОСТУПНА В СЕТЕВОМ ИГРОВОМ МИРЕ", accepted: false, durationSeconds: 3f);
            return;
        }

        if (CargoUsedCapacity <= 0)
        {
            SetCombatFeedback("ТРЮМ ПУСТ — СНАЧАЛА ДОБУДЬТЕ РЕСУРСЫ", accepted: false, durationSeconds: 3f);
            return;
        }

        if (!TryFindOutpostAtAim(out long targetId))
        {
            SetCombatFeedback("СТАНЦИЯ НЕ ПОПАЛА В ПРИЦЕЛ — НАВЕДИТЕСЬ НА OUTPOST И НАЖМИТЕ G",
                accepted: false, durationSeconds: 3f);
            return;
        }

        if (_networkClient.SendCargoToStation(targetId, out long requestId))
        {
            _pendingStationTransferRequests.Add(requestId);
            SetCombatFeedback("ЗАПРОС ДОСТАВКИ ОТПРАВЛЕН — ОЖИДАНИЕ СЕРВЕРА",
                accepted: true, durationSeconds: 2f);
        }
        else
        {
            SetCombatFeedback("НЕ УДАЛОСЬ ОТПРАВИТЬ ЗАПРОС ДОСТАВКИ",
                accepted: false, durationSeconds: 3f);
        }
    }

    private void RepairShipAtStationAtAim()
    {
        if (_networkClient is null)
        {
            SetCombatFeedback("РЕМОНТ ДОСТУПЕН В СЕТЕВОМ ИГРОВОМ МИРЕ", accepted: false, durationSeconds: 3f);
            return;
        }

        if (!TryFindOutpostAtAim(out long stationId))
        {
            SetCombatFeedback("СТАНЦИЯ НЕ ПОПАЛА В ПРИЦЕЛ — НАВЕДИТЕСЬ НА OUTPOST И НАЖМИТЕ H",
                accepted: false, durationSeconds: 3f);
            return;
        }

        if (_networkClient.SendRepairShipAtStation(stationId, out long requestId))
        {
            _pendingStationRepairRequests.Add(requestId);
            SetCombatFeedback("ЗАПРОС РЕМОНТА ОТПРАВЛЕН — ОЖИДАНИЕ СЕРВЕРА",
                accepted: true, durationSeconds: 2f);
        }
        else
        {
            SetCombatFeedback("НЕ УДАЛОСЬ ОТПРАВИТЬ ЗАПРОС РЕМОНТА",
                accepted: false, durationSeconds: 3f);
        }
    }

    private void Fire()
    {
        // В сетевом режиме цель выбирает сервер среди всех кораблей текущего сектора.
        // Клиент отправляет только направление прицела; наличие цели и попадание не доверяются клиенту.
        if (_networkClient is not null)
        {
            if (Mode == ClientGameMode.Gameplay)
            {
                if (_networkClient.SendDamage(
                        _interactionRayOrigin, _interactionRayDirection, _activeWeaponGroup, out long requestId))
                {
                    _pendingWeaponRequests.Add(requestId);
                    SetCombatFeedback("ВЫСТРЕЛ ОТПРАВЛЕН — ОЖИДАНИЕ ОТВЕТА СЕРВЕРА", accepted: true, durationSeconds: 2f);
                }
                else
                {
                    SetCombatFeedback("ВЫСТРЕЛ НЕ ОТПРАВЛЕН: ОЧЕРЕДЬ СЕТИ НЕДОСТУПНА", accepted: false, durationSeconds: 3f);
                    Console.WriteLine("Не удалось отправить выстрел серверу.");
                }
            }
            return;
        }

        if (IsSpatialTargetActive)
        {
            SetCombatFeedback("ПОПАДАНИЕ В OBB-БЛОКИ В ЛОКАЛЬНОМ РЕЖИМЕ ПОКА НЕ ПОДДЕРЖИВАЕТСЯ", accepted: false, durationSeconds: 3f);
            Console.WriteLine("Попадание в свободный spatial-блок пока не поддерживает локальное боевое повреждение.");
            return;
        }

        if (_targetStructure is null)
        {
            SetCombatFeedback("ПРОМАХ: ЦЕЛЬ НЕ ОБНАРУЖЕНА", accepted: false, durationSeconds: 2.5f);
            return;
        }

        var structure = _targetStructure;
        var hit = _target;
        var definition = _registry.Find(hit.Block.Id);
        string blockName = definition?.Name ?? "блок";

        var outcome = GameShared.Systems.BlockConnectivitySystem.DamageBlockFromRay(
            structure, _interactionRayOrigin, _interactionRayDirection, Reach, ShotDamage, out var damagedHit);
        if (outcome != DamageOutcome.None)
            hit = damagedHit;

        switch (outcome)
        {
            case DamageOutcome.Damaged:
                int left = structure.Grid.GetBlock(hit.X, hit.Y, hit.Z).Health;
                SetCombatFeedback($"ПОПАДАНИЕ: {blockName} — {left}/{definition?.MaxHealth ?? 0} HP", accepted: true, durationSeconds: 3f);
                Console.WriteLine($"Попадание: {structure.Name}, {blockName}: {left}/{definition?.MaxHealth}");
                break;
            case DamageOutcome.Destroyed:
                SetCombatFeedback($"БЛОК УНИЧТОЖЕН: {blockName}", accepted: true, durationSeconds: 3f);
                Console.WriteLine($"Уничтожен блок: {structure.Name}, {blockName}");
                if (structure.IsDestroyed)
                {
                    SetCombatFeedback("ЯДРО УНИЧТОЖЕНО — КОРАБЛЬ ПОТЕРЯН", accepted: false, durationSeconds: 8f);
                    Console.WriteLine($"{structure.Name} разрушен: мостик уничтожен");
                }
                break;
            case DamageOutcome.None:
                SetCombatFeedback("ПРОМАХ: В ЦЕЛИ НЕТ ПОВРЕЖДАЕМОГО БЛОКА", accepted: false, durationSeconds: 2.5f);
                break;
        }

        if (structure == Ship && outcome != DamageOutcome.None)
            PrintStats();
    }

    public bool SendChatMessage(string text)
    {
        if (_networkClient is null || !_networkClient.SendChatMessage(text, out long requestId))
        {
            AppendChatLine(DateTimeOffset.UtcNow, "SERVER", "Не удалось отправить сообщение. Проверьте текст и подключение.");
            return false;
        }

        _pendingChatRequests.Add(requestId);
        return true;
    }

    private void AppendChatLine(DateTimeOffset sentAtUtc, string senderName, string text)
    {
        if (_chatHistory.Count >= 80)
            _chatHistory.RemoveAt(0);

        _chatHistory.Add(new ChatLine(sentAtUtc, senderName, text));
    }

    private void SetCombatFeedback(string message, bool accepted, float durationSeconds)
    {
        _combatFeedbackText = message;
        _combatFeedbackAccepted = accepted;
        _combatFeedbackTimer = Math.Clamp(durationSeconds, 0.1f, 15f);
    }

    private void PrintStats()
    {
        var s = Ship.Stats;
        Console.WriteLine(
            $"Блоков: {s.BlockCount}, масса: {s.TotalMass:F1}, " +
            $"центр масс: ({s.CenterOfMass.X:F2}; {s.CenterOfMass.Y:F2}; {s.CenterOfMass.Z:F2}), " +
            $"прочность: {s.TotalHealth}/{s.MaxHealth}, не связано с мостиком: {s.DisconnectedCount}");
    }

    /// <summary>Дрон: тоже структура из блоков (корпус, две панели из корпуса, орудие спереди).</summary>
    private void BuildDrone()
    {
        int cx = Drone.Core.X, cy = Drone.Core.Y, cz = Drone.Core.Z;

        for (int x = cx - 3; x <= cx + 3; x++)
        {
            if ((x, cy, cz) != Drone.Core)
                Drone.PlaceBlockAt(x, cy, cz, HullPrototype);
        }

        Drone.PlaceBlockAt(cx, cy, cz - 1, WeaponPrototype);
        Drone.PlaceBlockAt(cx, cy, cz + 1, EnginePrototype);
    }
}
