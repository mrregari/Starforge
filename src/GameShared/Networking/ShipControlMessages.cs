using GameShared.Components;

namespace GameShared.Networking;

/// <summary>Команда клиента с нормализованным намерением управления принадлежащим ему кораблём.</summary>
public sealed record ClientShipInput(
    string Type,
    long Sequence,
    ShipControlState Input)
{
    public bool IsValid =>
        Type == NetworkMessageTypes.ShipInput
        && Sequence > 0
        && Input.IsValid;
}
