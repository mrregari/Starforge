using System.Numerics;
using GameShared.Debugging;

namespace Starforge.Client;

/// <summary>
/// Рендерит общую геометрию тестового полигона и локальную светодиодную шкалу спидометра.
/// Сами определения геометрии находятся в GameShared и могут быть использованы сервером.
/// </summary>
public static class DebugTestArena
{
    private static readonly Vector3 LightDirection =
        Vector3.Normalize(new Vector3(0.35f, 0.85f, 0.25f));

    public const int SpeedometerSegmentCount = 12;
    public const float SpeedometerMaximumKmh = 240f;

    public static IReadOnlyList<DebugArenaPrimitive> Primitives => DebugArenaGeometry.Primitives;
    public static int ObstacleCount => DebugArenaGeometry.ObstacleCount;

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

        foreach (DebugArenaPrimitive primitive in DebugArenaGeometry.Primitives)
            AddBox(
                primitive.Center,
                primitive.Dimensions,
                primitive.Rotation,
                primitive.Color,
                viewProjection,
                items);

        AddSpeedometerBars(viewProjection, items, speedKilometersPerHour);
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
