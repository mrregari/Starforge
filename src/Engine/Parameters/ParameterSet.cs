namespace Engine.Parameters;

/// <summary>Набор параметров, которые можно добавлять и менять во время выполнения.</summary>
public sealed class ParameterSet
{
    private readonly Dictionary<string, ParameterValue> _values = new(StringComparer.Ordinal);

    public int Count => _values.Count;
    public IEnumerable<string> Names => _values.Keys;
    public IEnumerable<KeyValuePair<string, ParameterValue>> Entries => _values;

    public void Set(string name, ParameterValue value)
    {
        ValidateName(name);
        _values[name] = value;
    }

    public bool TryGet(string name, out ParameterValue value) =>
        _values.TryGetValue(name, out value);

    public ParameterValue Get(string name) =>
        _values.TryGetValue(name, out var value)
            ? value
            : throw new KeyNotFoundException($"Параметр «{name}» не найден.");

    public bool Remove(string name) => _values.Remove(name);
    public bool Contains(string name) => _values.ContainsKey(name);

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Имя параметра не может быть пустым.", nameof(name));
    }
}
