using System.Numerics;
using Engine.Structures;
using Engine.World;
using GameShared.World;
using GameShared.Components;

namespace GameShared.Networking;

/// <summary>Версия формата сетевого протокола. Меняется при несовместимых изменениях сообщений.</summary>
public static class NetworkProtocol
{
    public const int Version = 45;
}

public static class NetworkMessageTypes
{
    public const string PlaceBlock = "placeBlock";
    public const string RemoveBlock = "removeBlock";
    public const string BatchEditBlocks = "batchEditBlocks";
    public const string ReplaceBlockTypes = "replaceBlockTypes";
    public const string MirrorBlocks = "mirrorBlocks";
    public const string MoveBlocks = "moveBlocks";
    public const string MoveMixedBlocks = "moveMixedBlocks";
    public const string RotateMixedBlocks = "rotateMixedBlocks";
    public const string RotateBlocks = "rotateBlocks";
    public const string PlaceSpatialBlocks = "placeSpatialBlocks";
    public const string PlaceMixedBlocks = "placeMixedBlocks";
    public const string ResizeSpatialBlock = "resizeSpatialBlock";
    public const string RemoveSpatialBlocks = "removeSpatialBlocks";
    public const string RemoveMixedBlocks = "removeMixedBlocks";
    public const string TransformSpatialBlocks = "transformSpatialBlocks";
    public const string SetWeaponGroup = "setWeaponGroup";
    public const string UndoBuilderEdit = "undoBuilderEdit";
    public const string RedoBuilderEdit = "redoBuilderEdit";
    public const string WorldSnapshot = "worldSnapshot";
    public const string WorldDelta = "worldDelta";
    public const string CommandResult = "commandResult";
    public const string ConnectionClosed = "connectionClosed";
    public const string EntitySnapshot = "entitySnapshot";
    public const string EntityDelta = "entityDelta";
    public const string RequestRemoteShipSnapshot = "requestRemoteShipSnapshot";
    public const string RemoteShipSnapshot = "remoteShipSnapshot";
    public const string ShipInput = "shipInput";
    public const string ChangeMode = "changeMode";
    public const string ChangeSector = "changeSector";
    public const string DamageBlock = "damageBlock";
    public const string AuthenticationChallenge = "authenticationChallenge";
    public const string AuthenticationProof = "authenticationProof";
    public const string DeveloperCommand = "developerCommand";
    public const string ChatMessage = "chatMessage";
    public const string MineAsteroid = "mineAsteroid";
    public const string ShipCargoSnapshot = "shipCargoSnapshot";
    public const string TransferCargoToStation = "transferCargoToStation";
    public const string RepairShipAtStation = "repairShipAtStation";
    public const string StationStorageSnapshot = "stationStorageSnapshot";
    public const string BlueprintImportBegin = "blueprintImportBegin";
    public const string BlueprintImportChunk = "blueprintImportChunk";
    public const string BlueprintImportCommit = "blueprintImportCommit";
    public const string BlueprintImportCancel = "blueprintImportCancel";
}

/// <summary>Активное пространство клиента. Строительство и игровой мир хранятся отдельно на сервере.</summary>
public enum ClientGameMode
{
    Gameplay,
    Builder
}

/// <summary>Запрос на переключение между игровым миром и личной строительной комнатой.</summary>
public sealed record ClientModeChange(string Type, ClientGameMode Mode)
{
    public bool IsValid => Type == NetworkMessageTypes.ChangeMode
        && Mode is ClientGameMode.Gameplay or ClientGameMode.Builder;
}

/// <summary>Запрос на гиперпрыжок в выбранную позицию карты галактики.</summary>
public sealed record ClientSectorTransition(
    string Type,
    long RequestId,
    int TargetX,
    int TargetY,
    int TargetZ)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.ChangeSector
        && RequestId > 0;
}

/// <summary>Запрос на отмену или повтор последней подтверждённой строительной транзакции.</summary>
public sealed record ClientBuilderHistoryCommand(string Type, long RequestId)
{
    public bool IsValid => RequestId > 0
        && (Type == NetworkMessageTypes.UndoBuilderEdit || Type == NetworkMessageTypes.RedoBuilderEdit);
}

