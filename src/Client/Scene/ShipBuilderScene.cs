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

    private float _droneAngle;
    private float _inspectAngle;
    private bool _inspect;

    private BlockStructure? _targetStructure;
    private BlockRaycastHit _target;

    public ShipBuilderScene(BlockRegistry registry)
    {
        _registry = registry;
        if (registry.Buildable.Count == 0)
            throw new InvalidOperationException("Нет ни одного блока, доступного для стройки (buildable: true).");

        Ship = new Ship("Корабль", 21, 13, 31, registry);
        Drone = new BlockStructure("Дрон", 9, 3, 5, registry);
        Camera = new FreeCamera { Position = new Vector3(0f, 5f, 18f), Pitch = -0.25f };
        SelectedBlock = registry.Buildable[0];

        BuildStarterShip();
        BuildDrone();

        _structures.Add(Ship);
        _structures.Add(Drone);

        Ship.Parameters.Set("Название", ParameterValue.Text("Первый корабль"));
        Drone.Parameters.Set("OrbitSpeed", ParameterValue.Number(0.3)); // параметр задаётся после создания объекта
        PrintStats();
    }

    public Ship Ship { get; }

    /// <summary>Дрон: ещё одна структура из блоков. Он тоже собран из блоков, и по нему можно стрелять.</summary>
    public BlockStructure Drone { get; }

    public FreeCamera Camera { get; }

    /// <summary>Тип блока, который ставится правой кнопкой мыши.</summary>
    public BlockDefinition SelectedBlock { get; private set; }

    public int CubeIndexCount => _cube.IndexCount;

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

        if (_inspect)
        {
            _inspectAngle += 0.5f * deltaSeconds;
            Ship.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _inspectAngle);
        }

        // Что находится под прицелом: ближайший блок среди всех структур.
        FindTarget();

        // Стройка работает только с кораблём игрока.
        if (input.ConsumeRemoveClick() && _targetStructure == Ship
            && GameShared.Systems.BlockConnectivitySystem.TryRemove(Ship, Camera.Position, Camera.Forward, Reach, out _))
            PrintStats();

        if (input.ConsumePlaceClick() && _targetStructure == Ship
            && GameShared.Systems.BlockConnectivitySystem.TryPlace(Ship, Camera.Position, Camera.Forward, Reach, SelectedBlock.Id, out _))
            PrintStats();

        // Выстрел бьёт по ближайшему блоку любой структуры, в том числе по своему кораблю.
        if (input.ConsumeFire())
            Fire();

        FindTarget();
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
        var definition = _registry.Find(hit.Block.Id);
        string blockName = definition?.Name ?? "блок";

        var outcome = GameShared.Systems.BlockConnectivitySystem.DamageBlock(structure, hit.X, hit.Y, hit.Z, ShotDamage);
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

    /// <summary>Небольшой стартовый корабль: корпус, мостик в центре, реактор, двигатели сзади, орудия спереди.</summary>
    private void BuildStarterShip()
    {
        int cx = Ship.Core.X, cy = Ship.Core.Y, cz = Ship.Core.Z;

        // Корпус 3x1x7 вдоль оси Z; нос корабля направлен в сторону -Z. Центральная ячейка занята мостиком.
        for (int z = cz - 3; z <= cz + 3; z++)
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            if ((x, cy, z) != Ship.Core)
                Ship.PlaceBlockAt(x, cy, z, HullPrototype);
        }

        // Крылья.
        for (int z = cz; z <= cz + 1; z++)
        for (int dx = 2; dx <= 3; dx++)
        {
            Ship.PlaceBlockAt(cx - dx, cy, z, HullPrototype);
            Ship.PlaceBlockAt(cx + dx, cy, z, HullPrototype);
        }

        // Реактор над мостиком, двигатели в корме, орудия в носу.
        Ship.PlaceBlockAt(cx, cy + 1, cz + 1, ReactorPrototype);
        for (int x = cx - 1; x <= cx + 1; x++)
            Ship.PlaceBlockAt(x, cy, cz + 4, EnginePrototype);
        Ship.PlaceBlockAt(cx - 1, cy, cz - 4, WeaponPrototype);
        Ship.PlaceBlockAt(cx + 1, cy, cz - 4, WeaponPrototype);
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
