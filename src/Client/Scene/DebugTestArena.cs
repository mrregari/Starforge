using System.Numerics;

namespace Starforge.Client;

/// <summary>
/// Один статический элемент тестового полигона. IsObstacle отмечает геометрию,
/// которую позднее нужно подключить к серверным collision proxies.
/// Сейчас элементы являются визуальным стендом и не участвуют в физической симуляции.
/// </summary>
public readonly record struct DebugArenaPrimitive(
    string Id,
    Vector3 Center,
    Vector3 Dimensions,
    Quaternion Rotation,
    Vector4 Color,
    bool IsObstacle)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Id)
        && IsFinite(Center)
        && IsFinite(Dimensions)
        && Dimensions.X > 0f && Dimensions.Y > 0f && Dimensions.Z > 0f
        && IsFinite(Rotation)
        && Rotation.LengthSquared() > 1e-8f
        && IsFinite(Color);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private static bool IsFinite(Vector4 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}

/// <summary>
/// Визуальный полигон для проверки полёта и подготовки будущих физических тестов.
/// Геометрия намеренно описана отдельно от рендера, чтобы её можно было повторно
/// использовать при создании авторитетных серверных коллайдеров.
/// В текущем этапе полигон клиентский и не блокирует движение корабля.
/// </summary>
public static class DebugTestArena
{
    private static readonly Vector3 LightDirection =
        Vector3.Normalize(new Vector3(0.35f, 0.85f, 0.25f));

    private static readonly IReadOnlyList<DebugArenaPrimitive> ArenaPrimitives =
        Array.AsReadOnly(BuildPrimitives());

    public const float HalfExtent = 60f;
    public const float FloorTop = -0.55f;
    public const int SpeedometerSegmentCount = 12;
    public const float SpeedometerMaximumKmh = 240f;

    public static IReadOnlyList<DebugArenaPrimitive> Primitives => ArenaPrimitives;

    public static int ObstacleCount => ArenaPrimitives.Count(static primitive => primitive.IsObstacle);

    /// <summary>
    /// Добавляет визуальные элементы полигона в общий draw list.
    /// Светодиодная шкала спидометра меняется по измеренной клиентом скорости.
    /// </summary>
    public static void AppendDrawItems(
        Matrix4x4 viewProjection,
        List<DrawItem> items,
        float speedKilometersPerHour)
    {
        ArgumentNullException.ThrowIfNull(items);

        foreach (DebugArenaPrimitive primitive in ArenaPrimitives)
            AddPrimitive(primitive, viewProjection, items);

        AddSpeedometerBars(viewProjection, items, speedKilometersPerHour);
    }