/// <summary>Назначает группу 1–9 выбранным оружейным экземплярам в личной верфи.</summary>
public sealed record ClientWeaponGroupAssignmentCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacyCells,
    long[]? SpatialInstanceIds,
    int Group)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.SetWeaponGroup
        && RequestId > 0
        && Group is >= 1 and <= 9
        && LegacyCells is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialInstanceIds is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && LegacyCells.Length + SpatialInstanceIds.Length is > 0 and <= BlockStructure.MaximumBatchPlacementCount
        && LegacyCells.Distinct().Count() == LegacyCells.Length
        && SpatialInstanceIds.All(id => id > 0)
        && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length;
}

/// <summary>Запрос полного снимка геометрии видимого корабля для восстановления delta-базы.</summary>
public sealed record ClientRemoteShipSnapshotRequest(
    string Type,
    long RequestId,
    long EntityId,
    long KnownGeometryRevision)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.RequestRemoteShipSnapshot
        && RequestId > 0
        && EntityId > 0
        && KnownGeometryRevision >= 0;
}

/// <summary>Запрос серверной developer-команды. Право проверяется сервером по PlayerId из аутентифицированной сессии.</summary>
public sealed record ClientDeveloperCommand(string Type, long RequestId, string Command)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.DeveloperCommand
        && RequestId > 0
        && !string.IsNullOrWhiteSpace(Command)
        && Command.Length <= 256
        && Command.All(character => !char.IsControl(character));
}

/// <summary>Запрос добычи астероида. Количество и содержимое добычи определяет сервер.</summary>
public sealed record ClientAsteroidMiningCommand(string Type, long RequestId, long AsteroidEntityId)
{
    public bool IsValid => Type == NetworkMessageTypes.MineAsteroid
        && RequestId > 0
        && AsteroidEntityId > 0;
}

/// <summary>Запрос передачи всего помещённого в трюм груза на указанную станцию; объём задаёт сервер.</summary>
public sealed record ClientStationCargoTransferCommand(string Type, long RequestId, long StationEntityId)
{
    public bool IsValid => Type == NetworkMessageTypes.TransferCargoToStation
        && RequestId > 0
        && StationEntityId > 0;
}

/// <summary>Запросить ремонт текущего корабля на станции; масштаб ремонта и стоимость определяет сервер.</summary>
public sealed record ClientStationShipRepairCommand(string Type, long RequestId, long StationEntityId)
{
    public bool IsValid => Type == NetworkMessageTypes.RepairShipAtStation
        && RequestId > 0
        && StationEntityId > 0;
}

/// <summary>Запрос текста секторного чата. Имя отправителя назначает только сервер.</summary>
public sealed record ClientChatMessage(string Type, long RequestId, string Text)
{
    public const int MaximumTextLength = 240;

    public bool IsValid => Type == NetworkMessageTypes.ChatMessage
        && RequestId > 0
        && Text is not null
        && Text.Length is > 0 and <= MaximumTextLength
        && !string.IsNullOrWhiteSpace(Text)
        && Text.All(static character => !char.IsControl(character));
}

/// <summary>Начало ограниченной передачи portable blueprint в личную верфь.</summary>
public sealed record ClientBlueprintImportBegin(
    string Type,
    long RequestId,
    long ExpectedRevision,
    int TotalBytes,
    int ChunkCount,
    string Sha256)
{
    public const int MaximumBytes = ShipBlueprintService.MaximumDocumentBytes;
    public const int ChunkBytes = 64 * 1024;
    public const int MaximumChunks = MaximumBytes / ChunkBytes;

    public bool IsValid =>
        Type == NetworkMessageTypes.BlueprintImportBegin
        && RequestId > 0
        && ExpectedRevision >= 0
        && TotalBytes is > 0 and <= MaximumBytes
        && ChunkCount is > 0 and <= MaximumChunks
        && ChunkCount == (TotalBytes + ChunkBytes - 1) / ChunkBytes
        && Sha256 is { Length: 64 }
        && Sha256.All(char.IsAsciiHexDigit);
}

/// <summary>Последовательный фрагмент JSON-документа. Размер выбран так, чтобы Base64 JSON оставался в лимите TCP frame.</summary>
public sealed record ClientBlueprintImportChunk(
    string Type,
    long RequestId,
    int Index,
    byte[]? Data)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.BlueprintImportChunk
        && RequestId > 0
        && Index >= 0
        && Data is { Length: > 0 and <= ClientBlueprintImportBegin.ChunkBytes };
}

