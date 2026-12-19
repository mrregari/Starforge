using System.Numerics;
using Engine.Rendering;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class ConvexBlockMeshBuilderTests
{
    [Theory]
    [InlineData(BlockShapeKind.Wedge)]
    [InlineData(BlockShapeKind.CornerWedge)]
    [InlineData(BlockShapeKind.BeveledBox)]
    public void ConvexMeshesPreserveOutwardFaceWindingAndShapeBounds(BlockShapeKind kind)
    {
        ConvexBlockShape shape = ConvexBlockShapeLibrary.Get(kind);
        Mesh mesh = ConvexBlockMeshBuilder.Build(shape);
        ReadOnlySpan<MeshVertex> vertices = mesh.Vertices.Span;
        ReadOnlySpan<uint> indices = mesh.Indices.Span;

        Assert.True(mesh.VertexCount >= shape.Faces.Sum(face => face.VertexIndices.Count));
        Assert.True(mesh.IndexCount >= shape.Faces.Count * 3);
        Assert.Equal(0, mesh.IndexCount % 3);

        for (int i = 0; i < vertices.Length; i++)
        {
            Assert.True(shape.ContainsNormalizedPoint(vertices[i].Position));
            Assert.InRange(vertices[i].Position.X, -0.5f, 0.5f);
            Assert.InRange(vertices[i].Position.Y, -0.5f, 0.5f);
            Assert.InRange(vertices[i].Position.Z, -0.5f, 0.5f);
        }

        for (int i = 0; i < indices.Length; i += 3)
        {
            MeshVertex first = vertices[(int)indices[i]];
            MeshVertex second = vertices[(int)indices[i + 1]];
            MeshVertex third = vertices[(int)indices[i + 2]];
            Vector3 winding = Vector3.Cross(
                second.Position - first.Position,
                third.Position - first.Position);

            Assert.True(Vector3.Dot(winding, first.Normal) > 1e-6f);
            Assert.Equal(first.Normal, second.Normal);
            Assert.Equal(first.Normal, third.Normal);
        }
    }

    [Fact]
    public void ShapeMeshIdsDoNotOverlapCubeOrAdaptiveMeshIds()
    {
        Assert.Equal(0, ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.Box));
        Assert.Equal(101, ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.Wedge));
        Assert.Equal(102, ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.CornerWedge));
        Assert.Equal(103, ConvexBlockMeshBuilder.GetMeshId(BlockShapeKind.BeveledBox));

        Assert.Equal(-1, ConvexBlockMeshBuilder.GetDrawMeshId(BlockShapeKind.Box, ghost: true));
        Assert.Equal(-102, ConvexBlockMeshBuilder.GetDrawMeshId(BlockShapeKind.Wedge, ghost: true));
        Assert.True(ConvexBlockMeshBuilder.TryGetShapeForMeshId(101, out BlockShapeKind wedge));
        Assert.Equal(BlockShapeKind.Wedge, wedge);
        Assert.False(ConvexBlockMeshBuilder.TryGetShapeForMeshId(0, out _));
        Assert.False(ConvexBlockMeshBuilder.TryGetShapeForMeshId(1, out _));
        Assert.False(ConvexBlockMeshBuilder.TryGetShapeForMeshId(2, out _));
        Assert.False(ConvexBlockMeshBuilder.TryGetShapeForMeshId(100, out _));
    }
}