    private static DebugArenaPrimitive[] BuildPrimitives()
    {
        var result = new List<DebugArenaPrimitive>(96);

        // Основная площадка и ограничивающие стены. Нижняя грань стен совпадает с полом.
        Add("arena_floor", Vector3.Zero with { Y = -0.8f },
            new Vector3(HalfExtent * 2f, 0.5f, HalfExtent * 2f),
            new Vector4(0.075f, 0.09f, 0.12f, 1f), obstacle: true);

        float wallHeight = 12f;
        float wallCenterY = FloorTop + wallHeight * 0.5f;
        Add("arena_wall_west", new Vector3(-HalfExtent, wallCenterY, 0f),
            new Vector3(1f, wallHeight, HalfExtent * 2f), new Vector4(0.22f, 0.25f, 0.3f, 1f), true);
        Add("arena_wall_east", new Vector3(HalfExtent, wallCenterY, 0f),
            new Vector3(1f, wallHeight, HalfExtent * 2f), new Vector4(0.22f, 0.25f, 0.3f, 1f), true);
        Add("arena_wall_north", new Vector3(0f, wallCenterY, -HalfExtent),
            new Vector3(HalfExtent * 2f, wallHeight, 1f), new Vector4(0.22f, 0.25f, 0.3f, 1f), true);
        Add("arena_wall_south", new Vector3(0f, wallCenterY, HalfExtent),
            new Vector3(HalfExtent * 2f, wallHeight, 1f), new Vector4(0.22f, 0.25f, 0.3f, 1f), true);

        // Разметка через 5 м; линии на 10 м подсвечены сильнее.
        for (int distance = -50; distance <= 50; distance += 5)
        {
            bool major = distance % 10 == 0;
            Vector4 color = major
                ? new Vector4(0.12f, 0.32f, 0.42f, 1f)
                : new Vector4(0.12f, 0.16f, 0.2f, 1f);
            float thickness = major ? 0.065f : 0.025f;
            Add($"grid_z_{distance}", new Vector3(0f, FloorTop + 0.015f, distance),
                new Vector3(100f, 0.025f, thickness), color, false);
            Add($"grid_x_{distance}", new Vector3(distance, FloorTop + 0.015f, 0f),
                new Vector3(thickness, 0.025f, 100f), color, false);
        }

        // Измерительные ворота основного разгонного коридора: 10, 20, 30 и 40 метров.
        AddDistanceGate(result, 10, -10f, new Vector4(0.1f, 0.85f, 0.95f, 1f));
        AddDistanceGate(result, 20, -20f, new Vector4(0.2f, 0.9f, 0.55f, 1f));
        AddDistanceGate(result, 30, -30f, new Vector4(0.95f, 0.75f, 0.2f, 1f));
        AddDistanceGate(result, 40, -40f, new Vector4(0.95f, 0.35f, 0.2f, 1f));

        // Слаломные стойки для проверки управляемости и прохождения узких промежутков.
        float[] slalomZ = [-6f, -18f, -30f, -42f];
        for (int i = 0; i < slalomZ.Length; i++)
        {
            float x = i % 2 == 0 ? -6f : 6f;
            Add($"slalom_pillar_{i + 1}", new Vector3(x, 2.45f, slalomZ[i]),
                new Vector3(1.5f, 6f, 1.5f), new Vector4(0.65f, 0.22f, 0.18f, 1f), true);
        }

        // Три панели разной толщины: отдельный коридор для будущих impact/collision тестов.
        Add("impact_lane_left_wall", new Vector3(20f, 3.45f, -25f),
            new Vector3(0.6f, 8f, 50f), new Vector4(0.28f, 0.33f, 0.4f, 1f), true);
        Add("impact_lane_right_wall", new Vector3(40f, 3.45f, -25f),
            new Vector3(0.6f, 8f, 50f), new Vector4(0.28f, 0.33f, 0.4f, 1f), true);
        Add("impact_wall_thin_025m", new Vector3(30f, 3.45f, -10f),
            new Vector3(20f, 8f, 0.25f), new Vector4(0.15f, 0.75f, 0.95f, 1f), true);
        Add("impact_wall_medium_1m", new Vector3(30f, 3.45f, -25f),
            new Vector3(20f, 8f, 1f), new Vector4(0.95f, 0.7f, 0.18f, 1f), true);
        Add("impact_wall_heavy_2m", new Vector3(30f, 3.45f, -40f),
            new Vector3(20f, 8f, 2f), new Vector4(0.9f, 0.25f, 0.18f, 1f), true);

        // Пандус и крупные опорные тумбы для визуальной проверки габаритов и ориентации.
        Add("test_ramp", new Vector3(-27f, -0.05f, 12f),
            new Vector3(14f, 0.5f, 10f), new Vector4(0.25f, 0.48f, 0.72f, 1f), true,
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.22f));
        Add("test_pillar_low", new Vector3(-27f, 1.5f, -8f),
            new Vector3(3f, 4f, 3f), new Vector4(0.35f, 0.55f, 0.72f, 1f), true);
        Add("test_pillar_high", new Vector3(-27f, 3.5f, -22f),
            new Vector3(3f, 8f, 3f), new Vector4(0.35f, 0.55f, 0.72f, 1f), true);

        // Большая финишная стена завершает прямой разгонный участок.
        Add("runway_end_wall", new Vector3(0f, 4.45f, -52f),
            new Vector3(18f, 10f, 1f), new Vector4(0.82f, 0.22f, 0.18f, 1f), true);

