namespace Engine.Entities;

/// <summary>
/// Явно описывает источники и каналы состояния ECS-компонента.
/// Флаги независимы: runtime-состояние может одновременно иметь prototype default,
/// wire representation и snapshot codec.
/// </summary>
[Flags]
public enum ComponentLifecyclePolicy
{
    None = 0,

    /// <summary>Компонент может быть создан из данных entity prototype.</summary>
    Prototype = 1 << 0,

    /// <summary>Изменяемое состояние компонента имеет явное сетевое представление.</summary>
    Replicated = 1 << 1,

    /// <summary>Изменяемое состояние компонента включено в явный sector snapshot codec.</summary>
    Persisted = 1 << 2,

    /// <summary>Компонент восстанавливается из других сохранённых/прототипных данных.</summary>
    Derived = 1 << 3,

    /// <summary>Компонент предназначен для временного runtime-состояния и не сохраняется.</summary>
    Transient = 1 << 4
}

/// <summary>Контракт жизненного цикла конкретного ECS-компонента.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ComponentLifecycleAttribute : Attribute
{
    private const ComponentLifecyclePolicy KnownPolicies =
        ComponentLifecyclePolicy.Prototype
        | ComponentLifecyclePolicy.Replicated
        | ComponentLifecyclePolicy.Persisted
        | ComponentLifecyclePolicy.Derived
        | ComponentLifecyclePolicy.Transient;

    public ComponentLifecycleAttribute(ComponentLifecyclePolicy policy)
    {
        if (policy == ComponentLifecyclePolicy.None || (policy & ~KnownPolicies) != 0)
            throw new ArgumentOutOfRangeException(nameof(policy), "У компонента должна быть указана известная lifecycle policy.");

        if ((policy & ComponentLifecyclePolicy.Persisted) != 0
            && (policy & (ComponentLifecyclePolicy.Derived | ComponentLifecyclePolicy.Transient)) != 0)
        {
            throw new ArgumentException(
                "Derived и Transient компоненты не могут одновременно объявляться Persisted.",
                nameof(policy));
        }

        if ((policy & ComponentLifecyclePolicy.Derived) != 0
            && (policy & ComponentLifecyclePolicy.Transient) != 0)
        {
            throw new ArgumentException(
                "Компонент не может одновременно быть Derived и Transient.",
                nameof(policy));
        }

        Policy = policy;
    }

    public ComponentLifecyclePolicy Policy { get; }
}
