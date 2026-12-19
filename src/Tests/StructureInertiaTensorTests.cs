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
    public void RotatedTensorTransformsExistingOffDiagonalComponents()
    {
        var local = new StructureInertiaTensor(
            Ixx: 2d,
            Iyy: 3d,
            Izz: 4d,
            Ixy: 0.5d,
            Ixz: 0.25d,
            Iyz: -0.75d);

        StructureInertiaTensor rotated = local.Rotated(
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f));

        Assert.Equal(3d, rotated.Ixx, 5);
        Assert.Equal(2d, rotated.Iyy, 5);
        Assert.Equal(4d, rotated.Izz, 5);
        Assert.Equal(-0.5d, rotated.Ixy, 5);
        Assert.Equal(0.75d, rotated.Ixz, 5);
        Assert.Equal(0.25d, rotated.Iyz, 5);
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
    public void TryMultiply_UsesDiagonalAndOffDiagonalInertiaTerms()
    {
        var inertia = new StructureInertiaTensor(
            Ixx: 4d, Iyy: 5d, Izz: 6d,
            Ixy: 1d, Ixz: 0.5d, Iyz: 0.25d);

        Assert.True(inertia.TryMultiply(new Vector3(1f, -2f, 0.5f), out Vector3 momentum));
        Assert.Equal(2.25f, momentum.X, 6);
        Assert.Equal(-8.875f, momentum.Y, 6);
        Assert.Equal(3f, momentum.Z, 6);
    }

    [Fact]
    public void TrySolve_UsesDiagonalInertiaToCalculateAngularAcceleration()
    {
        var inertia = new StructureInertiaTensor(
            Ixx: 2d, Iyy: 4d, Izz: 8d,
            Ixy: 0d, Ixz: 0d, Iyz: 0d);

        Assert.True(inertia.TrySolve(new Vector3(2f, 8f, 16f), out Vector3 acceleration));
        Assert.Equal(1f, acceleration.X, 6);
        Assert.Equal(2f, acceleration.Y, 6);
        Assert.Equal(2f, acceleration.Z, 6);
    }

    [Fact]
    public void TrySolve_AccountsForProductsOfInertia()
    {
        var inertia = new StructureInertiaTensor(
            Ixx: 4d, Iyy: 5d, Izz: 6d,
            Ixy: 1d, Ixz: 0.5d, Iyz: 0.25d);

        // Создаём момент умножением заданного углового ускорения на полный тензор.
        // Решатель должен восстановить исходный вектор, включая связь между осями.
        Vector3 expected = new(1f, -2f, 0.5f);
        Vector3 torque = new(
            4f * expected.X + 1f * expected.Y + 0.5f * expected.Z,
            1f * expected.X + 5f * expected.Y + 0.25f * expected.Z,
            0.5f * expected.X + 0.25f * expected.Y + 6f * expected.Z);

        Assert.True(inertia.TrySolve(torque, out Vector3 actual));
        Assert.Equal(expected.X, actual.X, 5);
        Assert.Equal(expected.Y, actual.Y, 5);
        Assert.Equal(expected.Z, actual.Z, 5);
    }

    [Fact]
    public void TrySolve_RejectsSingularOrInvalidInertiaWithoutProducingAcceleration()
    {
        Assert.False(StructureInertiaTensor.Zero.TrySolve(Vector3.UnitX, out Vector3 zeroResult));
        Assert.Equal(Vector3.Zero, zeroResult);

        var indefinite = new StructureInertiaTensor(
            Ixx: 1d, Iyy: -1d, Izz: 1d,
            Ixy: 0d, Ixz: 0d, Iyz: 0d);
        Assert.False(indefinite.TrySolve(Vector3.One, out Vector3 indefiniteResult));
        Assert.Equal(Vector3.Zero, indefiniteResult);

        var valid = StructureInertiaTensor.ForBox(1d, Vector3.One);
        Assert.False(valid.TrySolve(new Vector3(float.NaN, 0f, 0f), out Vector3 invalidInputResult));
        Assert.Equal(Vector3.Zero, invalidInputResult);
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