        // Основание и панель физического стенда спидометра находятся у края площадки.
        Add("speedometer_pedestal", new Vector3(-48f, 1.35f, 0f),
            new Vector3(1.2f, 3.8f, 1.2f), new Vector4(0.2f, 0.24f, 0.3f, 1f), true);
        Add("speedometer_panel", new Vector3(-48f, 4.35f, 0f),
            new Vector3(0.65f, 4f, 9f), new Vector4(0.045f, 0.06f, 0.085f, 1f), true);

        return result.ToArray();

        void Add(
            string id,
            Vector3 center,
            Vector3 dimensions,
            Vector4 color,
            bool obstacle,
            Quaternion? rotation = null)
        {
            result.Add(new DebugArenaPrimitive(
                id,
                center,
                dimensions,
                rotation ?? Quaternion.Identity,
                color,
                obstacle));
        }
    }

    private static void AddDistanceGate(
        List<DebugArenaPrimitive> result,
        int distanceMeters,
        float z,
        Vector4 color)
    {
        float floorY = FloorTop;
        float postHeight = 6.5f;
        float postCenterY = floorY + postHeight * 0.5f;
        result.Add(new DebugArenaPrimitive(
            $"gate_{distanceMeters}m_left",
            new Vector3(-8f, postCenterY, z),
            new Vector3(0.45f, postHeight, 0.45f),
            Quaternion.Identity,
            color,
            false));
        result.Add(new DebugArenaPrimitive(
            $"gate_{distanceMeters}m_right",
            new Vector3(8f, postCenterY, z),
            new Vector3(0.45f, postHeight, 0.45f),
            Quaternion.Identity,
            color,
            false));
        result.Add(new DebugArenaPrimitive(
            $"gate_{distanceMeters}m_top",
            new Vector3(0f, floorY + postHeight, z),
            new Vector3(16.45f, 0.35f, 0.45f),
            Quaternion.Identity,
            color,
            false));
    }

    private static void AddSpeedometerBars(
        Matrix4x4 viewProjection,
        List<DrawItem> items,
        float speedKilometersPerHour)
    {
        float normalizedSpeed = float.IsFinite(speedKilometersPerHour)
            ? Math.Clamp(speedKilometersPerHour / SpeedometerMaximumKmh, 0f, 1f)
            : 0f;
        int activeSegments = (int)MathF.Ceiling(normalizedSpeed * SpeedometerSegmentCount);

        for (int i = 0; i < SpeedometerSegmentCount; i++)
        {
            Vector4 color = i < 7
                ? new Vector4(0.12f, 0.8f, 0.42f, 1f)
                : i < 10
                    ? new Vector4(0.95f, 0.72f, 0.16f, 1f)
                    : new Vector4(0.95f, 0.22f, 0.16f, 1f);
            if (i >= activeSegments)
                color *= 0.18f;

            float z = -3.2f + i * 0.58f;
            AddBox(
                new Vector3(-47.62f, 4.35f, z),
                new Vector3(0.12f, 0.32f, 0.38f),
                Quaternion.Identity,
                color,
                viewProjection,
                items);
        }
    }

    private static void AddPrimitive(
        DebugArenaPrimitive primitive,
        Matrix4x4 viewProjection,
        List<DrawItem> items) =>
        AddBox(
            primitive.Center,
            primitive.Dimensions,
            primitive.Rotation,
            primitive.Color,
            viewProjection,
            items);

    private static void AddBox(
        Vector3 center,
        Vector3 dimensions,
        Quaternion rotation,
        Vector4 color,
        Matrix4x4 viewProjection,
        List<DrawItem> items)
    {
        Matrix4x4 model = Matrix4x4.CreateScale(dimensions)
            * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(center);

        items.Add(new DrawItem
        {
            Mvp = model * viewProjection,
            Color = color,
            LightTint = new Vector4(LightDirection, 0.2f),
            NormalScale = new Vector4(
                1f / dimensions.X,
                1f / dimensions.Y,
                1f / dimensions.Z,
                0f),
            MeshId = 0,
        });
    }
}