/// <summary>Подтверждение серверно проверенного чертежа по одноразовому токену и базовой ревизии.</summary>
public sealed record ClientBlueprintImportCommit(
    string Type,
    long RequestId,
    Guid Token,
    long ExpectedRevision)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.BlueprintImportCommit
        && RequestId > 0
        && Token != Guid.Empty
        && ExpectedRevision >= 0;
}

/// <summary>Отмена незавершённой передачи или временного серверного предпросмотра.</summary>
public sealed record ClientBlueprintImportCancel(
    string Type,
    long RequestId,
    long UploadRequestId,
    Guid? Token)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.BlueprintImportCancel
        && RequestId > 0
        && UploadRequestId >= 0
        && (UploadRequestId > 0 || Token is Guid token && token != Guid.Empty);
}

/// <summary>Первое сообщение клиента после TCP-подключения.</summary>
/// <summary>Первое сообщение после TLS: открытый ключ устройства и учётные данные игрока.</summary>
public sealed record ClientHandshake(
    int ProtocolVersion,
    string ContentHash,
    string PublicKey,
    string UserName,
    string Password,
    bool RegisterAccount,
    bool LocalOffline = false,
    string? DisplayName = null,
    bool LocalGuest = false);

/// <summary>Одноразовый запрос сервера доказать владение закрытым ключом.</summary>
public sealed record ServerAuthenticationChallenge(string Type, Guid ChallengeId, string Nonce);

/// <summary>Подпись клиентом одноразового challenge.</summary>
public sealed record ClientAuthenticationProof(string Type, Guid ChallengeId, string Signature);

/// <summary>Ответ после проверки протокола, контента и криптографической личности.</summary>
public sealed record ServerHandshakeResponse(
    bool Accepted,
    int ProtocolVersion,
    string ContentHash,
    string Message,
    Guid PlayerId = default);

/// <summary>Команда изменения мира. Сервер самостоятельно проверяет луч и применяет правила стройки.</summary>
public sealed record ClientCommand(
    string Type,
    long RequestId,
    float OriginX,
    float OriginY,
    float OriginZ,
    float DirectionX,
    float DirectionY,
    float DirectionZ,
    ushort BlockId,
    int WeaponGroup = 1);

/// <summary>Одно изменение ячейки: BlockId=0 означает удаление, ненулевой Id — установку.</summary>
public readonly record struct BlockEdit(int X, int Y, int Z, ushort BlockId);

/// <summary>Атомарная пакетная команда редактора для копирования/удаления группы блоков.</summary>
public sealed record ClientBlockBatchCommand(string Type, long RequestId, BlockEdit[]? Edits)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.BatchEditBlocks
        && RequestId > 0
        && Edits is { Length: > 0 and <= 256 }
        && (Edits.All(edit => edit.BlockId == 0) || Edits.All(edit => edit.BlockId != 0));
}

/// <summary>Атомарная замена типа смешанной группы legacy и freeform блоков.</summary>
public sealed record ClientReplaceBlockTypesCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacyCells,
    long[]? SpatialInstanceIds,
    ushort ReplacementBlockId)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.ReplaceBlockTypes
        && RequestId > 0
        && ReplacementBlockId > 0
        && LegacyCells is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialInstanceIds is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && LegacyCells.Length + SpatialInstanceIds.Length is > 0 and <= BlockStructure.MaximumBatchPlacementCount
        && LegacyCells.Distinct().Count() == LegacyCells.Length
        && SpatialInstanceIds.All(id => id > 0)
        && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length;
}

/// <summary>Зеркалирует смешанную группу legacy-ячеек и spatial-экземпляров в личной верфи.</summary>
public sealed record ClientBlockMirrorCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacyCells,
    long[]? SpatialInstanceIds,
    float PlaneNormalX,
    float PlaneNormalY,
    float PlaneNormalZ,
    float PlaneOffset)
{
    public bool IsValid
    {
        get
        {
            var planeNormal = new Vector3(PlaneNormalX, PlaneNormalY, PlaneNormalZ);
            float normalLengthSquared = planeNormal.LengthSquared();
            return Type == NetworkMessageTypes.MirrorBlocks
                && RequestId > 0
                && LegacyCells is { Length: <= BlockStructure.MaximumBatchPlacementCount }
                && SpatialInstanceIds is { Length: <= BlockStructure.MaximumBatchPlacementCount }
                && LegacyCells.Length + SpatialInstanceIds.Length is > 0 and <= BlockStructure.MaximumBatchPlacementCount
                && LegacyCells.Distinct().Count() == LegacyCells.Length
                && SpatialInstanceIds.All(id => id > 0)
                && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length
                && float.IsFinite(PlaneNormalX)
                && float.IsFinite(PlaneNormalY)
                && float.IsFinite(PlaneNormalZ)
                && float.IsFinite(normalLengthSquared)
                && normalLengthSquared >= 1e-12f
                && float.IsFinite(PlaneOffset)
                && MathF.Abs(PlaneOffset) <= 1_000_000f;
        }
    }
}

