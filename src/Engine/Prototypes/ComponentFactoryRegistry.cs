using Engine.Entities;

namespace Engine.Prototypes;

/// <summary>Универсальная связь имени компонента в прототипе с фабрикой его экземпляра.</summary>
public sealed class ComponentFactoryRegistry
{
    private readonly Dictionary<string, Func<IReadOnlyDictionary<string, string>, IComponent>> _factories =
        new(StringComparer.Ordinal);

    public void Register<TComponent>(string prototypeType,
        Func<IReadOnlyDictionary<string, string>, TComponent> factory)
        where TComponent : class, IComponent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prototypeType);
        ArgumentNullException.ThrowIfNull(factory);
        if (!_factories.TryAdd(prototypeType, properties => factory(properties)))
            throw new InvalidOperationException($"Фабрика компонента «{prototypeType}» уже зарегистрирована.");
    }

    public IComponent Create(PrototypeComponentDefinition definition)
    {
        if (!_factories.TryGetValue(definition.Type, out var factory))
            throw new InvalidOperationException($"Не зарегистрирована фабрика компонента «{definition.Type}».");
        return factory(definition.Properties);
    }

    /// <summary>
    /// Проверяет каждый компонент каждого прототипа, включая абстрактные.
    /// Фабрики должны создавать объекты без побочных эффектов.
    /// </summary>
    public void ValidateAll(PrototypeManager prototypes)
    {
        ArgumentNullException.ThrowIfNull(prototypes);

        foreach (string prototypeId in prototypes.Ids.Order(StringComparer.Ordinal))
        {
            PrototypeDefinition prototype = prototypes.Get(prototypeId);
            foreach (PrototypeComponentDefinition component in prototype.Components)
            {
                try
                {
                    _ = Create(component);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException
                    and not StackOverflowException
                    and not AccessViolationException)
                {
                    throw new InvalidDataException(
                        $"Ошибка в прототипе «{prototype.Id}», компоненте «{component.Type}»: {exception.Message}",
                        exception);
                }
            }
        }
    }
}
