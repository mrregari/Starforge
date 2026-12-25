using System.Security.Cryptography;
using System.Text;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BlueprintImportPreparationServiceTests
{
    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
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

    private static (BlockRegistry Registry, byte[] Payload, string Sha256) CreatePayload()
    {
        BlockRegistry registry = CreateRegistry();
        var structure = new BlockStructure("blueprint-import-service-test", 7, 7, 7, registry);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1,
            structure.Core.Y,
            structure.Core.Z,
            "hull"));

        ShipBlueprintDocument document = ShipBlueprintService.Capture(structure, "Verified Scout");
        byte[] payload = ShipBlueprintService.Serialize(document);
        string digest = Convert.ToHexString(SHA256.HashData(payload));
        return (registry, payload, digest);
    }

    [Fact]
    public void PrepareCandidate_VerifiesDigestAndRestoresIsolatedStructure()
    {
        var (registry, payload, digest) = CreatePayload();

        BlueprintImportPreparationCandidate result =
            BlueprintImportPreparationService.PrepareCandidate(payload, digest, registry);

        Assert.Equal("Verified Scout", result.Document.Name);
        Assert.Equal(2, result.Structure.Stats.BlockCount);
        Assert.Equal(0, result.Structure.Stats.DisconnectedCount);
        Assert.False(result.Structure.IsDestroyed);
        SpatialBlock hull = Assert.Single(result.Structure.EnumerateSpatialBlocks(), block =>
            block.Block.Id == registry.Get("hull").Id);
        Assert.True(result.Structure.IsSpatialBlockConnected(hull.InstanceId));
        Assert.Equal("Verified Scout", ShipBlueprintService.Deserialize(payload).Name);
    }

    [Fact]
    public void PrepareCandidate_RejectsTamperedPayloadBeforeDeserialization()
    {
        var (registry, payload, digest) = CreatePayload();
        payload[^1] ^= 0x01;

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            BlueprintImportPreparationService.PrepareCandidate(payload, digest, registry));

        Assert.Equal("Контрольная сумма чертежа не совпала.", exception.Message);
    }

    [Fact]
    public void PrepareCandidate_RejectsMalformedJsonEvenWithMatchingDigest()
    {
        BlockRegistry registry = CreateRegistry();
        byte[] payload = Encoding.UTF8.GetBytes("{ invalid");
        string digest = Convert.ToHexString(SHA256.HashData(payload));

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            BlueprintImportPreparationService.PrepareCandidate(payload, digest, registry));

        Assert.Contains("некорректный JSON", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
