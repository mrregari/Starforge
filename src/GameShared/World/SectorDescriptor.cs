namespace GameShared.World;

/// <summary>Классификация сектора для карты, генерации и игровых правил.</summary>
public enum SectorType
{
    DeepSpace,
    StarSystem,
    Nebula,
    Anomaly,
    Special
}

/// <summary>Тип постоянной связи между двумя секторами галактики.</summary>
public enum SectorConnectionType
{
    HyperjumpRoute,
    Gate
}

/// <summary>Неориентированная связь между двумя зарегистрированными секторами.</summary>
public readonly record struct SectorConnection(SectorId First, SectorId Second, SectorConnectionType Type);

/// <summary>
/// Постоянное описание сектора. Coordinates используются только на карте галактики;
/// Seed предназначен для будущей детерминированной генерации содержимого сектора.
/// </summary>
public sealed record SectorDescriptor(
    SectorId Id,
    SectorCoordinates Coordinates,
    SectorType Type,
    long Seed,
    string Name);
