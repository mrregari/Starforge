using System.Numerics;
using Engine.Entities;
using GameShared.Components;

namespace GameShared.Systems;

/// <summary>
/// Преобразует принятый сервером ввод в линейную и угловую скорость корабля.
/// Компонент управления хранит намерение игрока, а эта система изменяет физическое состояние.
/// </summary>
public sealed class ShipControlSystem : IEntitySystem
{
    public const float MaximumForwardSpeed = 12f;
    public const float MaximumAngularSpeed = 1.2f;

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            if (!entity.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
                || control is null)
            {
                continue;
            }

            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            ShipControlState input = control.Input;

            // Локальное направление вперёд в Starforge — отрицательная ось Z.
            Vector3 localVelocity = new(0f, 0f, -input.Throttle * MaximumForwardSpeed);
            physics.LinearVelocity = Vector3.Transform(localVelocity, transform.Rotation);

            // Тангаж, рыскание и крен задаются в локальных осях корпуса и переводятся в мировые.
            Vector3 localAngularVelocity = new(
                input.Pitch * MaximumAngularSpeed,
                input.Yaw * MaximumAngularSpeed,
                input.Roll * MaximumAngularSpeed);
            physics.AngularVelocity = Vector3.Transform(localAngularVelocity, transform.Rotation);
        }
    }
}
