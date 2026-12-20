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
    public void OneOffsetManeuveringThrusterProvidesOnlyOnePitchDirection()
    {
        ShipActuatorInstance engine = CreateActuator(
            1, ShipActuatorRole.ManeuveringThruster,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [engine], Vector3.Zero, UniformInertia);

        Assert.Equal(0f, stats.Pitch.Positive);
        Assert.True(stats.Pitch.Negative > 0f);
        Assert.Equal(0f, stats.Yaw.Maximum);
        Assert.Equal(0f, stats.Roll.Maximum);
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

        // Смещённый главный двигатель может создавать побочный момент при разгоне,
        // но не получает команду поворота, если линейная тяга не включена.
        Assert.Equal(0f, stats.Pitch.Positive);
        Assert.True(stats.Pitch.Negative > 0f);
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

        Assert.Equal(0f, stats.Pitch.Maximum);
        Assert.Equal(0f, stats.Roll.Maximum);
        Assert.Equal(0.75f, stats.Yaw.Positive, 5);
        Assert.Equal(0.75f, stats.Yaw.Negative, 5);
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

        Assert.True(stats.Pitch.Negative > 0f);
        Assert.Equal(0f, stats.Pitch.Positive);
        Assert.Empty(idleFeedback.ActiveActuators);
    }

    [Fact]
    public void LegacyTorqueFillsOnlyMissingDirectionsOnActuatorAxes()
    {
        ShipActuatorInstance pitchEngine = CreateActuator(
            1, ShipActuatorRole.ManeuveringThruster,
            Vector3.UnitY, -Vector3.UnitZ, 10f);

        ShipManeuveringStats stats = ShipManeuveringProfile.Calculate(
            [pitchEngine], Vector3.Zero, UniformInertia, fallbackTorque: 20f);

        // Двигатель создаёт только отрицательный момент X; legacy значение
        // заполняет отсутствующее положительное направление и остальные оси.
        Assert.True(stats.Pitch.Positive > 0f);
        Assert.True(stats.Pitch.Negative > 0f);
        Assert.True(stats.Yaw.Positive > 0f);
        Assert.True(stats.Yaw.Negative > 0f);
        Assert.True(stats.Roll.Positive > 0f);
        Assert.True(stats.Roll.Negative > 0f);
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
