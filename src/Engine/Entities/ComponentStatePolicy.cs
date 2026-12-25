using System.Collections.Concurrent;
using System.Reflection;

namespace Engine.Entities;

/// <summary>
/// Describes which lifecycle contracts apply to an ECS component.
/// Flags are independent: prototype-defined values can also become mutable runtime state.
/// </summary>
[Flags]
public enum ComponentStatePolicy
{
    None = 0,
    /// <summary>Values originate in YAML/prototype configuration and initialize component state.</summary>
    PrototypeData = 1 << 0,
    /// <summary>Mutable or derived state owned by the live simulation.</summary>
    RuntimeState = 1 << 1,
    /// <summary>A projection is sent through an explicit network message codec.</summary>
    Replicated = 1 << 2,
    /// <summary>State is included through an explicit versioned persistence codec.</summary>
    Persisted = 1 << 3
}

/// <summary>Declares the lifecycle contract for one concrete ECS component type.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ComponentStatePolicyAttribute(ComponentStatePolicy policy) : Attribute
{
    public ComponentStatePolicy Policy { get; } = policy;
}

/// <summary>
/// Validates component policy declarations. This metadata never creates an automatic serializer
/// or network message: persistence and replication continue to use explicit allowlisted codecs.
/// </summary>
public static class ComponentStatePolicyContract
{
    private const ComponentStatePolicy AllPolicies =
        ComponentStatePolicy.PrototypeData
        | ComponentStatePolicy.RuntimeState
        | ComponentStatePolicy.Replicated
        | ComponentStatePolicy.Persisted;

    private static readonly ConcurrentDictionary<Type, ComponentStatePolicy> Policies = new();

    public static ComponentStatePolicy GetRequiredPolicy(Type componentType)
    {
        ArgumentNullException.ThrowIfNull(componentType);
        if (!componentType.IsClass || componentType.IsAbstract
            || !typeof(IComponent).IsAssignableFrom(componentType))
        {
            throw new ArgumentException(
                $"Тип {componentType.FullName} не является конкретным ECS-компонентом.",
                nameof(componentType));
        }

        return Policies.GetOrAdd(componentType, static type =>
        {
            ComponentStatePolicyAttribute? declaration =
                type.GetCustomAttribute<ComponentStatePolicyAttribute>(inherit: false);
            if (declaration is null)
            {
                throw new InvalidOperationException(
                    $"Для ECS-компонента {type.FullName} не объявлена ComponentStatePolicyAttribute.");
            }

            ValidatePolicy(type, declaration.Policy);
            return declaration.Policy;
        });
    }

    public static ComponentStatePolicy GetRequiredPolicy<TComponent>()
        where TComponent : class, IComponent =>
        GetRequiredPolicy(typeof(TComponent));

    public static void RequirePolicy<TComponent>(ComponentStatePolicy required)
        where TComponent : class, IComponent
    {
        if (required == ComponentStatePolicy.None || (required & ~AllPolicies) != 0)
            throw new ArgumentOutOfRangeException(nameof(required));

        ComponentStatePolicy actual = GetRequiredPolicy<TComponent>();
        if ((actual & required) != required)
        {
            throw new InvalidOperationException(
                $"Компонент {typeof(TComponent).FullName} объявлен с политикой {actual}, " +
                $"но для операции требуется {required}.");
        }
    }

    /// <summary>Проверяет декларации всех concrete IComponent типов указанной сборки.</summary>
    public static void ValidateAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        foreach (Type componentType in assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IComponent).IsAssignableFrom(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            _ = GetRequiredPolicy(componentType);
        }
    }

    private static void ValidatePolicy(Type componentType, ComponentStatePolicy policy)
    {
        if (policy == ComponentStatePolicy.None || (policy & ~AllPolicies) != 0)
        {
            throw new InvalidOperationException(
                $"Компонент {componentType.FullName} объявляет пустую или неизвестную ComponentStatePolicy: {policy}.");
        }

        if ((policy & (ComponentStatePolicy.Replicated | ComponentStatePolicy.Persisted)) != 0
            && (policy & ComponentStatePolicy.RuntimeState) == 0)
        {
            throw new InvalidOperationException(
                $"Компонент {componentType.FullName}: Replicated/Persisted требуют RuntimeState.");
        }

        if ((policy & (ComponentStatePolicy.PrototypeData | ComponentStatePolicy.RuntimeState)) == 0)
        {
            throw new InvalidOperationException(
                $"Компонент {componentType.FullName} должен быть объявлен как PrototypeData и/или RuntimeState.");
        }
    }
}
