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

namespace Starforge.Client;

/// <summary>
/// Данные одного вызова отрисовки. Передаются шейдеру через push constants, размер ровно 96 байт.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrawItem
{
    /// <summary>Model * View * Projection (порядок для векторов-строк, как в System.Numerics).</summary>
    public Matrix4x4 Mvp;

    /// <summary>Цвет объекта (RGBA).</summary>
    public Vector4 Color;

    /// <summary>XYZ: направление на свет в системе координат объекта. W: сила подсветки от 0 до 1.</summary>
    public Vector4 LightTint;

    /// <summary>0 draws the shared cube; 1/2 draw cached adaptive meshes for Ship/Drone.</summary>
    public int MeshId;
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
    private readonly List<BlockStructure> _structures = [];
    private readonly Mesh _cube = Mesh.CreateCube(1f);
    private readonly TcpGameClient? _networkClient;
    private long _worldRevision = -1;
    private long _entityRevision = -1;
    private readonly Dictionary<long, EntityTransformInterpolator> _networkEntities = [];
    private readonly Dictionary<int, (long Revision, Mesh? Mesh)> _adaptiveMeshCache = [];
    private ShipControlState? _lastSentShipInput;

    private float _droneAngle;
    private float _inspectAngle;
    private bool _inspect;

    private BlockStructure? _targetStructure;
    private BlockRaycastHit _target;

    public ShipBuilderScene(BlockRegistry registry, TcpGameClient? networkClient = null)
    {
        _registry = registry;
        _networkClient = networkClient;
        if (registry.Buildable.Count == 0)
            throw new InvalidOperationException("Нет ни одного блока, доступного для стройки (buildable: true).");

        Ship = StarterShipFactory.Create(registry);
        Drone = new BlockStructure("Дрон", 9, 3, 5, registry);
        Camera = new FreeCamera { Position = new Vector3(0f, 5f, 18f), Pitch = -0.25f };
        SelectedBlock = registry.Buildable[0];

        BuildDrone();

        _structures.Add(Ship);
        _structures.Add(Drone);

        Ship.Parameters.Set("Название", ParameterValue.Text("Первый корабль"));
        Drone.Parameters.Set("OrbitSpeed", ParameterValue.Number(0.3)); // параметр задаётся после создания объекта
        PrintStats();

        if (_networkClient is not null)
            Console.WriteLine("Управление кораблём: I/K — тяга, J/L — рыскание, стрелки — тангаж, Q/E — крен.");
    }

    public BlockStructure Ship { get; }

    /// <summary>Дрон: ещё одна структура из блоков. Он тоже собран из блоков, и по нему можно стрелять.</summary>
    public BlockStructure Drone { get; }

    public FreeCamera Camera { get; }

    /// <summary>Тип блока, который ставится правой кнопкой мыши.</summary>
    public BlockDefinition SelectedBlock { get; private set; }

    public int CubeIndexCount => _cube.IndexCount;

    /// <summary>Gets a cached combined adaptive mesh and its source geometry revision.</summary>
    public Mesh? GetAdaptiveMesh(int meshId, out long revision)
    {
        BlockStructure structure = meshId switch
        {
            1 => Ship,
            2 => Drone,
            _ => throw new ArgumentOutOfRangeException(nameof(meshId)),
        };

        revision = structure.GeometryRevision;
        if (_adaptiveMeshCache.TryGetValue(meshId, out var cached) && cached.Revision == revision)
            return cached.Mesh;

        Mesh? mesh = AdaptiveVoxelMeshBuilder.BuildStructure(structure);
        _adaptiveMeshCache[meshId] = (revision, mesh);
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
    public void Update(InputState input, float deltaSeconds)
    {
        foreach (EntityTransformInterpolator entity in _networkEntities.Values)
            entity.Advance(deltaSeconds);

        ApplyNetworkMessages();

        if (_networkClient is not null)
        {
            ShipControlState shipInput = input.GetShipControlState();
            if (_lastSentShipInput != shipInput)
            {
                _networkClient.SendShipInput(shipInput);
                _lastSentShipInput = shipInput;
            }
        }

        var (mouseX, mouseY) = input.ConsumeMouseDelta();
        Camera.Rotate(mouseX, mouseY);
        Camera.Move(input.GetMoveDirection(), deltaSeconds);

        // Цифры 1-9 выбирают тип блока из списка доступных для стройки.
        int selection = input.ConsumeBlockSelection();
        if (selection >= 1 && selection <= _registry.Buildable.Count)
        {
            SelectedBlock = _registry.Buildable[selection - 1];
            Console.WriteLine($"Выбран блок: {SelectedBlock.Name}");
        }

        if (input.ConsumeToggleInspect())
        {
            _inspect = !_inspect;
            Console.WriteLine(_inspect ? "Осмотр: корабль вращается" : "Осмотр выключен");
        }

        if (_inspect && _networkClient is null)
        {
            _inspectAngle += 0.5f * deltaSeconds;
            Ship.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _inspectAngle);
        }

        // Что находится под прицелом: ближайший блок среди всех структур.
        FindTarget();

        // В сетевом режиме клиент только отправляет команды; локальное состояние меняется
        // исключительно после получения снимка, сформированного авторитетным сервером.
        if (input.ConsumeRemoveClick() && _targetStructure == Ship)
        {
            if (_networkClient is not null)
                _networkClient.SendRemove(Camera.Position, Camera.Forward);
            else if (GameShared.Systems.BlockConnectivitySystem.TryRemove(
                Ship, Camera.Position, Camera.Forward, Reach, out _))
                PrintStats();
        }

        if (input.ConsumePlaceClick() && _targetStructure == Ship)
        {
            if (_networkClient is not null)
                _networkClient.SendPlace(Camera.Position, Camera.Forward, SelectedBlock.Id);
            else if (GameShared.Systems.BlockConnectivitySystem.TryPlace(
                Ship, Camera.Position, Camera.Forward, Reach, SelectedBlock.Id, out _))
                PrintStats();
        }

        // Выстрел бьёт по ближайшему блоку любой структуры, в том числе по своему кораблю.
        if (input.ConsumeFire())
            Fire();

        FindTarget();
    }

    private void ApplyNetworkMessages()
    {
        if (_networkClient is null)
            return;

        while (_networkClient.TryDequeueMessage(out var message))
        {
            if (message.Type == NetworkMessageTypes.ConnectionClosed)
            {
                Console.WriteLine(message.Message);
                continue;
            }

            if (message.Type == NetworkMessageTypes.CommandResult)
            {
                Console.WriteLine(message.Accepted
                    ? $"Сервер: {message.Message}"
                    : $"Команда отклонена: {message.Message}");
                continue;
            }

            if (message.Type == NetworkMessageTypes.EntitySnapshot)
            {
                if (message.Entities is null || message.EntityRevision <= _entityRevision)
                    continue;

                _networkEntities.Clear();
                foreach (EntityTransformState state in message.Entities)
                {
                    if (!state.IsValid)
                        continue;

                    _networkEntities[state.EntityId] = new EntityTransformInterpolator(state);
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
                        _networkEntities.Remove(entityId);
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

                _entityRevision = message.EntityRevision;
                continue;
            }

            if (message.Blocks is null || message.Revision <= _worldRevision)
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
            _worldRevision = message.Revision;
            PrintStats();
        }
    }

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
            AddStructure(structure, viewProjection, items);

        // ECS-сущности пока отображаются простыми кубами-прокси; их Transform приходит от сервера.
        foreach (EntityTransformInterpolator interpolator in _networkEntities.Values)
        {
            EntityTransformState state = interpolator.Current;
            var model = Matrix4x4.CreateScale(state.Scale.ToVector3())
                * Matrix4x4.CreateFromQuaternion(state.Rotation.ToQuaternion())
                * Matrix4x4.CreateTranslation(state.Position.ToVector3());

            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(0.2f, 0.75f, 1f, 1f),
                LightTint = new Vector4(LightDirection, 0.25f),
            });
        }

        // Точка прицела: маленький белый куб перед камерой.
        var crosshair = Matrix4x4.CreateScale(0.004f)
            * Matrix4x4.CreateTranslation(Camera.Position + Camera.Forward * 0.5f);
        items.Add(new DrawItem
        {
            Mvp = crosshair * viewProjection,
            Color = Vector4.One,
            LightTint = new Vector4(LightDirection, 1f),
        });
    }

    /// <summary>
    /// Рисует все блоки структуры. Цвет берётся из прототипа блока, а яркость зависит от оставшегося здоровья:
    /// повреждённый блок темнее. Положение блока считается в системе структуры и переводится в мир её матрицей.
    /// </summary>
    private void AddStructure(BlockStructure structure, Matrix4x4 viewProjection, List<DrawItem> items)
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
            if (definition is null || IsFullyEnclosed(structure, x, y, z))
                continue;

            // Damaged blocks are rendered from their adaptive surface mesh below, not as full cubes.
            if (structure.TryGetAdaptiveBlock(x, y, z, out _))
                continue;

            float healthFraction = Math.Clamp(block.Health / (float)definition.MaxHealth, 0f, 1f);
            float brightness = 0.4f + 0.6f * healthFraction;

            // Подсветка: блок под прицелом светлеет сильнее, блок без связи с мостиком слегка выбелен.
            float tint = 0f;
            if (!structure.IsConnected(x, y, z))
                tint = 0.55f;
            if (structure == _targetStructure && _target.X == x && _target.Y == y && _target.Z == z)
                tint = 0.45f;

            var model = Matrix4x4.CreateTranslation(structure.CellToLocal(x, y, z)) * structureMatrix;
            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = new Vector4(definition.Color * brightness, 1f),
                LightTint = new Vector4(lightInStructure, tint),
            });
        }

        int meshId = structure == Ship ? 1 : structure == Drone ? 2 : 0;
        if (meshId != 0 && GetAdaptiveMesh(meshId, out _) is not null)
        {
            var gridOrigin = Matrix4x4.CreateTranslation(
                -grid.SizeX * 0.5f, -grid.SizeY * 0.5f, -grid.SizeZ * 0.5f);
            items.Add(new DrawItem
            {
                Mvp = gridOrigin * structureMatrix * viewProjection,
                Color = new Vector4(0.62f, 0.66f, 0.72f, 1f),
                LightTint = new Vector4(lightInStructure, 0.08f),
                MeshId = meshId,
            });
        }
    }

    private static bool IsFullyEnclosed(BlockStructure structure, int x, int y, int z)
    {
        var grid = structure.Grid;
        return !grid.GetBlock(x + 1, y, z).IsAir && !grid.GetBlock(x - 1, y, z).IsAir &&
               !grid.GetBlock(x, y + 1, z).IsAir && !grid.GetBlock(x, y - 1, z).IsAir &&
               !grid.GetBlock(x, y, z + 1).IsAir && !grid.GetBlock(x, y, z - 1).IsAir;
    }

    /// <summary>Ищет ближайший к камере блок среди всех структур.</summary>
    private void FindTarget()
    {
        _targetStructure = null;
        _target = default;

        foreach (var structure in _structures)
        {
            if (structure.Raycast(Camera.Position, Camera.Forward, Reach, out var hit)
                && (_targetStructure is null || hit.Distance < _target.Distance))
            {
                _targetStructure = structure;
                _target = hit;
            }
        }
    }

    private void Fire()
    {
        if (_targetStructure is null)
            return;

        var structure = _targetStructure;
        var hit = _target;
        // В сетевом режиме повреждение собственного корабля также должно быть серверным.
        // Команды урона появятся отдельным этапом; не допускаем локального расхождения состояния.
        if (_networkClient is not null && structure == Ship)
            return;
        var definition = _registry.Find(hit.Block.Id);
        string blockName = definition?.Name ?? "блок";

        var outcome = GameShared.Systems.BlockConnectivitySystem.DamageBlockFromRay(
            structure, Camera.Position, Camera.Forward, Reach, ShotDamage, out hit);
        switch (outcome)
        {
            case DamageOutcome.Damaged:
                int left = structure.Grid.GetBlock(hit.X, hit.Y, hit.Z).Health;
                Console.WriteLine($"Попадание: {structure.Name}, {blockName}: {left}/{definition?.MaxHealth}");
                break;
            case DamageOutcome.Destroyed:
                Console.WriteLine($"Уничтожен блок: {structure.Name}, {blockName}");
                if (structure.IsDestroyed)
                    Console.WriteLine($"{structure.Name} разрушен: мостик уничтожен");
                break;
        }

        if (structure == Ship && outcome != DamageOutcome.None)
            PrintStats();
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
