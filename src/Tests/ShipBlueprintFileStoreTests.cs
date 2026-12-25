using Engine.Structures;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipBlueprintFileStoreTests
{
    private static ShipBlueprintDocument CreateDocument(string name = "Scout")
    {
        return new ShipBlueprintDocument(
            ShipBlueprintService.CurrentFormatVersion,
            name,
            DateTimeOffset.UtcNow,
            7, 7, 7,
            "core",
            [
                new ShipBlueprintBlock(
                    "hull",
                    1f, 0f, 0f,
                    1.5f, 1f, 1f,
                    0f, 0f, 0f, 1f)
            ]);
    }

    private static string CreateTemporaryDirectory() =>
        Path.Combine(Path.GetTempPath(), "starforge-blueprints-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveNewLoadAndList_RoundTripsDocumentUsingOpaqueGuidFilename()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            ShipBlueprintDocument document = CreateDocument("My / Scout: ../unsafe-name");

            Guid id = await store.SaveNewAsync(document);

            Assert.NotEqual(Guid.Empty, id);
            string savedPath = Assert.Single(Directory.GetFiles(root));
            Assert.Equal(id.ToString("N") + ShipBlueprintFileStore.FileExtension,
                Path.GetFileName(savedPath));

            ShipBlueprintDocument? loaded = await store.LoadAsync(id);
            Assert.NotNull(loaded);
            Assert.Equal(document.Name, loaded.Name);
            Assert.Equal(document.FormatVersion, loaded.FormatVersion);
            Assert.Equal(document.CorePrototypeId, loaded.CorePrototypeId);
            Assert.Equal(document.Blocks, loaded.Blocks);

            ShipBlueprintFileEntry entry = Assert.Single(await store.ListAsync());
            Assert.Equal(id, entry.Id);
            Assert.Equal(document.Name, entry.Name);
            Assert.Equal(document.Blocks.Length, entry.BlockCount);
            Assert.True(entry.FileSizeBytes > 0);
            Assert.True(entry.IsValid);
            Assert.Null(entry.Error);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_ReplacesExistingDocumentAndLeavesNoTemporaryFiles()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid id = Guid.NewGuid();
            await store.SaveAsync(id, CreateDocument("Original"));
            await store.SaveAsync(id, CreateDocument("Updated"));

            ShipBlueprintDocument? loaded = await store.LoadAsync(id);
            Assert.NotNull(loaded);
            Assert.Equal("Updated", loaded.Name);
            Assert.Single(await store.ListAsync());
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ListAsync_ReportsCorruptFileWithoutHidingValidBlueprints()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid validId = await store.SaveNewAsync(CreateDocument("Valid"));
            Guid corruptId = Guid.NewGuid();
            string corruptPath = Path.Combine(root, corruptId.ToString("N") + ShipBlueprintFileStore.FileExtension);
            await File.WriteAllTextAsync(corruptPath, "{ this is not a blueprint");

            ShipBlueprintFileEntry[] entries = (await store.ListAsync()).ToArray();

            Assert.Equal(2, entries.Length);
            ShipBlueprintFileEntry valid = Assert.Single(entries, entry => entry.Id == validId);
            ShipBlueprintFileEntry corrupt = Assert.Single(entries, entry => entry.Id == corruptId);
            Assert.True(valid.IsValid);
            Assert.False(corrupt.IsValid);
            Assert.NotNull(corrupt.Error);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(corruptId));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsOversizedFileBeforeDeserializing()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid id = Guid.NewGuid();
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, id.ToString("N") + ShipBlueprintFileStore.FileExtension);
            await File.WriteAllBytesAsync(
                path,
                new byte[ShipBlueprintService.MaximumDocumentBytes + 1]);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(id));

            ShipBlueprintFileEntry entry = Assert.Single(await store.ListAsync());
            Assert.False(entry.IsValid);
            Assert.Contains("повреждён", entry.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLoadAndDelete_RejectEmptyIdsAndInvalidDocuments()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            await Assert.ThrowsAsync<ArgumentException>(() => store.LoadAsync(Guid.Empty));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(Guid.Empty, CreateDocument()));

            ShipBlueprintDocument invalid = CreateDocument() with { FormatVersion = 999 };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveNewAsync(invalid));
            Assert.Empty(await store.ListAsync());

            Guid id = await store.SaveNewAsync(CreateDocument());
            Assert.True(await store.DeleteAsync(id));
            Assert.False(await store.DeleteAsync(id));
            Assert.Null(await store.LoadAsync(id));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RejectsSymbolicLinksWithoutTouchingExternalTarget()
    {
        if (OperatingSystem.IsWindows())
            return;

        string workspace = CreateTemporaryDirectory();
        string root = Path.Combine(workspace, "library");
        string externalPath = Path.Combine(workspace, "outside.sfblueprint");
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllBytesAsync(externalPath, ShipBlueprintService.Serialize(CreateDocument()));

            Guid id = Guid.NewGuid();
            string linkPath = Path.Combine(root, id.ToString("N") + ShipBlueprintFileStore.FileExtension);
            File.CreateSymbolicLink(linkPath, externalPath);

            var store = new ShipBlueprintFileStore(root);
            ShipBlueprintFileEntry entry = Assert.Single(await store.ListAsync());
            Assert.Equal(id, entry.Id);
            Assert.False(entry.IsValid);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(id));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(id, CreateDocument()));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.DeleteAsync(id));
            Assert.True(File.Exists(externalPath));
        }
        finally
        {
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task Operations_RejectSymbolicLibraryDirectoryWithoutTouchingExternalFiles()
    {
        if (OperatingSystem.IsWindows())
            return;

        string workspace = CreateTemporaryDirectory();
        string externalDirectory = Path.Combine(workspace, "external");
        string root = Path.Combine(workspace, "library");
        Guid id = Guid.NewGuid();
        string externalPath = Path.Combine(
            externalDirectory,
            id.ToString("N") + ShipBlueprintFileStore.FileExtension);

        try
        {
            Directory.CreateDirectory(externalDirectory);
            byte[] original = ShipBlueprintService.Serialize(CreateDocument("External"));
            await File.WriteAllBytesAsync(externalPath, original);
            Directory.CreateSymbolicLink(root, externalDirectory);

            var store = new ShipBlueprintFileStore(root);

            await Assert.ThrowsAsync<InvalidDataException>(async () => { await store.LoadAsync(id); });
            await Assert.ThrowsAsync<InvalidDataException>(async () => { await store.DeleteAsync(id); });
            await Assert.ThrowsAsync<InvalidDataException>(async () => { await store.ListAsync(); });
            await Assert.ThrowsAsync<InvalidDataException>(async () => { await store.SaveAsync(id, CreateDocument("Overwrite")); });
            await Assert.ThrowsAsync<InvalidDataException>(async () => { await store.SaveNewAsync(CreateDocument("New")); });

            Assert.Equal(original, await File.ReadAllBytesAsync(externalPath));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root);
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task PreCancelledOperations_StopBeforeSerializationOrFilesystemMutation()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            ShipBlueprintDocument invalid = CreateDocument() with { FormatVersion = 999 };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => { await store.SaveNewAsync(invalid, cancellation.Token); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => { await store.SaveAsync(Guid.NewGuid(), invalid, cancellation.Token); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => { await store.LoadAsync(Guid.NewGuid(), cancellation.Token); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => { await store.DeleteAsync(Guid.NewGuid(), cancellation.Token); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => { await store.ListAsync(cancellation.Token); });

            Assert.False(Directory.Exists(root));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ListCompatibleAsync_MarksMissingPrototypeAsInvalidInsteadOfHidingEntry()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid id = await store.SaveNewAsync(CreateDocument());

            var prototypes = new Engine.Prototypes.PrototypeManager();
            prototypes.LoadYaml("""
                id: core
                name: Core
                components:
                  - type: shipBlock
                    properties:
                      mass: "10"
                      maxHealth: "100"
                      isCore: "true"
                      canResize: "false"
                """);
            var registry = BlockRegistry.Build(
                prototypes,
                GameShared.Content.GameComponentFactories.CreateDefault());

            ShipBlueprintFileEntry entry = Assert.Single(await store.ListCompatibleAsync(registry));
            Assert.Equal(id, entry.Id);
            Assert.False(entry.IsValid);
            Assert.Contains("несовместим", entry.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadCompatibleAsync_ValidatesCurrentPrototypeRegistry()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid id = await store.SaveNewAsync(CreateDocument());

            var prototypes = new Engine.Prototypes.PrototypeManager();
            prototypes.LoadYaml("""
                id: core
                name: Core
                components:
                  - type: shipBlock
                    properties:
                      mass: "10"
                      maxHealth: "100"
                      isCore: "true"
                      canResize: "false"
                """);
            var registry = BlockRegistry.Build(prototypes, GameShared.Content.GameComponentFactories.CreateDefault());

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadCompatibleAsync(id, registry));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public async Task ConcurrentSaveAsync_LeavesOneValidDocumentAndNoTemporaryFiles()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new ShipBlueprintFileStore(root);
            Guid id = Guid.NewGuid();
            await store.SaveAsync(id, CreateDocument("Initial"));

            Task[] writers = Enumerable.Range(0, 24)
                .Select(index => store.SaveAsync(id, CreateDocument($"Concurrent revision {index}")))
                .ToArray();

            await Task.WhenAll(writers);

            ShipBlueprintDocument? loaded = await store.LoadAsync(id);
            Assert.NotNull(loaded);
            Assert.StartsWith("Concurrent revision ", loaded.Name, StringComparison.Ordinal);
            Assert.Single(await store.ListAsync());
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveNewAsync_RejectsLibraryAtMaximumFileCountWithoutCreatingTemporaryFile()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            Directory.CreateDirectory(root);
            for (int index = 0; index < ShipBlueprintFileStore.MaximumFileCount; index++)
            {
                string path = Path.Combine(
                    root,
                    Guid.NewGuid().ToString("N") + ShipBlueprintFileStore.FileExtension);
                await File.WriteAllBytesAsync(path, []);
            }

            var store = new ShipBlueprintFileStore(root);
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveNewAsync(CreateDocument("Must not be written")));

            Assert.Contains(
                $"максимальное количество чертежей: {ShipBlueprintFileStore.MaximumFileCount}",
                exception.Message,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                ShipBlueprintFileStore.MaximumFileCount,
                Directory.EnumerateFiles(root, "*" + ShipBlueprintFileStore.FileExtension).Count());
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }


}
