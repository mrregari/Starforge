namespace GameShared.World;

/// <summary>
/// Постоянная идентичность сектора галактики. Не связана с его координатами на карте
/// и не зависит от локальных координат объектов внутри сектора.
/// </summary>
public readonly record struct SectorId(Guid Value)
{
    public bool IsValid => Value != Guid.Empty;

    public static SectorId New() => new(Guid.NewGuid());

    public override string ToString() => Value.ToString("D");
}
