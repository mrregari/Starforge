using System.Collections.Concurrent;

namespace Engine.Structures;

/// <summary>Элемент локальной библиотеки portable blueprints.</summary>
public sealed record ShipBlueprintFileEntry(
    Guid Id,
    string Name,
    DateTimeOffset CreatedAtUtc,
    int BlockCount,
    long FileSizeBytes,
    bool IsValid,
    string? Error);

/// <summary>
/// Ограниченное файловое хранилище portable blueprint-документов.
/// Пользовательские имена никогда не используются как части пути: каждый файл адресуется GUID.
/// Запись выполняется во временный файл с последующей атомарной заменой.
/// </summary>
public sealed class ShipBlueprintFileStore
{
    public const string FileExtension = ".sfblueprint";
    public const int MaximumFileCount = 4096;

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _rootDirectory;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _fileLocks = new();
    private readonly SemaphoreSlim _libraryLock = new(1, 1);

    public ShipBlueprintFileStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
    }

    /// <summary>Создаёт новый документ с автоматически назначенным GUID и не перезаписывает существующий файл.</summary>
    public async Task<Guid> SaveNewAsync(
        ShipBlueprintDocument document,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] contents = ShipBlueprintService.Serialize(document);
        await _libraryLock.WaitAsync(cancellationToken);
        try
        {
            EnsurePrivateDirectory();
            if (CountBlueprintFiles() >= MaximumFileCount)
                throw new InvalidOperationException(
                    $"В библиотеке уже находится максимальное количество чертежей: {MaximumFileCount}.");

            // Коллизия GUID практически невозможна, но Move без overwrite оставляет
            // файловой системе последнюю линию защиты от случайной перезаписи.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Guid id = Guid.NewGuid();
                SemaphoreSlim gate = _fileLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(cancellationToken);
                try
                {
                    string destination = GetPath(id);
                    if (File.Exists(destination))
                        continue;

                    try
                    {
                        await WriteAtomicallyAsync(destination, contents, overwrite: false, cancellationToken);
                        return id;
                    }
                    catch (IOException) when (File.Exists(destination))
                    {
                        // GUID collision across processes: retry with a new identifier.
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            throw new IOException("Не удалось назначить уникальный идентификатор чертежа.");
        }
        finally
        {
            _libraryLock.Release();
        }
    }

    /// <summary>Сохраняет документ под известным GUID; существующая версия заменяется атомарно.</summary>
    public async Task SaveAsync(
        Guid id,
        ShipBlueprintDocument document,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] contents = ShipBlueprintService.Serialize(document);
        await _libraryLock.WaitAsync(cancellationToken);
        try
        {
            SemaphoreSlim gate = _fileLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsurePrivateDirectory();
                string destination = GetPath(id);
                bool exists = File.Exists(destination);
                if (exists)
                    RejectReparsePoint(destination);
                else if (CountBlueprintFiles() >= MaximumFileCount)
                    throw new InvalidOperationException(
                        $"В библиотеке уже находится максимальное количество чертежей: {MaximumFileCount}.");

                await WriteAtomicallyAsync(destination, contents, overwrite: true, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _libraryLock.Release();
        }
    }

    /// <summary>Переименовывает запись без смены GUID и времени создания; JSON заменяется атомарно.</summary>
    public async Task<bool> RenameAsync(
        Guid id,
        string name,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            throw new InvalidDataException("Имя чертежа должно содержать от 1 до 128 символов.");

        await _libraryLock.WaitAsync(cancellationToken);
        try
        {
            SemaphoreSlim gate = _fileLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsurePrivateDirectory();
                string path = GetPath(id);
                if (!File.Exists(path))
                    return false;

                RejectReparsePoint(path);
                byte[] currentContents = await ReadBoundedFileAsync(path, cancellationToken);
                ShipBlueprintDocument current = ShipBlueprintService.Deserialize(currentContents);
                ShipBlueprintDocument renamed = current with { Name = name.Trim() };
                byte[] updatedContents = ShipBlueprintService.Serialize(renamed);
                await WriteAtomicallyAsync(path, updatedContents, overwrite: true, cancellationToken);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _libraryLock.Release();
        }
    }

    /// <summary>Загружает и структурно проверяет документ. Совместимость с модами проверяется отдельно.</summary>
    public async Task<ShipBlueprintDocument?> LoadAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        SemaphoreSlim gate = _fileLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ValidatePrivateDirectoryIfExists())
                return null;

            string path = GetPath(id);
            if (!File.Exists(path))
                return null;

            RejectReparsePoint(path);
            byte[] contents = await ReadBoundedFileAsync(path, cancellationToken);
            return ShipBlueprintService.Deserialize(contents);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Загружает чертёж и проверяет PrototypeId/размеры в текущем BlockRegistry.</summary>
    public async Task<ShipBlueprintDocument?> LoadCompatibleAsync(
        Guid id,
        BlockRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ShipBlueprintDocument? document = await LoadAsync(id, cancellationToken);
        if (document is not null)
            ShipBlueprintService.Validate(document, registry);
        return document;
    }

    /// <summary>
    /// Возвращает список библиотеки. Повреждённые или несовместимые JSON-файлы не скрывают
    /// остальные записи: они отображаются как invalid entries с диагностикой.
    /// </summary>
    public async Task<IReadOnlyList<ShipBlueprintFileEntry>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsurePrivateDirectory();

        string[] paths = Directory.EnumerateFiles(
                _rootDirectory,
                "*" + FileExtension,
                SearchOption.TopDirectoryOnly)
            .Where(path => Guid.TryParseExact(
                Path.GetFileNameWithoutExtension(path), "N", out _))
            .Order(StringComparer.Ordinal)
            .Take(MaximumFileCount + 1)
            .ToArray();

        if (paths.Length > MaximumFileCount)
            throw new InvalidDataException(
                $"В библиотеке находится больше разрешённых {MaximumFileCount} чертежей.");

        var entries = new List<ShipBlueprintFileEntry>(paths.Length);
        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N");
            long fileSize = 0;
            try
            {
                RejectReparsePoint(path);
                var info = new FileInfo(path);
                fileSize = info.Length;
                ShipBlueprintDocument document = await LoadAsync(id, cancellationToken)
                    ?? throw new FileNotFoundException("Файл чертежа исчез во время чтения.");

                entries.Add(new ShipBlueprintFileEntry(
                    id,
                    document.Name,
                    document.CreatedAtUtc,
                    document.Blocks.Length,
                    fileSize,
                    IsValid: true,
                    Error: null));
            }
            catch (Exception exception) when (
                exception is InvalidDataException
                    || exception is IOException
                    || exception is UnauthorizedAccessException)
            {
                entries.Add(new ShipBlueprintFileEntry(
                    id,
                    id.ToString("N"),
                    DateTimeOffset.MinValue,
                    BlockCount: 0,
                    fileSize,
                    IsValid: false,
                    Error: GetSafeErrorMessage(exception)));
            }
        }

        return entries
            .OrderByDescending(entry => entry.IsValid ? entry.CreatedAtUtc : DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Id)
            .ToArray();
    }

    /// <summary>
    /// Возвращает библиотеку с дополнительной проверкой совместимости текущих PrototypeId и размеров.
    /// Несовместимые записи остаются в списке, но помечаются как недоступные для предпросмотра/импорта.
    /// </summary>
    public async Task<IReadOnlyList<ShipBlueprintFileEntry>> ListCompatibleAsync(
        BlockRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        IReadOnlyList<ShipBlueprintFileEntry> source = await ListAsync(cancellationToken);
        var result = new List<ShipBlueprintFileEntry>(source.Count);

        foreach (ShipBlueprintFileEntry entry in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.IsValid)
            {
                result.Add(entry);
                continue;
            }

            try
            {
                ShipBlueprintDocument? document = await LoadCompatibleAsync(entry.Id, registry, cancellationToken);
                result.Add(document is null
                    ? entry with { IsValid = false, Error = "Файл чертежа не найден." }
                    : entry);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                result.Add(entry with
                {
                    IsValid = false,
                    Error = "Чертёж несовместим с текущими прототипами или размерами блоков."
                });
            }
        }

        return result;
    }

    /// <summary>Удаляет только файл с GUID-именем; ссылки на внешние файлы отклоняются.</summary>
    public async Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        await _libraryLock.WaitAsync(cancellationToken);
        try
        {
            SemaphoreSlim gate = _fileLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ValidatePrivateDirectoryIfExists())
                    return false;

                string path = GetPath(id);
                if (!File.Exists(path))
                    return false;

                RejectReparsePoint(path);
                File.Delete(path);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _libraryLock.Release();
        }
    }

    /// <summary>Экспортирует чертёж в выбранный пользователем файл вне локальной библиотеки.</summary>
    public async Task ExportAsync(
        Guid id,
        string destinationPath,
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destination = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), FileExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Файл экспорта должен иметь расширение {FileExtension}.");
        EnsureOutsideLibrary(destination);
        cancellationToken.ThrowIfCancellationRequested();

        ShipBlueprintDocument? document = await LoadAsync(id, cancellationToken);
        if (document is null)
            throw new FileNotFoundException("Выбранный чертёж не найден в локальной библиотеке.");

        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException("Каталог экспорта не существует.");

        if (File.Exists(destination))
        {
            RejectReparsePoint(destination);
            if (!overwrite)
                throw new IOException("Файл экспорта уже существует; явное разрешение перезаписи не задано.");
        }

        await WriteAtomicallyAsync(
            destination,
            ShipBlueprintService.Serialize(document),
            overwrite,
            cancellationToken);
    }

    /// <summary>Импортирует внешний файл, проверяет его структуру и совместимость и создаёт новую запись библиотеки.</summary>
    public async Task<Guid> ImportAsync(
        string sourcePath,
        BlockRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(registry);
        string source = Path.GetFullPath(sourcePath);
        if (!string.Equals(Path.GetExtension(source), FileExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Файл импорта должен иметь расширение {FileExtension}.");

        cancellationToken.ThrowIfCancellationRequested();
        RejectReparsePoint(source);
        byte[] contents = await ReadBoundedFileAsync(source, cancellationToken);
        ShipBlueprintDocument document = ShipBlueprintService.Deserialize(contents);
        ShipBlueprintService.Validate(document, registry);
        return await SaveNewAsync(document, cancellationToken);
    }

    private void EnsureOutsideLibrary(string path)
    {
        string relative = Path.GetRelativePath(_rootDirectory, path);
        bool isInsideLibrary = !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

        if (isInsideLibrary)
        {
            throw new InvalidDataException("Экспорт должен находиться вне каталога внутренней библиотеки чертежей.");
        }
    }

    private async Task WriteAtomicallyAsync(
        string destination,
        byte[] contents,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        string temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 16_384,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                options.UnixCreateMode = PrivateFileMode;

            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(contents.AsMemory(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16_384,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        long length = stream.Length;
        if (length <= 0 || length > ShipBlueprintService.MaximumDocumentBytes)
            throw new InvalidDataException(
                $"Размер файла чертежа должен быть в диапазоне 1..{ShipBlueprintService.MaximumDocumentBytes} байт.");

        byte[] contents = new byte[(int)length];
        await stream.ReadExactlyAsync(contents.AsMemory(), cancellationToken);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Файл чертежа изменился во время чтения.");
        return contents;
    }

    private void EnsurePrivateDirectory()
    {
        // Reject an existing link before CreateDirectory can resolve it, then check again
        // after creation to catch a directory replaced while the path was being prepared.
        ValidatePrivateDirectoryIfExists();
        Directory.CreateDirectory(_rootDirectory);
        if (!ValidatePrivateDirectoryIfExists())
            throw new DirectoryNotFoundException("Не удалось создать каталог библиотеки чертежей.");

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(_rootDirectory, PrivateDirectoryMode);
    }

    /// <summary>Проверяет существующий корневой каталог, не создавая его при операциях чтения/удаления.</summary>
    private bool ValidatePrivateDirectoryIfExists()
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(_rootDirectory);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Каталог библиотеки не должен быть символической ссылкой или reparse point.");
        if ((attributes & FileAttributes.Directory) == 0)
            throw new InvalidDataException("Путь библиотеки чертежей не является каталогом.");

        return true;
    }

    private int CountBlueprintFiles() =>
        Directory.EnumerateFiles(
                _rootDirectory,
                "*" + FileExtension,
                SearchOption.TopDirectoryOnly)
            .Count(path => Guid.TryParseExact(
                Path.GetFileNameWithoutExtension(path), "N", out _));

    private string GetPath(Guid id) =>
        Path.Combine(_rootDirectory, id.ToString("N") + FileExtension);

    private static void RejectReparsePoint(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Файл чертежа не должен быть символической ссылкой или reparse point.");
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("ID чертежа не может быть пустым.", nameof(id));
    }

    private static string GetSafeErrorMessage(Exception exception) => exception switch
    {
        InvalidDataException => "Файл повреждён или имеет неподдерживаемый формат.",
        UnauthorizedAccessException => "Нет доступа к файлу чертежа.",
        FileNotFoundException => "Файл чертежа не найден.",
        _ => "Не удалось прочитать файл чертежа."
    };
}
