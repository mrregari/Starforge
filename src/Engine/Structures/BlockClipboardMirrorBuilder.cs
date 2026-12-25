using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>Legacy-блок в координатах относительно корня clipboard.</summary>
public readonly record struct BlockClipboardLegacyEntry(int X, int Y, int Z, ushort BlockId);

/// <summary>Spatial/OBB-блок в координатах и ориентации относительно корня clipboard.</summary>
public readonly record struct BlockClipboardSpatialEntry(
    ushort BlockId,
    Vector3 RelativeCenter,
    BlockDimensions Dimensions,
    Quaternion RelativeOrientation,
    BlockShapeKind? ShapeOverride = null);

/// <summary>
/// Отражает данные clipboard до размещения. Legacy-блоки остаются в сетке только если
/// отражённая позиция остаётся целочисленной и прототип сохраняет представимую grid-форму.
/// Остальные legacy-блоки повышаются до spatial clipboard, чтобы не терять форму/ориентацию.
/// </summary>
public static class BlockClipboardMirrorBuilder
{
    private const float GridCoordinateTolerance = 1e-4f;

    public static bool TryMirror(
        BlockRegistry registry,
        IReadOnlyList<BlockClipboardLegacyEntry> legacyEntries,
        IReadOnlyList<BlockClipboardSpatialEntry> spatialEntries,
        Vector3 planeNormal,
        float planeOffset,
        out BlockClipboardLegacyEntry[] mirroredLegacy,
        out BlockClipboardSpatialEntry[] mirroredSpatial,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(legacyEntries);
        ArgumentNullException.ThrowIfNull(spatialEntries);
        mirroredLegacy = [];
        mirroredSpatial = [];
        message = "Некорректный буфер обмена для зеркалирования.";

        int totalCount = legacyEntries.Count + spatialEntries.Count;
        if (totalCount is < 1 or > BlockStructure.MaximumBatchPlacementCount
            || !IsFinite(planeNormal)
            || !float.IsFinite(planeNormal.LengthSquared())
            || planeNormal.LengthSquared() < 1e-12f
            || !float.IsFinite(planeOffset)
            || MathF.Abs(planeOffset) > 1_000_000f)
            return false;

        var legacyResults = new List<BlockClipboardLegacyEntry>(legacyEntries.Count);
        var spatialResults = new List<BlockClipboardSpatialEntry>(
            legacyEntries.Count + spatialEntries.Count);
        bool changed = false;

        foreach (BlockClipboardLegacyEntry entry in legacyEntries)
        {
            BlockDefinition? definition = registry.Find(entry.BlockId);
            if (entry.BlockId == 0 || definition is null || definition.IsCore)
            {
                message = "Зеркалирование clipboard отклонено: обнаружен пустой блок, ядро или неизвестный прототип.";
                return false;
            }

            var geometry = new BlockInstanceGeometry(
                new Vector3(entry.X, entry.Y, entry.Z),
                BlockDimensions.Unit,
                Quaternion.Identity);
            var source = new SpatialBlockPlacement(entry.BlockId, geometry);
            if (!SpatialBlockMirrorBuilder.TryCreateMirror(
                source, definition.Shape, planeNormal, planeOffset,
                out SpatialBlockPlacement mirrored))
            {
                message = "Зеркалирование clipboard отклонено: не удалось отразить legacy-блок.";
                return false;
            }

            BlockShapeKind mirroredShape = mirrored.ShapeOverride ?? definition.Shape;
            Vector3 center = mirrored.Geometry.Center;
            int x = 0;
            int y = 0;
            int z = 0;
            bool gridRepresentable = definition.Shape == BlockShapeKind.Box
                && mirroredShape == BlockShapeKind.Box
                && TryRoundGridCoordinate(center.X, out x)
                && TryRoundGridCoordinate(center.Y, out y)
                && TryRoundGridCoordinate(center.Z, out z);

            if (gridRepresentable)
            {
                // Целый центр сам по себе недостаточен: отражение по наклонной плоскости
                // может повернуть Box. Legacy grid хранит только axis-aligned объём,
                // поэтому сравниваем отражённый convex с фактическим grid-кубом.
                var gridPlacement = new SpatialBlockPlacement(
                    entry.BlockId,
                    new BlockInstanceGeometry(
                        new Vector3(x, y, z),
                        BlockDimensions.Unit,
                        Quaternion.Identity));
                gridRepresentable = SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
                    mirrored,
                    mirroredShape,
                    gridPlacement,
                    BlockShapeKind.Box);
            }

            if (gridRepresentable)
            {
                legacyResults.Add(new BlockClipboardLegacyEntry(x, y, z, entry.BlockId));
                changed |= (x, y, z) != (entry.X, entry.Y, entry.Z);
                continue;
            }

            // Форма асимметрична, ориентация важна или отражённая позиция не совпадает
            // с legacy-решёткой — сохраняем результат без потери точной convex-геометрии.
            if (!definition.AllowsSize(mirrored.Geometry.Dimensions.Value))
            {
                message = $"Прототип «{definition.PrototypeId}» нельзя перевести в spatial clipboard с размером 1 м.";
                return false;
            }

            var promotedEntry = new BlockClipboardSpatialEntry(
                entry.BlockId,
                center,
                mirrored.Geometry.Dimensions,
                mirrored.Geometry.Orientation,
                mirrored.ShapeOverride);
            if (entry.X == 0 && entry.Y == 0 && entry.Z == 0)
                spatialResults.Insert(0, promotedEntry);
            else
                spatialResults.Add(promotedEntry);
            changed = true;
        }

