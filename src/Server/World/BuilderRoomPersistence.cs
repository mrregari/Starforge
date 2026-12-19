using Engine.Structures;
using GameShared.Content;

namespace Starforge.Server.World;

/// <summary>
/// Отдельная версия формата личной комнаты. PlayerId входит и в данные, и в AEAD-заголовок.
/// </summary>
public sealed record BuilderRoomSnapshot(
    int Version,
    Guid PlayerId,
    string ContentHash,
    DateTimeOffset SavedAtUtc,
    string Name,
    ShipStructureSnapshot Structure);

/// <summary>Преобразование полной BlockStructure в независимый снимок Builder-комнаты.</summary>
public static class BuilderRoomSnapshotService
{
    public const int CurrentVersion = 1;

    public static BuilderRoomSnapshot Capture(Guid playerId, string contentHash, BlockStructure structure)
    {
        if (playerId == Guid.Empty)
            throw new ArgumentException("PlayerId не может быть пустым.", nameof(playerId));
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(structure);

        var snapshot = new BuilderRoomSnapshot(
            CurrentVersion,
            playerId,
            contentHash,
            DateTimeOffset.UtcNow,
            "Builder",
            SectorSnapshotService.CaptureBuilderRoom(structure));
        Validate(snapshot);
        return snapshot;
    }

    public static void Validate(BuilderRoomSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version != CurrentVersion)
            throw new InvalidDataException($"Неподдерживаемая версия Builder-снимка: {snapshot.Version}.");
        if (snapshot.PlayerId == Guid.Empty)
            throw new InvalidDataException("Builder-снимок не содержит PlayerId.");
        if (string.IsNullOrWhiteSpace(snapshot.ContentHash) || snapshot.ContentHash.Length > 256)
            throw new InvalidDataException("Builder-снимок содержит некорректный ContentHash.");
        if (snapshot.SavedAtUtc == default)
            throw new InvalidDataException("Builder-снимок не содержит времени сохранения.");
        if (string.IsNullOrWhiteSpace(snapshot.Name) || snapshot.Name.Length > 128)
            throw new InvalidDataException("Builder-снимок содержит некорректное имя комнаты.");
        if (snapshot.Structure is null)
            throw new InvalidDataException("Builder-снимок не содержит конструкцию.");
        SectorSnapshotService.ValidateBuilderRoomStructure(snapshot.Structure);
    }

    public static BlockStructure Restore(
        BuilderRoomSnapshot snapshot,
        Guid expectedPlayerId,
        string expectedContentHash,
        BlockRegistry registry)
    {
        Validate(snapshot);
        if (expectedPlayerId == Guid.Empty || snapshot.PlayerId != expectedPlayerId)
            throw new InvalidDataException("Builder-снимок принадлежит другому PlayerId.");
        if (!string.Equals(snapshot.ContentHash, expectedContentHash, StringComparison.Ordinal))
            throw new InvalidDataException("Builder-снимок создан с другой версией игрового контента.");

        return SectorSnapshotService.RestoreBuilderRoom(snapshot.Structure, registry, snapshot.Name);
    }
}