/// <summary>Одна исходная ячейка группы, перемещаемой сервером с сохранением состояния блоков.</summary>
public readonly record struct BlockCell(int X, int Y, int Z);

/// <summary>Атомарный перенос выбранных ячеек на общий целочисленный вектор.</summary>
public sealed record ClientBlockMoveCommand(
    string Type, long RequestId, BlockCell[]? Sources, int DeltaX, int DeltaY, int DeltaZ)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.MoveBlocks
        && RequestId > 0
        && Sources is { Length: > 0 and <= 256 }
        && (DeltaX != 0 || DeltaY != 0 || DeltaZ != 0)
        && Sources.Distinct().Count() == Sources.Length;
}

/// <summary>Атомарное перемещение смешанной группы legacy-ячеек и свободных OBB-блоков.</summary>
public sealed record ClientMixedBlockMoveCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacySources,
    long[]? SpatialInstanceIds,
    int DeltaX,
    int DeltaY,
    int DeltaZ)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.MoveMixedBlocks
        && RequestId > 0
        && LegacySources is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialInstanceIds is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && LegacySources.Length + SpatialInstanceIds.Length <= BlockStructure.MaximumBatchPlacementCount
        && LegacySources.Distinct().Count() == LegacySources.Length
        && SpatialInstanceIds.All(id => id > 0)
        && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length
        && (DeltaX != 0 || DeltaY != 0 || DeltaZ != 0);
}

/// <summary>Атомарный quarter-turn поворот смешанной legacy/OBB-группы вокруг legacy pivot.</summary>
public sealed record ClientMixedBlockRotateCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacySources,
    long[]? SpatialInstanceIds,
    BlockCell Pivot,
    BlockRotationAxis Axis,
    int QuarterTurns)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.RotateMixedBlocks
        && RequestId > 0
        && LegacySources is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialInstanceIds is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && LegacySources.Length + SpatialInstanceIds.Length <= BlockStructure.MaximumBatchPlacementCount
        && LegacySources.Distinct().Count() == LegacySources.Length
        && LegacySources.Contains(Pivot)
        && SpatialInstanceIds.All(id => id > 0)
        && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length
        && Enum.IsDefined(Axis)
        && QuarterTurns is >= -3 and <= 3 and not 0;
}

/// <summary>Атомарный поворот выбранной группы вокруг одной из осей сетки.</summary>
public sealed record ClientBlockRotateCommand(
    string Type,
    long RequestId,
    BlockCell[]? Sources,
    BlockCell Pivot,
    BlockRotationAxis Axis,
    int QuarterTurns)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.RotateBlocks
        && RequestId > 0
        && Sources is { Length: > 0 and <= 256 }
        && Sources.Distinct().Count() == Sources.Length
        && Sources.Contains(Pivot)
        && Enum.IsDefined(Axis)
        && QuarterTurns != 0
        && QuarterTurns >= -3
        && QuarterTurns <= 3;
}

/// <summary>Состояние одной занятой ячейки в снимке авторитетного мира.</summary>
public readonly record struct BlockState(int X, int Y, int Z, ushort BlockId, ushort Health);

