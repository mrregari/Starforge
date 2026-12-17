using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Engine.Prototypes;

/// <summary>Загрузка YAML-прототипов, проверка ссылок и разрешение наследования.</summary>
public sealed class PrototypeManager
{
    private readonly Dictionary<string, PrototypeDocument> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PrototypeDefinition> _resolved = new(StringComparer.Ordinal);
    private readonly IDeserializer _deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithDuplicateKeyChecking()
        .WithMaximumRecursion(64)
        .Build();

    public int Count => _documents.Count;

    /// <summary>Идентификаторы всех загруженных прототипов (в том числе абстрактных).</summary>
    public IEnumerable<string> Ids => _documents.Keys;

    /// <summary>
    /// Загружает все .yml и .yaml из каталога и его подкаталогов.
    /// Для каталога модификации передайте allowOverrides=true, чтобы заменить прототипы базовой игры.
    /// </summary>
    public int LoadDirectory(string directoryPath, bool allowOverrides = false, Action<PrototypeManager>? validate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!Directory.Exists(directoryPath))
            throw new DirectoryNotFoundException($"Каталог прототипов не найден: {directoryPath}");

        var files = Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Сначала разбираем все файлы. Ошибка YAML не оставит менеджер частично загруженным.
        var parsed = new List<(string Source, PrototypeDocument Document)>(files.Length);
        foreach (string file in files)
        {
            string yaml = File.ReadAllText(file);
            parsed.Add((file, Deserialize(yaml, file)));
        }

        var idsInBatch = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source, document) in parsed)
        {
            ValidateDocument(document, source);
            if (!idsInBatch.Add(document.Id))
                throw new InvalidDataException($"Прототип «{document.Id}» объявлен несколько раз в каталоге {directoryPath}.");
            if (!allowOverrides && _documents.ContainsKey(document.Id))
                throw new InvalidDataException($"Прототип «{document.Id}» уже загружен. Для переопределения используйте allowOverrides=true.");
        }

        var previousDocuments = new Dictionary<string, PrototypeDocument>(_documents, StringComparer.Ordinal);
        foreach (var (_, document) in parsed)
            _documents[document.Id] = document;

        _resolved.Clear();
        try
        {
            ValidateAll();
            validate?.Invoke(this);
        }
        catch
        {
            _documents.Clear();
            foreach (var (id, document) in previousDocuments)
                _documents.Add(id, document);
            _resolved.Clear();
            throw;
        }

        return parsed.Count;
    }

    /// <summary>Загружает один YAML-документ. Удобно для тестов и встроенных прототипов.</summary>
    public void LoadYaml(string yaml, string source = "<память>", bool allowOverride = false)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var document = Deserialize(yaml, source);
        ValidateDocument(document, source);

        if (!allowOverride && _documents.ContainsKey(document.Id))
            throw new InvalidDataException($"Прототип «{document.Id}» уже загружен.");

        _documents[document.Id] = document;
        _resolved.Clear();
    }

    public bool Contains(string id) => _documents.ContainsKey(id);

    /// <summary>Проверяет все прототипы, включая наличие родителей и отсутствие циклов.</summary>
    public void ValidateAll()
    {
        foreach (string id in _documents.Keys)
            _ = Get(id);
    }

    /// <summary>Возвращает прототип с уже объединёнными компонентами родителей.</summary>
    public PrototypeDefinition Get(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Resolve(id, new HashSet<string>(StringComparer.Ordinal));
    }

    public bool TryGet(string id, out PrototypeDefinition? prototype)
    {
        if (!_documents.ContainsKey(id))
        {
            prototype = null;
            return false;
        }

        prototype = Get(id);
        return true;
    }

    private PrototypeDefinition Resolve(string id, HashSet<string> visiting)
    {
        if (_resolved.TryGetValue(id, out var cached))
            return cached;
        if (!_documents.TryGetValue(id, out var document))
            throw new KeyNotFoundException($"Родительский или запрошенный прототип «{id}» не найден.");
        if (!visiting.Add(id))
            throw new InvalidDataException($"Обнаружен цикл наследования прототипов: {string.Join(" -> ", visiting)} -> {id}.");

        string? name = document.Name;
        var components = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(document.Parent))
        {
            var parent = Resolve(document.Parent, visiting);
            name ??= parent.Name;
            foreach (var component in parent.Components)
                components[component.Type] = component.Properties.ToDictionary(
                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }

        foreach (var component in document.Components ?? [])
        {
            if (!components.TryGetValue(component.Type, out var properties))
            {
                properties = new Dictionary<string, string>(StringComparer.Ordinal);
                components.Add(component.Type, properties);
            }

            foreach (var (key, value) in component.Properties ?? [])
                properties[key] = value;
        }

        visiting.Remove(id);

        var resolvedComponents = components
            .Select(pair => new PrototypeComponentDefinition(pair.Key,
                new Dictionary<string, string>(pair.Value, StringComparer.Ordinal)))
            .ToArray();

        var result = new PrototypeDefinition(document.Id, document.Parent, document.Abstract, name, resolvedComponents);
        _resolved.Add(id, result);
        return result;
    }

    private PrototypeDocument Deserialize(string yaml, string source)
    {
        try
        {
            return _deserializer.Deserialize<PrototypeDocument>(yaml)
                ?? throw new InvalidDataException($"Пустой YAML-документ: {source}");
        }
        catch (Exception exception) when (exception is not InvalidDataException)
        {
            throw new InvalidDataException($"Не удалось прочитать прототип из {source}: {exception.Message}", exception);
        }
    }

    private static void ValidateDocument(PrototypeDocument document, string source)
    {
        if (string.IsNullOrWhiteSpace(document.Id))
            throw new InvalidDataException($"В {source} не указан id прототипа.");
        if (document.Components is null)
            return;

        var componentTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in document.Components)
        {
            if (string.IsNullOrWhiteSpace(component.Type))
                throw new InvalidDataException($"В прототипе «{document.Id}» из {source} найден компонент без type.");
            if (!componentTypes.Add(component.Type))
                throw new InvalidDataException($"В прототипе «{document.Id}» компонент «{component.Type}» объявлен дважды.");
            if (component.Properties?.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) == true)
                throw new InvalidDataException($"В прототипе «{document.Id}» есть пустое имя или значение свойства компонента «{component.Type}».");
        }
    }

}

// DTO для YAML. Свойства должны иметь публичные set, чтобы их заполнил YamlDotNet.
internal sealed class PrototypeDocument
{
    public PrototypeDocument() { }

    public string Id { get; set; } = string.Empty;
    public string? Parent { get; set; }
    public bool Abstract { get; set; }
    public string? Name { get; set; }
    public List<ComponentDocument>? Components { get; set; }
}

internal sealed class ComponentDocument
{
    public ComponentDocument() { }

    public string Type { get; set; } = string.Empty;
    public Dictionary<string, string>? Properties { get; set; }
}
