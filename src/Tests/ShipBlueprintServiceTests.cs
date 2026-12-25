using System.Numerics;
using System.Security.Cryptography;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipBlueprintServiceTests
{
    private static BlockRegistry CreateRegistry(bool addEarlierPrototype = false)
    {
        var prototypes = new PrototypeManager();
        if (addEarlierPrototype)
        {
            prototypes.LoadYaml("""
                id: aaa_dummy
                name: Dummy Hull
                components:
                  - type: shipBlock
                    properties:
                      mass: "1"
                      maxHealth: "25"
                """);
        }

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
        prototypes.LoadYaml("""
            id: hull
            name: Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure(BlockRegistry? registry = null) =>
        new("blueprint-test", 7, 7, 7, registry ?? CreateRegistry());

    private static void AddSampleBlocks(BlockStructure structure)
    {
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        var spatial = new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(
                new Vector3(0f, 1f, 0f),
                new BlockDimensions(new Vector3(1.5f, 1f, 1f)),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f)));
        Assert.True(structure.TryPlaceSpatialBlocks([spatial], out _));
    }

    [Fact]
    public void JsonRoundTripRestoresGeometryByStablePrototypeIdWithDifferentRuntimeIds()
    {
        BlockRegistry sourceRegistry = CreateRegistry();
        BlockRegistry targetRegistry = CreateRegistry(addEarlierPrototype: true);
        Assert.NotEqual(sourceRegistry.Get("hull").Id, targetRegistry.Get("hull").Id);

        BlockStructure source = CreateStructure(sourceRegistry);
        AddSampleBlocks(source);

        ShipBlueprintDocument captured = ShipBlueprintService.Capture(source, "My Scout");
        byte[] json = ShipBlueprintService.Serialize(captured);
        ShipBlueprintDocument decoded = ShipBlueprintService.Deserialize(json);
        BlockStructure restored = ShipBlueprintService.Restore(decoded, targetRegistry);

        Assert.Equal("My Scout", decoded.Name);
        Assert.Equal(7, restored.Grid.SizeX);
        Assert.Equal(7, restored.Grid.SizeY);
        Assert.Equal(7, restored.Grid.SizeZ);
        Assert.Equal(3, restored.Stats.BlockCount);
        Assert.Equal(0, restored.Stats.DisconnectedCount);

        SpatialBlock[] restoredBlocks = restored.EnumerateSpatialBlocks()
            .Where(block => block.InstanceId != restored.CoreSpatialInstanceId)
            .ToArray();
        Assert.Equal(2, restoredBlocks.Length);
        Assert.All(restoredBlocks, block =>
            Assert.Equal("hull", targetRegistry.Find(block.Block.Id)!.PrototypeId));

        SpatialBlock resized = Assert.Single(
            restoredBlocks, block => block.Geometry.Dimensions.Value.X > 1f);
        Assert.Equal(new Vector3(1.5f, 1f, 1f), resized.Geometry.Dimensions.Value);
        Assert.InRange(
            MathF.Abs(resized.Geometry.Orientation.LengthSquared() - 1f),
            0f,
            1e-5f);
        Assert.Equal(
            targetRegistry.Get("hull").GetMaximumHealth(resized.Geometry.Dimensions),
            resized.Block.Health);
    }

    [Fact]
    public void CaptureUsesDeterministicOrderingAndStablePrototypeIds()
    {
        BlockStructure first = CreateStructure();
        BlockStructure second = CreateStructure();
        AddSampleBlocks(first);
        AddSampleBlocks(second);

        ShipBlueprintDocument firstDocument = ShipBlueprintService.Capture(first, "Template");
        ShipBlueprintDocument secondDocument = ShipBlueprintService.Capture(second, "Template");

        Assert.Equal(firstDocument.Blocks, secondDocument.Blocks);
        Assert.All(firstDocument.Blocks, block => Assert.Equal("hull", block.PrototypeId));
    }

    [Fact]
    public void RestoreHandlesBlueprintsLargerThanOneBuilderBatch()
    {
        var blocks = new List<ShipBlueprintBlock>(300);
        static ShipBlueprintBlock Entry(float x, float y, float z) =>
            new("hull", x + 0.5f, y + 0.5f, z, 1f, 1f, 1f, 0f, 0f, 0f, 1f);

        // A connected 300-block path inside a 128×256×3 source grid.
        for (int x = 1; x <= 63; x++)
            blocks.Add(Entry(x, 0f, 0f));
        for (int y = 1; y <= 127; y++)
            blocks.Add(Entry(63f, y, 0f));
        for (int x = 62; x >= -47; x--)
            blocks.Add(Entry(x, 127f, 0f));

        Assert.Equal(300, blocks.Count);
        var document = new ShipBlueprintDocument(
            ShipBlueprintService.CurrentFormatVersion,
            "Large Blueprint",
            DateTimeOffset.UtcNow,
            128, 256, 3,
            "core",
            blocks.ToArray());

        BlockStructure restored = ShipBlueprintService.Restore(document, CreateRegistry());

        Assert.Equal(301, restored.Stats.BlockCount);
        Assert.Equal(0, restored.Stats.DisconnectedCount);
        Assert.Equal(300, restored.EnumerateSpatialBlocks()
            .Count(block => block.InstanceId != restored.CoreSpatialInstanceId));
    }

    [Fact]
    public void RestoreRetriesBlocksThatAppearBeforeTheirBridgeInTheDocument()
    {
        static ShipBlueprintBlock Entry(float x) =>
            new(
                "hull",
                x, 0f, 0f,
                1f, 1f, 1f,
                0f, 0f, 0f, 1f);

        // File order is deliberately far -> bridge -> core neighbor.
        var document = new ShipBlueprintDocument(
            ShipBlueprintService.CurrentFormatVersion,
            "Out Of Order",
            DateTimeOffset.UtcNow,
            7, 7, 7,
            "core",
            [Entry(3f), Entry(2f), Entry(1f)]);

        BlockStructure restored = ShipBlueprintService.Restore(document, CreateRegistry());

        Assert.Equal(4, restored.Stats.BlockCount);
        Assert.Equal(0, restored.Stats.DisconnectedCount);
        Assert.Equal(3, restored.EnumerateSpatialBlocks()
            .Count(block => block.InstanceId != restored.CoreSpatialInstanceId));
        Assert.Contains(restored.EnumerateSpatialBlocks(), block =>
            block.InstanceId != restored.CoreSpatialInstanceId
            && Vector3.Distance(block.Geometry.Center, new Vector3(3f, 0f, 0f)) < 1e-4f);
    }

    [Fact]
    public void RestoreRejectsUnknownPrototypeAndUnsupportedFormatVersion()
    {
        BlockRegistry registry = CreateRegistry();
        var unknownPrototype = new ShipBlueprintDocument(
            ShipBlueprintService.CurrentFormatVersion,
            "Unknown",
            DateTimeOffset.UtcNow,
            7, 7, 7,
            "core",
            [
                new ShipBlueprintBlock(
                    "missing_mod:block",
                    1f, 0f, 0f,
                    1f, 1f, 1f,
                    0f, 0f, 0f, 1f)
            ]);

        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Validate(unknownPrototype, registry));
        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Validate(unknownPrototype with
            {
                FormatVersion = ShipBlueprintService.CurrentFormatVersion + 1
            }));
    }

    [Fact]
    public void RestoreRejectsDisconnectedAndOverlappingBlueprintGeometry()
    {
        BlockRegistry registry = CreateRegistry();
        var disconnected = new ShipBlueprintDocument(
            ShipBlueprintService.CurrentFormatVersion,
            "Disconnected",
            DateTimeOffset.UtcNow,
            7, 7, 7,
            "core",
            [
                new ShipBlueprintBlock(
                    "hull",
                    4f, 0f, 0f,
                    1f, 1f, 1f,
                    0f, 0f, 0f, 1f)
            ]);
        var overlap = disconnected with
        {
            Name = "Overlap",
            Blocks =
            [
                new ShipBlueprintBlock(
                    "hull",
                    0f, 0f, 0f,
                    1f, 1f, 1f,
                    0f, 0f, 0f, 1f)
            ]
        };

        Assert.Throws<InvalidDataException>(() => ShipBlueprintService.Restore(disconnected, registry));
        Assert.Throws<InvalidDataException>(() => ShipBlueprintService.Restore(overlap, registry));
    }

    [Fact]
    public void DeserializeRejectsMalformedJsonAndOversizedPayload()
    {
        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Deserialize("{not-json}"u8));

        byte[] oversized = new byte[ShipBlueprintService.MaximumDocumentBytes + 1];
        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Deserialize(oversized));
    }

    [Fact]
    public void ValidateRejectsInvalidGridSizeQuaternionAndDimensions()
    {
        ShipBlueprintDocument valid = new(
            ShipBlueprintService.CurrentFormatVersion,
            "Valid",
            DateTimeOffset.UtcNow,
            7, 7, 7,
            "core",
            [
                new ShipBlueprintBlock(
                    "hull",
                    1f, 0f, 0f,
                    1f, 1f, 1f,
                    0f, 0f, 0f, 1f)
            ]);

        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Validate(valid with { GridSizeX = 0 }));
        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Validate(valid with
            {
                Blocks =
                [
                    valid.Blocks[0] with { RotationW = float.NaN }
                ]
            }));
        Assert.Throws<InvalidDataException>(() =>
            ShipBlueprintService.Validate(valid with
            {
                Blocks =
                [
                    valid.Blocks[0] with { SizeX = float.NaN }
                ]
            }));
    }
    [Fact]
    public void BlueprintImportValidationService_VerifiesChecksumAndRestoresCandidate()
    {
        BlockStructure source = CreateStructure();
        AddSampleBlocks(source);
        ShipBlueprintDocument document = ShipBlueprintService.Capture(source, "Validated import");
        byte[] payload = ShipBlueprintService.Serialize(document);
        string checksum = Convert.ToHexString(SHA256.HashData(payload));
        byte[] originalPayload = payload.ToArray();

        BlueprintImportValidationResult result =
            BlueprintImportValidationService.ValidateAndRestore(
                payload,
                checksum,
                source.Registry);

        Assert.Equal("Validated import", result.Document.Name);
        Assert.Equal(3, result.Structure.Stats.BlockCount);
        Assert.Equal(0, result.Structure.Stats.DisconnectedCount);
        Assert.Equal(originalPayload, payload);
    }

    [Fact]
    public void BlueprintImportValidationService_RejectsChecksumMismatchBeforeDeserialization()
    {
        BlockStructure source = CreateStructure();
        AddSampleBlocks(source);
        byte[] payload = ShipBlueprintService.Serialize(
            ShipBlueprintService.Capture(source, "Checksum mismatch"));
        string wrongChecksum = Convert.ToHexString(SHA256.HashData("different payload"u8));

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            BlueprintImportValidationService.ValidateAndRestore(
                payload,
                wrongChecksum,
                source.Registry));

        Assert.Equal("Контрольная сумма чертежа не совпала.", exception.Message);
    }

    [Fact]
    public void BlueprintImportValidationService_RejectsMalformedChecksumEncoding()
    {
        BlockStructure source = CreateStructure();
        byte[] payload = ShipBlueprintService.Serialize(
            ShipBlueprintService.Capture(source, "Malformed checksum"));

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            BlueprintImportValidationService.ValidateAndRestore(
                payload,
                "not-a-sha256",
                source.Registry));

        Assert.Equal(
            "Сохранённая контрольная сумма чертежа имеет некорректный формат.",
            exception.Message);
    }


}