/// <summary>
/// Передаваемая клиентом геометрия нового freeform-блока. Используются скалярные поля вместо
/// Vector3/Quaternion, чтобы формат JSON не зависел от сериализации полей System.Numerics.
/// </summary>
public readonly record struct SpatialBlockPlacementData(
    ushort BlockId,
    float CenterX, float CenterY, float CenterZ,
    float SizeX, float SizeY, float SizeZ,
    float RotationX, float RotationY, float RotationZ, float RotationW,
    BlockShapeKind? ShapeOverride = null)
{
    public bool IsValid =>
        BlockId != 0
        && BlockDimensions.IsSupported(new Vector3(SizeX, SizeY, SizeZ))
        && IsFinite(new Vector3(CenterX, CenterY, CenterZ))
        && IsValidRotation(new Quaternion(RotationX, RotationY, RotationZ, RotationW))
        && (ShapeOverride is null || Enum.IsDefined(ShapeOverride.Value));

    public static SpatialBlockPlacementData From(SpatialBlockPlacement placement)
    {
        BlockInstanceGeometry geometry = placement.Geometry;
        return new SpatialBlockPlacementData(
            placement.BlockId,
            geometry.Center.X, geometry.Center.Y, geometry.Center.Z,
            geometry.Dimensions.X, geometry.Dimensions.Y, geometry.Dimensions.Z,
            geometry.Orientation.X, geometry.Orientation.Y, geometry.Orientation.Z, geometry.Orientation.W,
            placement.ShapeOverride);
    }

    public bool TryToPlacement(BlockRegistry registry, out SpatialBlockPlacement placement)
    {
        placement = default;
        if (!IsValid)
            return false;

        BlockDefinition? definition = registry.Find(BlockId);
        if (definition is null || !definition.Buildable || !definition.CanResize
            || !definition.AllowsSize(new Vector3(SizeX, SizeY, SizeZ)))
            return false;

        var geometry = new BlockInstanceGeometry(
            new Vector3(CenterX, CenterY, CenterZ),
            new BlockDimensions(new Vector3(SizeX, SizeY, SizeZ)),
            new Quaternion(RotationX, RotationY, RotationZ, RotationW));
        placement = new SpatialBlockPlacement(BlockId, geometry, ShapeOverride);
        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsValidRotation(Quaternion value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y)
            || !float.IsFinite(value.Z) || !float.IsFinite(value.W))
            return false;

        float lengthSquared = value.LengthSquared();
        return float.IsFinite(lengthSquared) && lengthSquared >= 1e-12f;
    }
}

/// <summary>Атомарная команда размещения одного или нескольких freeform-блоков.</summary>
public sealed record ClientSpatialBlockPlaceCommand(
    string Type,
    long RequestId,
    SpatialBlockPlacementData[]? Placements)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.PlaceSpatialBlocks
        && RequestId > 0
        && Placements is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && Placements.All(placement => placement.IsValid);
}

/// <summary>Атомарная вставка смешанной группы legacy-ячеек и свободных OBB-блоков.</summary>
public sealed record ClientMixedBlockPlaceCommand(
    string Type,
    long RequestId,
    BlockEdit[]? LegacyEdits,
    SpatialBlockPlacementData[]? SpatialPlacements)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.PlaceMixedBlocks
        && RequestId > 0
        && LegacyEdits is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialPlacements is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && LegacyEdits.Length + SpatialPlacements.Length <= BlockStructure.MaximumBatchPlacementCount
        && LegacyEdits.All(edit => edit.BlockId > 0)
        && LegacyEdits.Select(edit => (edit.X, edit.Y, edit.Z)).Distinct().Count() == LegacyEdits.Length
        && SpatialPlacements.All(placement => placement.IsValid);
}

/// <summary>Команда изменения размера одного свободного экземпляра; положение рассчитывает сервер.</summary>
public sealed record ClientSpatialBlockResizeCommand(
    string Type,
    long RequestId,
    long InstanceId,
    SpatialBlockFace Face,
    float SizeX,
    float SizeY,
    float SizeZ)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.ResizeSpatialBlock
        && RequestId > 0
        && InstanceId > 0
        && Enum.IsDefined(Face)
        && BlockDimensions.IsSupported(new Vector3(SizeX, SizeY, SizeZ));
}

/// <summary>Атомарное удаление выбранных freeform-экземпляров по их стабильным InstanceId.</summary>
public sealed record ClientSpatialBlockRemoveCommand(
    string Type,
    long RequestId,
    long[]? InstanceIds)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.RemoveSpatialBlocks
        && RequestId > 0
        && InstanceIds is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && InstanceIds.All(id => id > 0)
        && InstanceIds.Distinct().Count() == InstanceIds.Length;
}

