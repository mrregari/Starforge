namespace Engine.Entities;

/// <summary>
/// Выполняет зарегистрированные системы в порядке регистрации.
/// Состав систем должен оставаться неизменным во время вызова Update.
/// </summary>
public sealed class EntitySystemRunner
{
    private readonly List<IEntitySystem> _systems = [];

    public int Count => _systems.Count;

    /// <summary>Возвращает зарегистрированную систему указанного типа, если она есть.</summary>
    public T? Find<T>() where T : class, IEntitySystem =>
        _systems.OfType<T>().FirstOrDefault();

    /// <summary>Добавляет систему в конец последовательности обновления.</summary>
    public void Add(IEntitySystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        if (_systems.Contains(system))
            throw new InvalidOperationException("Эта система уже зарегистрирована.");

        _systems.Add(system);
    }

    /// <summary>Обновляет все системы для одного фиксированного шага симуляции.</summary>
    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Время шага должно быть конечным и неотрицательным.");

        entities.BeginSimulationStep();
        try
        {
            for (int i = 0; i < _systems.Count; i++)
                _systems[i].Update(entities, deltaSeconds);
        }
        finally
        {
            entities.EndSimulationStep();
        }
    }
}
