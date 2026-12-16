using System.Numerics;
using System.Runtime.InteropServices;
using Engine;
using Engine.Camera;
using Engine.Parameters;
using Engine.Rendering;
using Engine.Scene;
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
/// Песочница: мир блоков, свободная камера, один составной объект и правила редактирования.
/// Знает только о Engine и System.Numerics, окна и Vulkan здесь нет.
/// </summary>
public sealed class SandboxScene
{
    private const float Reach = 8f;

    // Направление НА источник света (в мировых координатах).
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));

    // Цвета блоков. Индекс равен Id блока, Id 0 это воздух и не рисуется.
    private static readonly Vector4[] Palette =
    [
        default,
        new(0.35f, 0.65f, 0.30f, 1f), // 1 трава
        new(0.55f, 0.55f, 0.58f, 1f), // 2 камень
        new(0.60f, 0.40f, 0.20f, 1f), // 3 дерево
        new(0.85f, 0.80f, 0.50f, 1f), // 4 песок
        new(0.80f, 0.25f, 0.25f, 1f), // 5 красный блок
    ];

    private readonly CompositeObject _spinner;
    private readonly Mesh _cube = Mesh.CreateCube(1f);
    private float _spinAngle;

    private BlockRaycastHit _target;
    private bool _hasTarget;

    public SandboxScene()
    {
        World = new BlockWorld(32, 16, 32);
        Sandbox = new BlockSandbox(World);
        Camera = new FreeCamera { Position = new Vector3(16f, 3f, 30f), Pitch = -0.2f };

        BuildTerrain();
        _spinner = BuildSpinner();
    }

    public BlockWorld World { get; }
    public BlockSandbox Sandbox { get; }
    public FreeCamera Camera { get; }

    /// <summary>Id блока, который ставится правой кнопкой мыши.</summary>
    public ushort SelectedBlockId { get; private set; } = 2;

    /// <summary>Сколько типов блоков доступно для выбора цифрами.</summary>
    public static int BlockTypeCount => Palette.Length - 1;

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

    public int CubeIndexCount => _cube.IndexCount;

    /// <summary>Обработка ввода и действий игрока. Вызывается каждый кадр.</summary>
    public void Update(InputState input, float deltaSeconds)
    {
        var (mouseX, mouseY) = input.ConsumeMouseDelta();
        Camera.Rotate(mouseX, mouseY);
        Camera.Move(input.GetMoveDirection(), deltaSeconds);

        int selection = input.ConsumeBlockSelection();
        if (selection >= 1 && selection <= BlockTypeCount)
        {
            SelectedBlockId = (ushort)selection;
            Console.WriteLine($"Выбран блок: {SelectedBlockId}");
        }

        if (input.ConsumeRemoveClick())
            Sandbox.TryRemove(Camera.Position, Camera.Forward, Reach, out _);

        if (input.ConsumePlaceClick())
            PlaceSelectedBlock();

        // Блок под прицелом подсвечивается при отрисовке.
        _hasTarget = World.Raycast(Camera.Position, Camera.Forward, Reach, out _target);
    }

    /// <summary>Шаг симуляции с фиксированным интервалом.</summary>
    public void FixedUpdate(float stepSeconds)
    {
        float speed = _spinner.Parameters.TryGet("SpinSpeed", out var value) ? (float)value.AsNumber() : 0f;
        _spinAngle += speed * stepSeconds;
        _spinner.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _spinAngle);
    }

    /// <summary>Собирает список всего, что нужно нарисовать в этом кадре.</summary>
    public void BuildDrawList(float aspectRatio, List<DrawItem> items)
    {
        items.Clear();

        var projection = Camera.CreateProjection(aspectRatio);
        projection.M22 *= -1f; // В Vulkan ось Y экрана направлена вниз, поэтому переворачиваем её.
        var viewProjection = Camera.ViewMatrix * projection;

        // Блоки мира. Полностью закрытые соседями блоки не рисуем.
        for (int z = 0; z < World.SizeZ; z++)
        for (int y = 0; y < World.SizeY; y++)
        for (int x = 0; x < World.SizeX; x++)
        {
            ushort id = World.GetBlock(x, y, z).Id;
            if (id == 0 || id >= Palette.Length || IsFullyEnclosed(x, y, z))
                continue;

            bool isTarget = _hasTarget && _target.X == x && _target.Y == y && _target.Z == z;
            items.Add(new DrawItem
            {
                Mvp = Matrix4x4.CreateTranslation(x + 0.5f, y + 0.5f, z + 0.5f) * viewProjection,
                Color = Palette[id],
                LightTint = new Vector4(LightDirection, isTarget ? 0.45f : 0f),
            });
        }

        // Составной объект: рисуем каждую часть иерархии.
        AddObject(_spinner, viewProjection, items);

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

    private void AddObject(SceneObject obj, Matrix4x4 viewProjection, List<DrawItem> items)
    {
        if (obj.Mesh is not null)
        {
            var model = obj.WorldMatrix;

            // Свет переводим в систему координат объекта, чтобы освещение не «вращалось» вместе с ним.
            var lightInObject = LightDirection;
            if (Matrix4x4.Decompose(model, out _, out var rotation, out _))
                lightInObject = Vector3.Transform(LightDirection, Quaternion.Inverse(rotation));

            var color = new Vector4(0.8f, 0.8f, 0.8f, 1f);
            if (obj.Parameters.TryGet("Color", out var colorValue) && colorValue.Type == ParameterType.Vector3)
                color = new Vector4(colorValue.AsVector(), 1f);

            items.Add(new DrawItem
            {
                Mvp = model * viewProjection,
                Color = color,
                LightTint = new Vector4(lightInObject, 0f),
            });
        }

        foreach (var child in obj.Children)
            AddObject(child, viewProjection, items);
    }

    private bool IsFullyEnclosed(int x, int y, int z) =>
        !World.GetBlock(x + 1, y, z).IsAir && !World.GetBlock(x - 1, y, z).IsAir &&
        !World.GetBlock(x, y + 1, z).IsAir && !World.GetBlock(x, y - 1, z).IsAir &&
        !World.GetBlock(x, y, z + 1).IsAir && !World.GetBlock(x, y, z - 1).IsAir;

    private void PlaceSelectedBlock()
    {
        if (!Sandbox.TryPlace(Camera.Position, Camera.Forward, Reach, new Block(SelectedBlockId), out var placed))
            return;

        // Если блок появился в клетке, где находится сама камера, убираем его, чтобы не «замуровать» игрока.
        int cameraX = (int)MathF.Floor(Camera.Position.X);
        int cameraY = (int)MathF.Floor(Camera.Position.Y);
        int cameraZ = (int)MathF.Floor(Camera.Position.Z);
        if (placed.X == cameraX && placed.Y == cameraY && placed.Z == cameraZ)
            World.RemoveBlock(placed.X, placed.Y, placed.Z);
    }

    private void BuildTerrain()
    {
        // Пол из травы на нижнем слое.
        for (int z = 0; z < World.SizeZ; z++)
        for (int x = 0; x < World.SizeX; x++)
            World.SetBlock(x, 0, z, new Block(1));

        // Несколько каменных столбов и деревянная ступенька, чтобы было что удалять и перестраивать.
        for (int y = 1; y <= 3; y++)
        {
            World.SetBlock(10, y, 10, new Block(2));
            World.SetBlock(22, y, 10, new Block(2));
            World.SetBlock(10, y, 22, new Block(2));
            World.SetBlock(22, y, 22, new Block(2));
        }

        for (int i = 0; i < 4; i++)
            World.SetBlock(14 + i, 1 + i / 2, 26, new Block(3));
    }

    private CompositeObject BuildSpinner()
    {
        // Составной объект: основание, верх и боковой выступ. Части двигаются вместе с родителем.
        var root = new CompositeObject("Вращающаяся башня");
        root.Transform.Position = new Vector3(16f, 3f, 16f);
        root.Parameters.Set("SpinSpeed", ParameterValue.Number(1.2)); // параметр задаётся после создания объекта

        var baseBlock = new SceneObject("Основание") { Mesh = _cube };
        baseBlock.Transform.Scale = new Vector3(1.6f, 1.0f, 1.6f);
        baseBlock.Parameters.Set("Color", ParameterValue.Vector(new Vector3(0.3f, 0.5f, 0.9f)));

        var top = new SceneObject("Верх") { Mesh = _cube };
        top.Transform.Position = new Vector3(0f, 1.1f, 0f);
        top.Transform.Scale = new Vector3(0.9f, 1.2f, 0.9f);
        top.Parameters.Set("Color", ParameterValue.Vector(new Vector3(0.95f, 0.8f, 0.2f)));

        var arm = new SceneObject("Выступ") { Mesh = _cube };
        arm.Transform.Position = new Vector3(1.3f, 0.2f, 0f);
        arm.Transform.Scale = new Vector3(1.0f, 0.4f, 0.4f);
        arm.Parameters.Set("Color", ParameterValue.Vector(new Vector3(0.9f, 0.3f, 0.3f)));

        root.AddPart(baseBlock);
        root.AddPart(top);
        root.AddPart(arm);
        return root;
    }
}
