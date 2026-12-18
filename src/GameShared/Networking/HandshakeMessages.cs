using Engine.Structures;
using GameShared.World;

namespace GameShared.Networking;

/// <summary>Версия формата сетевого протокола. Меняется при несовместимых изменениях сообщений.</summary>
public static class NetworkProtocol
{
    public const int Version = 15;
}

public static class NetworkMessageTypes
{
    public const string PlaceBlock = "placeBlock";
    public const string RemoveBlock = "removeBlock";
    public const string BatchEditBlocks = "batchEditBlocks";
    public const string MoveBlocks = "moveBlocks";
    public const string RotateBlocks = "rotateBlocks";
    public const string WorldSnapshot = "worldSnapshot";
    public const string WorldDelta = "worldDelta";
    public const string CommandResult = "commandResult";
    public const string ConnectionClosed = "connectionClosed";
    public const string EntitySnapshot = "entitySnapshot";
    public const string EntityDelta = "entityDelta";
    public const string ShipInput = "shipInput";
    public const string ChangeMode = "changeMode";
    public const string ChangeSector = "changeSector";
    public const string DamageBlock = "damageBlock";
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

/// <summary>Первое сообщение клиента после TCP-подключения.</summary>
public sealed record ClientHandshake(int ProtocolVersion, string ContentHash);

/// <summary>Ответ сервера на согласование версии протокола и игрового контента.</summary>
public sealed record ServerHandshakeResponse(
    bool Accepted,
    int ProtocolVersion,
    string ContentHash,
    string Message);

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
    ushort BlockId);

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

/// <summary>Компактное представление блочной модели одного удалённого корабля.</summary>
public sealed record RemoteShipState(long EntityId, int SizeX, int SizeY, int SizeZ, BlockState[] Blocks);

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
    SectorCoordinates? ControlledSectorCoordinates = null);
