using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipManeuveringProfileTests
{
    private static readonly StructureInertiaTensor UniformInertia =
        new(10d, 10d, 10d, 0d, 0d, 0d);

    [Fact]
    public void OneOffsetManeuveringThrusterAddsOnlyOnePitchDirectionBeyondBaseAuthority()
    {
        ShipActuatorInstance engine = CreateActuator(
            1, ShipActuatorRole.ManeuveringThruster,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [engine], Vector3.Zero, UniformInertia);
        ShipManeuveringStats baseline = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero, UniformInertia);

        Assert.Equal(baseline.Pitch.Positive, stats.Pitch.Positive, 5);
        Assert.True(stats.Pitch.Negative > baseline.Pitch.Negative);
        Assert.Equal(baseline.Yaw.Maximum, stats.Yaw.Maximum, 5);
        Assert.Equal(baseline.Roll.Maximum, stats.Roll.Maximum, 5);
    }

    [Fact]
    public void OpposingManeuveringThrustersProvideBothDirectionsOfPitch()
    {
        ShipActuatorInstance[] engines =
        [
            CreateActuator(1, ShipActuatorRole.ManeuveringThruster, Vector3.UnitY, -Vector3.UnitZ, 10f),
            CreateActuator(2, ShipActuatorRole.ManeuveringThruster, -Vector3.UnitY, -Vector3.UnitZ, 10f)
        ];

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            engines, Vector3.Zero, UniformInertia);

        Assert.True(stats.Pitch.Positive > 0f);
        Assert.True(stats.Pitch.Negative > 0f);
        Assert.Equal(stats.Pitch.Positive, stats.Pitch.Negative, 5);
    }

    [Fact]
    public void MainEngineProvidesMomentEnvelopeOnlyWhileProducingThrust()
    {
        ShipActuatorInstance engine = CreateActuator(
            1, ShipActuatorRole.MainEngine,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [engine], Vector3.Zero, UniformInertia);
        ShipEngineFeedback idleFeedback = ShipEngineFeedbackCalculator.Calculate(
            [engine],
            Vector3.Zero,
            new ShipControlState(0f, Pitch: -1f, Yaw: 0f, Roll: 0f));

        ShipManeuveringStats baseline = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero, UniformInertia);

        // Базовый поворот есть в обоих направлениях; главный двигатель лишь
        // немного повышает предел в сторону своего плеча.
        Assert.Equal(baseline.Pitch.Positive, stats.Pitch.Positive, 5);
        Assert.True(stats.Pitch.Negative > baseline.Pitch.Negative);
        Assert.Empty(idleFeedback.ActiveActuators);
        Assert.Equal(0f, idleFeedback.PitchActivity);
    }

    [Fact]
    public void VectoringEngineGimbalAddsMomentInBothDirections()
    {
        ShipActuatorInstance engine = CreateActuator(
            1,
            ShipActuatorRole.VectoringEngine,
            Vector3.UnitY,
            -Vector3.UnitZ,
            maximumThrust: 10f) with { MaximumGimbalAngleDegrees = 30f };

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [engine], Vector3.Zero, UniformInertia);

        Assert.True(stats.Pitch.Positive > 0f);
        Assert.True(stats.Pitch.Negative > stats.Pitch.Positive);
    }

    [Fact]
    public void ReactionWheelProvidesRotationOnlyAroundItsConfiguredAxis()
    {
        ShipActuatorInstance wheel = CreateActuator(
            1,
            ShipActuatorRole.ReactionWheel,
            Vector3.Zero,
            Vector3.Zero,
            maximumThrust: 0f,
            torqueAxis: Vector3.UnitY,
            maximumTorque: 16f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [wheel],
            Vector3.Zero,
            new StructureInertiaTensor(16d, 16d, 16d, 0d, 0d, 0d));

        ShipManeuveringStats baseline = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero, new StructureInertiaTensor(16d, 16d, 16d, 0d, 0d, 0d));

        Assert.Equal(baseline.Pitch.Maximum, stats.Pitch.Maximum, 5);
        Assert.Equal(baseline.Roll.Maximum, stats.Roll.Maximum, 5);
        Assert.True(stats.Yaw.Positive > baseline.Yaw.Positive);
        Assert.True(stats.Yaw.Negative > baseline.Yaw.Negative);
        Assert.True(stats.Yaw.Positive <= baseline.Yaw.Positive * 1.08f);
        Assert.True(stats.Yaw.Negative <= baseline.Yaw.Negative * 1.08f);
    }

    [Fact]
    public void BrakeThrusterContributesOnlyItsBrakingSideEffect()
    {
        ShipActuatorInstance brake = CreateActuator(
            1, ShipActuatorRole.BrakeThruster,
            Vector3.UnitY, -Vector3.UnitZ, 100f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [brake], Vector3.Zero, UniformInertia);
        ShipEngineFeedback idleFeedback = ShipEngineFeedbackCalculator.Calculate(
            [brake],
            Vector3.Zero,
            new ShipControlState(0f, Pitch: -1f, Yaw: 0f, Roll: 0f));

        ShipManeuveringStats baseline = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero, UniformInertia);

        Assert.Equal(baseline.Pitch.Positive, stats.Pitch.Positive, 5);
        Assert.True(stats.Pitch.Negative > baseline.Pitch.Negative);
        Assert.Empty(idleFeedback.ActiveActuators);
    }

    [Fact]
    public void BaseRotationAuthorityComesFromShipSizeNotInstalledEngines()
    {
        ShipManeuveringStats small = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero,
            new StructureInertiaTensor(10d, 10d, 10d, 0d, 0d, 0d),
            structureMass: 10f);
        ShipManeuveringStats large = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero,
            new StructureInertiaTensor(400d, 400d, 400d, 0d, 0d, 0d),
            structureMass: 10f);

        Assert.True(small.Yaw.Maximum > 0f);
        Assert.True(large.Yaw.Maximum > 0f);
        Assert.True(small.ControlAngularAcceleration.Y > large.ControlAngularAcceleration.Y);
        Assert.True(small.Yaw.Maximum > large.Yaw.Maximum);
    }

    [Fact]
    public void LegacyTorqueFillsOnlyMissingDirectionsOnActuatorAxes()
    {
        ShipActuatorInstance pitchEngine = CreateActuator(
            1, ShipActuatorRole.ManeuveringThruster,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [pitchEngine], Vector3.Zero, UniformInertia, fallbackTorque: 20f);
        ShipManeuveringStats baseline = ShipManeuveringProfile.Calculate(
            [], Vector3.Zero, UniformInertia);

        // Legacy-момент добавляет небольшой бонус только для отсутствующих направлений.
        Assert.True(stats.Pitch.Positive > baseline.Pitch.Positive);
        Assert.True(stats.Pitch.Negative > baseline.Pitch.Negative);
        Assert.True(stats.Yaw.Positive > baseline.Yaw.Positive);
        Assert.True(stats.Yaw.Negative > baseline.Yaw.Negative);
        Assert.True(stats.Roll.Positive > baseline.Roll.Positive);
        Assert.True(stats.Roll.Negative > baseline.Roll.Negative);
    }

    [Fact]
    public void EngineFeedbackShowsTheActuatorContributingToTheRequestedManeuver()
    {
        ShipActuatorInstance pitchEngine = CreateActuator(
            42, ShipActuatorRole.ManeuveringThruster,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipEngineFeedback feedback = ShipEngineFeedbackCalculator.Calculate(
            [pitchEngine],
            Vector3.Zero,
            new ShipControlState(0f, Pitch: -1f, Yaw: 0f, Roll: 0f));

        ShipActuatorInfluence active = Assert.Single(feedback.ActiveActuators);
        Assert.Equal(42L, active.InstanceId);
        Assert.Equal("PITCH", active.Maneuver);
        Assert.Equal(1f, feedback.PitchActivity);
        Assert.Equal(0f, feedback.TranslationActivity);
    }

    [Fact]
    public void EngineFeedbackDoesNotTreatIdleMainEngineAsAnAttitudeThruster()
    {
        ShipActuatorInstance engine = CreateActuator(
            7, ShipActuatorRole.MainEngine,
            Vector3.UnitY, -Vector3.UnitZ, 30f);

        ShipEngineFeedback feedback = ShipEngineFeedbackCalculator.Calculate(
            [engine],
            Vector3.Zero,
            new ShipControlState(0f, Pitch: -1f, Yaw: 0f, Roll: 0f));

        Assert.Empty(feedback.ActiveActuators);
        Assert.Equal(0f, feedback.PitchActivity);
    }

    [Fact]
    public void EngineFeedbackShowsForwardEngineForForwardThrust()
    {
        ShipActuatorInstance engine = CreateActuator(
            7, ShipActuatorRole.MainEngine,
            Vector3.Zero, -Vector3.UnitZ, 30f);

        ShipEngineFeedback feedback = ShipEngineFeedbackCalculator.Calculate(
            [engine],
            Vector3.Zero,
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        ShipActuatorInfluence active = Assert.Single(feedback.ActiveActuators);
        Assert.Equal(7L, active.InstanceId);
        Assert.Equal("THRUST", active.Maneuver);
        Assert.Equal(1f, feedback.TranslationActivity);
    }

    private static ShipActuatorInstance CreateActuator(
        long instanceId,
        ShipActuatorRole role,
        Vector3 position,
        Vector3 thrustDirection,
        float maximumThrust,
        Vector3? torqueAxis = null,
        float maximumTorque = 0f) =>
        new(
            InstanceId: instanceId,
            Role: role,
            Position: position,
            ThrustDirection: thrustDirection,
            MaximumThrust: maximumThrust,
            TorqueAxis: torqueAxis ?? Vector3.UnitY,
            MaximumTorque: maximumTorque,
            PowerDraw: 0f,
            HeatOutput: 0f,
            ResponseTimeSeconds: 0f,
            MaximumGimbalAngleDegrees: 0f,
            MaximumAngularMomentum: maximumTorque > 0f ? 100f : 0f,
            Priority: 1);
}
