namespace Engine.Entities;

/// <summary>Система симуляции, обрабатывающая сущности одного игрового мира.</summary>
public interface IEntitySystem
{
    /// <param name="entities">Сущности мира, которыми управляет эта система.</param>
    /// <param name="deltaSeconds">Длительность фиксированного шага симуляции в секундах.</param>
    void Update(EntityManager entities, float deltaSeconds);
}
