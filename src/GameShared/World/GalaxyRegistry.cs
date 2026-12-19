namespace GameShared.World;

/// <summary>
/// Реестр известных серверу секторов галактики.
/// Он отвечает за постоянные ID, координаты карты, метаданные и связи,
/// но не владеет ECS-сущностями и не управляет жизненным циклом SectorRuntime.
/// </summary>
public sealed class GalaxyRegistry
{
    public static readonly SectorId HomeSectorId = new(new Guid("10000000-0000-4000-8000-000000000001"));
    public static readonly SectorId PositiveXSectorId = new(new Guid("10000000-0000-4000-8000-000000000002"));
    public static readonly SectorId NegativeXSectorId = new(new Guid("10000000-0000-4000-8000-000000000003"));
    public static readonly SectorId PositiveYSectorId = new(new Guid("10000000-0000-4000-8000-000000000004"));
    public static readonly SectorId NegativeYSectorId = new(new Guid("10000000-0000-4000-8000-000000000005"));
    public static readonly SectorId PositiveZSectorId = new(new Guid("10000000-0000-4000-8000-000000000006"));
    public static readonly SectorId NegativeZSectorId = new(new Guid("10000000-0000-4000-8000-000000000007"));

    private readonly Dictionary<SectorId, SectorDescriptor> _sectorsById = [];
    private readonly Dictionary<SectorCoordinates, SectorId> _sectorsByCoordinates = [];
    private readonly Dictionary<SectorId, HashSet<SectorConnection>> _connectionsBySector = [];

    public int SectorCount => _sectorsById.Count;
    public IReadOnlyList<SectorDescriptor> RegisteredSectors =>
        _sectorsById.Values.OrderBy(descriptor => descriptor.Id.Value).ToArray();
    public int ConnectionCount => _connectionsBySector.Values.Sum(connections => connections.Count) / 2;

    /// <summary>
    /// Регистрирует описание сектора. ID и координаты карты должны быть уникальны,
    /// ID не может быть пустым, а тип и имя должны быть корректными.
    /// </summary>
    public bool TryRegister(SectorDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (!descriptor.Id.IsValid
            || !Enum.IsDefined(descriptor.Type)
            || string.IsNullOrWhiteSpace(descriptor.Name)
            || _sectorsById.ContainsKey(descriptor.Id)
            || _sectorsByCoordinates.ContainsKey(descriptor.Coordinates))
        {
            return false;
        }

        _sectorsById.Add(descriptor.Id, descriptor);
        _sectorsByCoordinates.Add(descriptor.Coordinates, descriptor.Id);
        _connectionsBySector.Add(descriptor.Id, []);
        return true;
    }

    public bool Contains(SectorId id) => id.IsValid && _sectorsById.ContainsKey(id);

    public bool TryGet(SectorId id, out SectorDescriptor? descriptor) =>
        _sectorsById.TryGetValue(id, out descriptor);

    public bool TryGetByCoordinates(SectorCoordinates coordinates, out SectorDescriptor? descriptor)
    {
        descriptor = null;
        return _sectorsByCoordinates.TryGetValue(coordinates, out SectorId id)
            && _sectorsById.TryGetValue(id, out descriptor);
    }

    /// <summary>
    /// Добавляет неориентированную связь. Оба конца должны быть зарегистрированы;
    /// запрещены self-link, неизвестный тип и повторная связь.
    /// </summary>
    public bool TryConnect(SectorId first, SectorId second, SectorConnectionType type)
    {
        if (first == second
            || !Enum.IsDefined(type)
            || !_connectionsBySector.TryGetValue(first, out HashSet<SectorConnection>? firstConnections)
            || !_connectionsBySector.TryGetValue(second, out HashSet<SectorConnection>? secondConnections))
        {
            return false;
        }

        SectorConnection connection = first.Value.CompareTo(second.Value) <= 0
            ? new SectorConnection(first, second, type)
            : new SectorConnection(second, first, type);

        if (firstConnections.Contains(connection) || secondConnections.Contains(connection))
            return false;

        firstConnections.Add(connection);
        secondConnections.Add(connection);
        return true;
    }

    public IReadOnlyList<SectorConnection> GetConnections(SectorId id) =>
        _connectionsBySector.TryGetValue(id, out HashSet<SectorConnection>? connections)
            ? connections.ToArray()
            : Array.Empty<SectorConnection>();

    /// <summary>
    /// Небольшая фиксированная галактика для разработки и сетевых тестов.
    /// Это настоящие зарегистрированные описания секторов, а не генератор галактики.
    /// </summary>
    public static GalaxyRegistry CreateDevelopmentRegistry()
    {
        var registry = new GalaxyRegistry();
        RegisterOrThrow(registry, new SectorDescriptor(
            HomeSectorId, new SectorCoordinates(0, 0, 0), SectorType.StarSystem, 1001, "Домашняя система"));
        RegisterOrThrow(registry, new SectorDescriptor(
            PositiveXSectorId, new SectorCoordinates(1, 0, 0), SectorType.DeepSpace, 1002, "Сектор +X"));
        RegisterOrThrow(registry, new SectorDescriptor(
            NegativeXSectorId, new SectorCoordinates(-1, 0, 0), SectorType.DeepSpace, 1003, "Сектор -X"));
        RegisterOrThrow(registry, new SectorDescriptor(
            PositiveYSectorId, new SectorCoordinates(0, 1, 0), SectorType.Nebula, 1004, "Сектор +Y"));
        RegisterOrThrow(registry, new SectorDescriptor(
            NegativeYSectorId, new SectorCoordinates(0, -1, 0), SectorType.DeepSpace, 1005, "Сектор -Y"));
        RegisterOrThrow(registry, new SectorDescriptor(
            PositiveZSectorId, new SectorCoordinates(0, 0, 1), SectorType.Anomaly, 1006, "Сектор +Z"));
        RegisterOrThrow(registry, new SectorDescriptor(
            NegativeZSectorId, new SectorCoordinates(0, 0, -1), SectorType.DeepSpace, 1007, "Сектор -Z"));
        return registry;
    }

    private static void RegisterOrThrow(GalaxyRegistry registry, SectorDescriptor descriptor)
    {
        if (!registry.TryRegister(descriptor))
            throw new InvalidOperationException($"Не удалось зарегистрировать сектор {descriptor.Id}.");
    }
}
