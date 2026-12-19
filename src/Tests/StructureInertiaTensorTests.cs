using System.Numerics;
using Engine.Structures;
using Xunit;

namespace Starforge.Tests;

public sealed class StructureInertiaTensorTests
{
    [Fact]
    public void BoxTensorUsesSolidCuboidFormula()
    {
        StructureInertiaTensor inertia = StructureInertiaTensor.ForBox(
            mass: 12d,
            dimensions: new Vector3(2f, 4f, 6f));

        Assert.Equal(52d, inertia.Ixx, 8);
        Assert.Equal(40d, inertia.Iyy, 8);
        Assert.Equal(20d, inertia.Izz, 8);
        Assert.Equal(0d, inertia.Ixy, 8);
        Assert.Equal(0d, inertia.Ixz, 8);
        Assert.Equal(0d, inertia.Iyz, 8);
    }

    [Fact]
    public void RotatedBoxTensorIncludesProductsOfInertia()
    {
        StructureInertiaTensor local = StructureInertiaTensor.ForBox(
            mass: 12d,
            dimensions: new Vector3(2f, 4f, 6f));

        StructureInertiaTensor rotated = local.Rotated(
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4f));

        // Quaternion inputs are float precision; four decimal places are more than
        // sufficient for the rigid-body tensor rotation check.
        Assert.Equal(52d, rotated.Ixx, 4);
        Assert.Equal(30d, rotated.Iyy, 4);
        Assert.Equal(30d, rotated.Izz, 4);
        Assert.Equal(0d, rotated.Ixy, 4);
        Assert.Equal(0d, rotated.Ixz, 4);
        Assert.Equal(10d, rotated.Iyz, 4);
    }

    [Fact]
    public void ParallelAxisTheoremAddsDiagonalAndOffDiagonalTerms()
    {
        StructureInertiaTensor shifted = StructureInertiaTensor.Zero
            .AddParallelAxis(2d, new Vector3(1f, 2f, 3f));

        Assert.Equal(26d, shifted.Ixx, 8);
        Assert.Equal(20d, shifted.Iyy, 8);
        Assert.Equal(10d, shifted.Izz, 8);
        Assert.Equal(-4d, shifted.Ixy, 8);
        Assert.Equal(-6d, shifted.Ixz, 8);
        Assert.Equal(-12d, shifted.Iyz, 8);
    }

    [Fact]
    public void BoxTensorRejectsInvalidMassAndDimensions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => StructureInertiaTensor.ForBox(-1d, Vector3.One));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => StructureInertiaTensor.ForBox(1d, new Vector3(1f, 0f, 1f)));
    }
}
