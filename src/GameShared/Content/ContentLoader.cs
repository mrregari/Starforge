using System.Security.Cryptography;
using System.Text;
using Engine.Prototypes;
using Engine.Structures;

namespace GameShared.Content;

/// <summary>
/// Единая загрузка контента для клиента и сервера. YAML читается только при запуске процесса.
/// </summary>
public static class ContentLoader
{
    public static GameContent Load(
        string? contentRoot = null,
        Action<ComponentFactoryRegistry>? configureComponentFactories = null)
    {
        string root = contentRoot is null ? FindContentRoot() : Path.GetFullPath(contentRoot);
        string prototypesPath = Path.Combine(root, "Data", "Prototypes");
        if (!Directory.Exists(prototypesPath))
            throw new DirectoryNotFoundException($"Не найден каталог прототипов: {prototypesPath}");

        var prototypes = new PrototypeManager();
        var componentFactories = GameComponentFactories.CreateDefault(configureComponentFactories);
        int baseCount = prototypes.LoadDirectory(prototypesPath, validate: componentFactories.ValidateAll);
        Console.WriteLine($"Прототипы: загружено файлов базовой игры: {baseCount}");

        string modsRoot = Path.Combine(root, "Mods");
        if (Directory.Exists(modsRoot))
        {
            foreach (string mod in Directory.EnumerateDirectories(modsRoot).Order(StringComparer.Ordinal))
            {
                string modPrototypes = Path.Combine(mod, "Prototypes");
                if (!Directory.Exists(modPrototypes))
                    continue;

                // Ошибка отдельного мода не должна ломать загрузку остального контента.
                try
                {
                    int count = prototypes.LoadDirectory(
                        modPrototypes,
                        allowOverrides: true,
                        validate: componentFactories.ValidateAll);
                    Console.WriteLine($"Мод «{Path.GetFileName(mod)}»: загружено файлов: {count}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Мод «{Path.GetFileName(mod)}» пропущен: {exception.Message}");
                }
            }
        }

        var blocks = BlockRegistry.Build(prototypes, componentFactories);
        string hash = ContentHash.Compute(prototypes);

        Console.WriteLine($"Типов блоков: {blocks.All.Count}, доступно для стройки: {blocks.Buildable.Count}");
        Console.WriteLine($"SHA-256 контента: {hash}");

        return new GameContent(prototypes, blocks, componentFactories, hash);
    }

    private static string FindContentRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Data", "Prototypes")))
                return directory.FullName;
        }

        if (Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "Data", "Prototypes")))
            return Directory.GetCurrentDirectory();

        throw new DirectoryNotFoundException(
            "Не найден каталог Data/Prototypes. Запустите клиент или сервер из папки проекта либо передайте contentRoot.");
    }
}

/// <summary>Детерминированный отпечаток эффективных прототипов после применения наследования и модов.</summary>
internal static class ContentHash
{
    public static string Compute(PrototypeManager prototypes)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            string[] ids = prototypes.Ids.Order(StringComparer.Ordinal).ToArray();
            writer.Write(ids.Length);

            foreach (string id in ids)
            {
                var prototype = prototypes.Get(id);
                writer.Write(prototype.Id);
                writer.Write(prototype.Parent ?? string.Empty);
                writer.Write(prototype.IsAbstract);
                writer.Write(prototype.Name ?? string.Empty);

                var components = prototype.Components
                    .OrderBy(component => component.Type, StringComparer.Ordinal)
                    .ToArray();
                writer.Write(components.Length);

                foreach (var component in components)
                {
                    writer.Write(component.Type);
                    var properties = component.Properties
                        .OrderBy(property => property.Key, StringComparer.Ordinal)
                        .ToArray();
                    writer.Write(properties.Length);

                    foreach (var property in properties)
                    {
                        writer.Write(property.Key);
                        writer.Write(property.Value);
                    }
                }
            }
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
}