/// <summary>Атомарное удаление смешанной группы: legacy-блоки по координатам, OBB — по InstanceId.</summary>
public sealed record ClientMixedBlockRemoveCommand(
    string Type,
    long RequestId,
    BlockCell[]? LegacyCells,
    long[]? SpatialInstanceIds)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.RemoveMixedBlocks
        && RequestId > 0
        && LegacyCells is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && SpatialInstanceIds is { Length: <= BlockStructure.MaximumBatchPlacementCount }
        && LegacyCells.Length + SpatialInstanceIds.Length is > 0 and <= BlockStructure.MaximumBatchPlacementCount
        && LegacyCells.Distinct().Count() == LegacyCells.Length
        && SpatialInstanceIds.All(id => id > 0)
        && SpatialInstanceIds.Distinct().Count() == SpatialInstanceIds.Length;
}

/// <summary>Вид атомарного преобразования группы свободных OBB-блоков.</summary>
public enum SpatialBlockTransformKind
{
    Move,
    Rotate,
}

/// <summary>
/// Серверная команда преобразования группы OBB. Для Move поля X/Y/Z задают смещение;
/// для Rotate — точку поворота в локальных координатах корабля.
/// </summary>
public sealed record ClientSpatialBlockTransformCommand(
    string Type,
    long RequestId,
    long[]? InstanceIds,
    SpatialBlockTransformKind Operation,
    float X,
    float Y,
    float Z,
    BlockRotationAxis Axis = BlockRotationAxis.Z,
    int QuarterTurns = 1,
    float AngleRadians = 0f)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.TransformSpatialBlocks
        && RequestId > 0
        && InstanceIds is { Length: > 0 and <= BlockStructure.MaximumBatchPlacementCount }
        && InstanceIds.All(id => id > 0)
        && InstanceIds.Distinct().Count() == InstanceIds.Length
        && float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z)
        && float.IsFinite(AngleRadians)
        && (Operation switch
        {
            SpatialBlockTransformKind.Move =>
                AngleRadians == 0f && (X != 0f || Y != 0f || Z != 0f),
            SpatialBlockTransformKind.Rotate => Enum.IsDefined(Axis)
                && (AngleRadians == 0f
                    ? QuarterTurns is >= -3 and <= 3 and not 0
                    : QuarterTurns == 0
                        && MathF.Abs(AngleRadians) > 1e-5f
                        && MathF.Abs(AngleRadians) < MathF.Tau),
            _ => false
        });
}

/// <summary>Передаваемое состояние spatial-экземпляра в снимке мира или удалённого корабля.</summary>
/// <summary>Авторитетная группа установленного оружейного экземпляра.</summary>
public readonly record struct WeaponGroupState(
    long InstanceId,
    int Group,
    BlockCell? LegacyCell = null)
{
    public bool IsValid =>
        InstanceId > 0
        && Group is >= 1 and <= 9;
}

public readonly record struct SpatialBlockState(
    long InstanceId,
    ushort BlockId,
    ushort Health,
    float CenterX, float CenterY, float CenterZ,
    float SizeX, float SizeY, float SizeZ,
    float RotationX, float RotationY, float RotationZ, float RotationW,
    BlockShapeKind? ShapeOverride = null)
{
    public static SpatialBlockState From(SpatialBlock block)
    {
        BlockInstanceGeometry geometry = block.Geometry;
        return new SpatialBlockState(
            block.InstanceId,
            block.Block.Id,
            block.Block.Health,
            geometry.Center.X, geometry.Center.Y, geometry.Center.Z,
            geometry.Dimensions.X, geometry.Dimensions.Y, geometry.Dimensions.Z,
            geometry.Orientation.X, geometry.Orientation.Y, geometry.Orientation.Z, geometry.Orientation.W,
            block.ShapeOverride);
    }

    public bool TryToSpatialBlock(BlockRegistry registry, out SpatialBlock block)
    {
        block = default;
        if (InstanceId <= 0 || BlockId == 0 || Health == 0
            || !BlockDimensions.TryCreate(new Vector3(SizeX, SizeY, SizeZ), out BlockDimensions dimensions))
            return false;

        BlockDefinition? definition = registry.Find(BlockId);
        Vector3 center = new(CenterX, CenterY, CenterZ);
        var orientation = new Quaternion(RotationX, RotationY, RotationZ, RotationW);
        if (definition is null || definition.IsCore || !definition.CanResize
            || !definition.AllowsSize(dimensions.Value)
            || !IsFinite(center) || !IsValidRotation(orientation)
            || (ShapeOverride is not null && !Enum.IsDefined(ShapeOverride.Value)))
            return false;

        var geometry = new BlockInstanceGeometry(center, dimensions, orientation);
        block = new SpatialBlock(InstanceId, new Block(BlockId, Health), geometry, ShapeOverride);
        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsValidRotation(Quaternion value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y)
            || !float.IsFinite(value.Z) || !float.IsFinite(value.W))
            return false;

        float lengthSquared = value.LengthSquared();
        return float.IsFinite(lengthSquared) && lengthSquared >= 1e-12f;
    }
}

