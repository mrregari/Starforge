namespace Engine.Prototypes;

/// <summary>Разрешённый прототип после применения всей цепочки родителей.</summary>
public sealed class PrototypeDefinition
{
    internal PrototypeDefinition(string id, string? parent, bool isAbstract, string? name,
        IReadOnlyList<PrototypeComponentDefinition> components)
    {
        Id = id;
        Parent = parent;
        IsAbstract = isAbstract;
        Name = name;
        Components = components;
    }

    public string Id { get; }
    public string? Parent { get; }
    public bool IsAbstract { get; }
    public string? Name { get; }
    public IReadOnlyList<PrototypeComponentDefinition> Components { get; }
}

/// <summary>Настройки одного компонента в прототипе. Значения YAML хранятся как строки и разбираются фабрикой.</summary>
public sealed class PrototypeComponentDefinition
{
    internal PrototypeComponentDefinition(string type, IReadOnlyDictionary<string, string> properties)
    {
        Type = type;
        Properties = properties;
    }

    public string Type { get; }
    public IReadOnlyDictionary<string, string> Properties { get; }
}