        foreach (BlockClipboardSpatialEntry entry in spatialEntries)
        {
            BlockDefinition? definition = registry.Find(entry.BlockId);
            if (entry.BlockId == 0 || definition is null || definition.IsCore
                || !entry.Dimensions.IsValid
                || !definition.AllowsSize(entry.Dimensions.Value)
                || !IsFinite(entry.RelativeCenter)
                || !IsValidRotation(entry.RelativeOrientation))
            {
                message = "Зеркалирование clipboard отклонено: spatial-запись содержит недопустимую геометрию.";
                return false;
            }

            BlockShapeKind sourceShape = entry.ShapeOverride ?? definition.Shape;
            var source = new SpatialBlockPlacement(
                entry.BlockId,
                new BlockInstanceGeometry(
                    entry.RelativeCenter,
                    entry.Dimensions,
                    Quaternion.Normalize(entry.RelativeOrientation)),
                entry.ShapeOverride);

            if (!SpatialBlockMirrorBuilder.TryCreateMirror(
                source, sourceShape, planeNormal, planeOffset,
                out SpatialBlockPlacement mirrored))
            {
                message = "Зеркалирование clipboard отклонено: не удалось отразить spatial-блок.";
                return false;
            }

            BlockShapeKind mirroredShape = mirrored.ShapeOverride ?? definition.Shape;
            if (SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
                source, sourceShape, mirrored, mirroredShape))
            {
                spatialResults.Add(entry);
                continue;
            }

            spatialResults.Add(new BlockClipboardSpatialEntry(
                entry.BlockId,
                mirrored.Geometry.Center,
                mirrored.Geometry.Dimensions,
                mirrored.Geometry.Orientation,
                mirrored.ShapeOverride));
            changed = true;
        }

        if (!changed)
        {
            message = "Зеркалирование clipboard не требуется: буфер уже симметричен относительно выбранной плоскости.";
            return false;
        }

        mirroredLegacy = legacyResults.ToArray();
        mirroredSpatial = spatialResults.ToArray();
        message =
            $"Буфер отражён: {mirroredLegacy.Length} legacy + {mirroredSpatial.Length} spatial блок(ов); " +
            "несовместимые с grid формы автоматически переведены в spatial clipboard.";
        return true;
    }

    private static bool TryRoundGridCoordinate(float value, out int coordinate)
    {
        coordinate = 0;
        if (!float.IsFinite(value))
            return false;

        double rounded = Math.Round((double)value);
        if (rounded < int.MinValue
            || rounded > int.MaxValue
            || Math.Abs((double)value - rounded) > GridCoordinateTolerance)
            return false;

        coordinate = (int)rounded;
        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsValidRotation(Quaternion value)
    {
        float lengthSquared = value.LengthSquared();
        return float.IsFinite(value.X)
            && float.IsFinite(value.Y)
            && float.IsFinite(value.Z)
            && float.IsFinite(value.W)
            && float.IsFinite(lengthSquared)
            && lengthSquared >= 1e-12f;
    }
}