/// <summary>Компактное представление блочной модели одного удалённого корабля.</summary>
public sealed record RemoteShipState(
    long EntityId,
    int SizeX,
    int SizeY,
    int SizeZ,
    BlockState[] Blocks,
    SpatialBlockState[]? SpatialBlocks = null,
    long GeometryRevision = 0);

/// <summary>Изменения геометрии уже известного корабля. BlockId=0 удаляет legacy-ячейку.</summary>
public sealed record RemoteShipGeometryDelta(
    long EntityId,
    long BaseGeometryRevision,
    long GeometryRevision,
    BlockState[] BlockChanges,
    SpatialBlockState[] SpatialBlockChanges,
    long[] RemovedSpatialBlockIds);

/// <summary>Один вид ресурса в авторитетном грузовом отсеке.</summary>
public sealed record CargoResourceState(string ResourceId, int Amount);

/// <summary>Полное серверное состояние грузового отсека принадлежащего игроку корабля.</summary>
public sealed record ShipCargoState(long EntityId, int Capacity, CargoResourceState[] Resources)
{
    public bool IsValid =>
        EntityId > 0
        && Capacity is > 0 and <= ShipCargoComponent.MaximumCapacity
        && Resources is { Length: <= ShipCargoComponent.MaximumResourceKinds }
        && Resources.All(resource =>
            AsteroidComponent.IsValidResourceId(resource.ResourceId) && resource.Amount > 0)
        && Resources.Select(resource => resource.ResourceId).Distinct(StringComparer.Ordinal).Count() == Resources.Length
        && Resources.Sum(resource => (long)resource.Amount) <= Capacity;
}

/// <summary>Полное серверное состояние публичного ресурсного хранилища станции.</summary>
public sealed record StationStorageState(long EntityId, int Capacity, CargoResourceState[] Resources)
{
    public bool IsValid =>
        EntityId > 0
        && Capacity is > 0 and <= StationStorageComponent.MaximumCapacity
        && Resources is { Length: <= StationStorageComponent.MaximumResourceKinds }
        && Resources.All(resource =>
            AsteroidComponent.IsValidResourceId(resource.ResourceId) && resource.Amount > 0)
        && Resources.Select(resource => resource.ResourceId).Distinct(StringComparer.Ordinal).Count() == Resources.Length
        && Resources.Sum(resource => (long)resource.Amount) <= Capacity;
}

/// <summary>Сообщение сервера. Снимки имеют возрастающий Revision, чтобы клиент игнорировал устаревшие данные.</summary>
public sealed record ServerMessage(
    string Type,
    long RequestId = 0,
    bool Accepted = true,
    string Message = "",
    long Revision = 0,
    BlockState[]? Blocks = null,
    long EntityRevision = 0,
    EntityTransformState[]? Entities = null,
    long[]? RemovedEntityIds = null,
    long ControlledEntityId = 0,
    RemoteShipState[]? RemoteShips = null,
    SectorId? ControlledSectorId = null,
    SectorCoordinates? ControlledSectorCoordinates = null,
    SpatialBlockState[]? SpatialBlocks = null,
    RemoteShipGeometryDelta[]? RemoteShipDeltas = null,
    string? SenderName = null,
    Guid? SenderPlayerId = null,
    DateTimeOffset? SentAtUtc = null,
    ShipCargoState? Cargo = null,
    int GridSizeX = 0,
    int GridSizeY = 0,
    int GridSizeZ = 0,
    string? CorePrototypeId = null,
    Guid? BlueprintImportToken = null,
    string? BlueprintName = null,
    int BlueprintBlockCount = 0,
    float BlueprintMass = 0f,
    float BlueprintBoundsX = 0f,
    float BlueprintBoundsY = 0f,
    float BlueprintBoundsZ = 0f,
    StationStorageState? StationStorage = null,
    WeaponGroupState[]? WeaponGroups = null);
