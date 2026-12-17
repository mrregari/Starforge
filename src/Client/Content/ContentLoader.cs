using Engine.Prototypes;
using Engine.Structures;

namespace Starforge.Client;

/// <summary>
/// Загружает данные игры из YAML: базовые прототипы из Data/Prototypes и прототипы модов из Mods/*/Prototypes.
/// Каталог с данными ищется от папки программы вверх, поэтому запуск работает из любой текущей папки.
/// </summary>
public static class ContentLoader
{
    public static BlockRegistry LoadBlocks()
    {
        string root = FindContentRoot();
        var prototypes = new PrototypeManager();

        int baseCount = prototypes.LoadDirectory(Path.Combine(root, "Data", "Prototypes"));
        Console.WriteLine($"Прототипы: загружено файлов базовой игры: {baseCount}");

        string modsRoot = Path.Combine(root, "Mods");
        if (Directory.Exists(modsRoot))
        {
            foreach (string mod in Directory.EnumerateDirectories(modsRoot).Order(StringComparer.Ordinal))
            {
                string modPrototypes = Path.Combine(mod, "Prototypes");
                if (!Directory.Exists(modPrototypes))
                    continue;

                // Ошибка в моде не должна ломать игру: LoadDirectory откатывает свои изменения, мод просто пропускается.
                try
                {
                    int count = prototypes.LoadDirectory(modPrototypes, allowOverrides: true);
                    Console.WriteLine($"Мод «{Path.GetFileName(mod)}»: загружено файлов: {count}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Мод «{Path.GetFileName(mod)}» пропущен: {exception.Message}");
                }
            }
        }

        var registry = BlockRegistry.Build(prototypes, ComponentFactoryRegistry.CreateDefault());
        Console.WriteLine($"Типов блоков: {registry.All.Count}, доступно для стройки: {registry.Buildable.Count}");
        return registry;
    }

    private static string FindContentRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Data", "Prototypes")))
                return directory.FullName;
        }

        // Запасной вариант: текущая папка (если программу запустили из корня проекта).
        if (Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "Data", "Prototypes")))
            return Directory.GetCurrentDirectory();

        throw new DirectoryNotFoundException(
            "Не найден каталог Data/Prototypes. Запускайте игру из папки проекта (./run-client.sh).");
    }
}
