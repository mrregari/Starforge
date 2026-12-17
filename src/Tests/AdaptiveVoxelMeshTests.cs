using System.Numerics;
using Engine.Rendering;
using Engine.Structures;
using Xunit;

namespace Starforge.Tests;

public sealed class AdaptiveVoxelMeshTests
{
    private static readonly VoxelMaterial Material = new(1f, 1f, 100f);

    [Fact]
    public void SubdividedIntactBlock_EmitsOnlyOuterSurfaceQuads()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(1f), Material, maximumDepth: 1);

        Assert.True(block.TrySplitAt(new Vector3(0.25f)));

        Mesh mesh = Assert.IsType<Mesh>(AdaptiveVoxelMeshBuilder.Build(block));

        // Six exterior sides, each split into four patches. The 24 internal leaf faces are omitted.
        Assert.Equal(24 * 4, mesh.VertexCount);
        Assert.Equal(24 * 6, mesh.IndexCount);
        Assert.All(mesh.Vertices.ToArray(), vertex =>
        {
            Assert.True(float.IsFinite(vertex.Position.X));
            Assert.True(float.IsFinite(vertex.Position.Y));
            Assert.True(float.IsFinite(vertex.Position.Z));
            Assert.Equal(1f, vertex.Normal.Length(), 5);
        });
    }

    [Fact]
    public void DestroyedBlock_HasNoRenderableMesh()
    {
        var block = new AdaptiveVoxelBlock(Vector3.One, Material, maximumDepth: 0);
        block.ApplyDamage(new Vector3(0.5f), 100f);

        Assert.Null(AdaptiveVoxelMeshBuilder.Build(block));
    }
}
