using System.Numerics;
using Engine.Prototypes;
using Engine.Rendering;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockStructureFractureTests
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

    private static BlockStructure CreateStructure(
        int subdivisionBudgetCapacity = 32_768,
        float minimumFragmentSize = 0.5f)
    {
        var structure = new BlockStructure(
            "fracture-test",
            3,
            1,
            1,
            CreateRegistry(),
            subdivisionBudgetCapacity: subdivisionBudgetCapacity,
            minimumFragmentSize: minimumFragmentSize);

        Assert.True(structure.PlaceBlockAt(0, 0, 0, "hull"));
        Assert.True(structure.PlaceBlockAt(2, 0, 0, "hull"));
        return structure;
    }

    [Fact]
    public void UntouchedGridCellsRemainCompactUntilAdaptiveDataIsNeeded()
    {
        var structure = CreateStructure();

        Assert.False(structure.TryGetAdaptiveBlock(0, 0, 0, out _));
        Assert.False(structure.TryGetAdaptiveBlock(1, 0, 0, out _));
        Assert.False(structure.TryGetAdaptiveBlock(2, 0, 0, out _));
        Assert.Equal(14f, structure.Stats.TotalMass);
        Assert.Equal(300, structure.Stats.MaxHealth);
        Assert.Equal(300, structure.Stats.TotalHealth);
        Assert.Equal(0, structure.SubdivisionBudget.Consumed);
    }

    [Fact]
    public void LocalizedDamage_RemovesOnlyHitFragmentAndUpdatesStructureMassAndCenterOfMass()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);
        Vector3 initialCenterOfMass = structure.Stats.CenterOfMass;

        DamageOutcome outcome = structure.DamageBlock(
            0, 0, 0,
            new Vector3(0.1f, 0.1f, 0.1f),
            amount: 20f);

        Assert.Equal(DamageOutcome.Damaged, outcome);
        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock hull));
        Assert.Equal(1, hull.SplitNodeCount);
        Assert.Equal(7, hull.LeafCount);
        Assert.Equal(0.875f, hull.RemainingVolume, 5);
        Assert.Equal(1.75f, hull.Mass, 5);

        Assert.Equal(13.75f, structure.Stats.TotalMass, 5);
        Assert.NotEqual(initialCenterOfMass, structure.Stats.CenterOfMass);
        Assert.Equal(288, structure.Stats.TotalHealth);
        Assert.Equal(300, structure.Stats.MaxHealth);
        Assert.Equal(3, structure.Stats.BlockCount);
    }

    [Fact]
    public void RaycastDamage_ConvertsGridHitToBlockLocalCoordinates()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);

        DamageOutcome outcome = structure.DamageBlockFromRay(
            new Vector3(-2f, -0.4f, -0.4f),
            Vector3.UnitX,
            reach: 10f,
            amount: 20f,
            out BlockRaycastHit hit);

        Assert.Equal(DamageOutcome.Damaged, outcome);
        Assert.Equal(0, hit.X);
        Assert.Equal(0, hit.Y);
        Assert.Equal(0, hit.Z);
        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock hull));
        Assert.Equal(1, hull.SplitNodeCount);
        Assert.False(hull.ContainsMaterial(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.True(hull.ContainsMaterial(new Vector3(0.9f, 0.9f, 0.9f)));
    }

    [Fact]
    public void RepeatedHitInsideDestroyedFragment_IsIgnored()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);

        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(
            0, 0, 0, new Vector3(0.1f), 20f));
        float massAfterFirstHit = structure.Stats.TotalMass;
        int consumedAfterFirstHit = structure.SubdivisionBudget.Consumed;

        Assert.Equal(DamageOutcome.None, structure.DamageBlock(
            0, 0, 0, new Vector3(0.1f), 20f));

        Assert.Equal(massAfterFirstHit, structure.Stats.TotalMass);
        Assert.Equal(consumedAfterFirstHit, structure.SubdivisionBudget.Consumed);
    }

    [Fact]
    public void StructureSubdivisionPool_IsSharedByAllItsBlocks()
    {
        var structure = CreateStructure(
            subdivisionBudgetCapacity: 1,
            minimumFragmentSize: 0.5f);

        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(
            0, 0, 0, new Vector3(0.1f), 20f));
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);

        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(
            2, 0, 0, new Vector3(0.1f), 20f));

        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock first));
        Assert.True(structure.TryGetAdaptiveBlock(2, 0, 0, out AdaptiveVoxelBlock second));
        Assert.Equal(1, first.SplitNodeCount);
        Assert.Equal(0, second.SplitNodeCount);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);
        Assert.Equal(13.75f, structure.Stats.TotalMass, 5);
    }
    [Fact]
    public void BuilderSubdivision_UsesStructureReserveAndKeepsPhysicalTotals()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);

        Assert.True(structure.TrySubdivideBlockAt(0, 0, 0, new Vector3(0.1f)));
        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock hull));

        Assert.Equal(1, hull.SplitNodeCount);
        Assert.Equal(8, hull.LeafCount);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);
        Assert.Equal(14f, structure.Stats.TotalMass);
        Assert.Equal(300, structure.Stats.TotalHealth);
    }

    [Fact]
    public void Raycast_PassesThroughDestroyedFragmentAndContinuesToNextGridCell()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);
        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(2, 0, 0, new Vector3(0.1f), 20f));
        // Destroy the second half along X as well, creating a complete tunnel through the cell.
        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(2, 0, 0, new Vector3(0.9f, 0.1f, 0.1f), 20f));
        Assert.True(structure.Raycast(new Vector3(4f, -0.4f, -0.4f), -Vector3.UnitX, 10f, out BlockRaycastHit hit));
        Assert.Equal(1, hit.X);
        Assert.Equal(0, hit.Y);
        Assert.Equal(0, hit.Z);
        Assert.True(hit.Distance > 3f);
    }

    [Fact]
    public void Raycast_HitsSurvivingAdaptiveFragmentInsideDamagedGridCell()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);
        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(2, 0, 0, new Vector3(0.1f), 20f));
        Assert.True(structure.Raycast(new Vector3(4f, 0.4f, 0.4f), -Vector3.UnitX, 10f, out BlockRaycastHit hit));
        Assert.Equal(2, hit.X);
        Assert.Equal(0, hit.Y);
        Assert.Equal(0, hit.Z);
        Assert.Equal(Vector3.UnitX, hit.Normal);
        Assert.InRange(hit.Distance, 2.49f, 2.51f);
    }

    [Fact]
    public void GeometryRevision_ChangesWhenDamageChangesAdaptiveSurface()
    {
        var structure = CreateStructure(minimumFragmentSize: 0.5f);
        long initialRevision = structure.GeometryRevision;

        Assert.Equal(DamageOutcome.Damaged,
            structure.DamageBlock(0, 0, 0, new Vector3(0.1f), 20f));

        Assert.True(structure.GeometryRevision > initialRevision);
        Mesh? mesh = AdaptiveVoxelMeshBuilder.BuildStructure(structure);
        Assert.NotNull(mesh);
        Assert.True(mesh!.VertexCount > 0);
        Assert.True(mesh.IndexCount > 0);
        Assert.All(mesh.Vertices.ToArray(), vertex =>
        {
            Assert.InRange(vertex.Position.X, 0f, 1f);
            Assert.InRange(vertex.Position.Y, 0f, 1f);
            Assert.InRange(vertex.Position.Z, 0f, 1f);
        });
    }

}
