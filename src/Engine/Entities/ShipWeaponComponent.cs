using System.Numerics;

namespace Engine.Entities;

/// <summary>Профиль оружейного модуля, задаваемый прототипом установленного блока.</summary>
[ComponentStatePolicy(ComponentStatePolicy.PrototypeData)]
public sealed class ShipWeaponComponent : IComponent
{
    public ShipWeaponComponent(
        float damage = 10f,
        float range = 100f,
        float shotsPerSecond = 2f,
        Vector3? muzzleDirection = null,
        Vector3? muzzleOffset = null,
        float aimToleranceDegrees = 180f,
        int group = 1,
        float projectileSpeed = 120f)
    {
        ValidatePositive(damage, nameof(damage), 100_000f);
        ValidatePositive(range, nameof(range), 100_000f);
        ValidatePositive(shotsPerSecond, nameof(shotsPerSecond), 20f);
        ValidatePositive(projectileSpeed, nameof(projectileSpeed), 5_000f);

        if (!float.IsFinite(aimToleranceDegrees)
            || aimToleranceDegrees is < 0f or > 180f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(aimToleranceDegrees),
                "Допуск наведения должен находиться в диапазоне 0..180 градусов.");
        }

        if (group is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(group), "Группа вооружения должна быть в диапазоне 1..9.");

        Vector3 direction = muzzleDirection ?? -Vector3.UnitZ;
        if (!IsFinite(direction)
            || !float.IsFinite(direction.LengthSquared())
            || direction.LengthSquared() < 1e-12f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(muzzleDirection),
                "Направление дула должно быть конечным ненулевым вектором.");
        }

        Vector3 offset = muzzleOffset ?? Vector3.Zero;
        if (!IsFinite(offset) || offset.LengthSquared() > 10_000f)
            throw new ArgumentOutOfRangeException(nameof(muzzleOffset));

        Damage = damage;
        Range = range;
        ShotsPerSecond = shotsPerSecond;
        ProjectileSpeed = projectileSpeed;
        MuzzleDirection = Vector3.Normalize(direction);
        MuzzleOffset = offset;
        AimToleranceDegrees = aimToleranceDegrees;
        MinimumAimDot = MathF.Cos(aimToleranceDegrees * (MathF.PI / 180f));
        Group = group;
    }

    /// <summary>Урон одного подтверждённого попадания.</summary>
    public float Damage { get; }

    /// <summary>Максимальная дальность выстрела в метрах.</summary>
    public float Range { get; }

    /// <summary>Максимальная частота выстрелов одного экземпляра модуля.</summary>
    public float ShotsPerSecond { get; }

    /// <summary>Начальная скорость снаряда относительно дула, метров в секунду.</summary>
    public float ProjectileSpeed { get; }

    /// <summary>Направление дула в локальных осях установленного блока.</summary>
    public Vector3 MuzzleDirection { get; }

    /// <summary>Смещение точки появления выстрела от центра блока в локальных осях блока.</summary>
    public Vector3 MuzzleOffset { get; }

    /// <summary>Максимальное отклонение прицела от оси дула. 180° сохраняет поведение старого свободного hitscan.</summary>
    public float AimToleranceDegrees { get; }

    /// <summary>Косинус допуска наведения, заранее рассчитанный при загрузке прототипа.</summary>
    public float MinimumAimDot { get; }

    /// <summary>Логическая группа вооружения 1..9.</summary>
    public int Group { get; }

    private static void ValidatePositive(float value, string parameterName, float maximum)
    {
        if (!float.IsFinite(value) || value <= 0f || value > maximum)
            throw new ArgumentOutOfRangeException(parameterName, $"Значение должно быть в диапазоне (0..{maximum}].");
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
