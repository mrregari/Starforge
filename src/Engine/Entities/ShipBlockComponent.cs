using System.Numerics;
using Engine.World;

namespace Engine.Entities;

/// <summary>
/// Описание типа корабельного блока из прототипа: физические характеристики, внешний вид и правила строительства.
/// Геометрия конкретного экземпляра задаётся отдельно и может отличаться от размеров других экземпляров того же прототипа.
/// </summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData)]
public sealed class ShipBlockComponent : IComponent
{
    public ShipBlockComponent(
        float mass,
        ushort maxHealth,
        bool isCore = false,
        bool buildable = true,
        Vector3? color = null,
        int sortOrder = 100,
        bool canResize = true,
        Vector3? minSize = null,
        Vector3? maxSize = null,
        BlockShapeKind shape = BlockShapeKind.Box,
        float maxThrust = 0f,
        float maneuveringTorque = 0f,
        float powerDraw = 0f,
        float powerOutput = 0f,
        Vector3? thrustDirection = null)
    {
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса блока должна быть положительным конечным числом.");
        if (maxHealth == 0)
            throw new ArgumentOutOfRangeException(nameof(maxHealth), "Максимальное здоровье блока должно быть больше нуля.");

        Vector3 value = color ?? new Vector3(0.8f, 0.8f, 0.8f);
        if (!IsUnit(value.X) || !IsUnit(value.Y) || !IsUnit(value.Z))
            throw new ArgumentOutOfRangeException(nameof(color), "Компоненты цвета должны быть числами от 0 до 1.");

        if (!Enum.IsDefined(shape))
            throw new ArgumentOutOfRangeException(nameof(shape));
        ValidateNonNegative(maxThrust, nameof(maxThrust));
        ValidateNonNegative(maneuveringTorque, nameof(maneuveringTorque));
        ValidateNonNegative(powerDraw, nameof(powerDraw));
        ValidateNonNegative(powerOutput, nameof(powerOutput));

        Vector3 direction = thrustDirection ?? -Vector3.UnitZ;
        float directionLengthSquared = direction.LengthSquared();
        if (!IsFinite(direction) || !float.IsFinite(directionLengthSquared)
            || directionLengthSquared < 1e-12f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(thrustDirection),
                "Направление тяги должно быть конечным ненулевым вектором без переполнения.");
        }

        Shape = shape;
        MaxThrust = maxThrust;
        ManeuveringTorque = maneuveringTorque;
        PowerDraw = powerDraw;
        PowerOutput = powerOutput;
        ThrustDirection = Vector3.Normalize(direction);
        CanResize = canResize;
        if (!canResize)
        {
            if ((minSize is { } fixedMin && fixedMin != Vector3.One)
                || (maxSize is { } fixedMax && fixedMax != Vector3.One))
            {
                throw new ArgumentException("Для блока без масштабирования minSize и maxSize должны быть равны 1,1,1.");
            }

            MinimumSize = Vector3.One;
            MaximumSize = Vector3.One;
        }
        else
        {
            MinimumSize = minSize ?? new Vector3(BlockDimensions.MinimumSupportedDimension);
            MaximumSize = maxSize ?? new Vector3(BlockDimensions.MaximumSupportedDimension);

            if (!BlockDimensions.IsSupported(MinimumSize)
                || !BlockDimensions.IsSupported(MaximumSize)
                || MinimumSize.X > MaximumSize.X
                || MinimumSize.Y > MaximumSize.Y
                || MinimumSize.Z > MaximumSize.Z)
            {
                throw new ArgumentOutOfRangeException(nameof(minSize),
                    $"Диапазон размеров блока должен находиться в пределах {BlockDimensions.MinimumSupportedDimension}..{BlockDimensions.MaximumSupportedDimension} м и иметь minSize не больше maxSize.");
            }
        }

        Mass = mass;
        MaxHealth = maxHealth;
        IsCore = isCore;
        Buildable = buildable;
        Color = value;
        SortOrder = sortOrder;
    }

    public float Mass { get; }

    /// <summary>Здоровье эталонного экземпляра размером 1×1×1 м.</summary>
    public ushort MaxHealth { get; }

    /// <summary>Ядро структуры (мостик): создаётся вместе со структурой, его нельзя снять вручную.</summary>
    public bool IsCore { get; }

    /// <summary>Можно ли ставить блок вручную. Ядро ставить нельзя, даже если здесь true.</summary>
    public bool Buildable { get; }

    /// <summary>Цвет блока (RGB от 0 до 1) для отрисовки.</summary>
    public Vector3 Color { get; }

    /// <summary>Порядок в списке блоков для стройки: меньше значит раньше.</summary>
    public int SortOrder { get; }

    /// <summary>Разрешено ли менять размеры экземпляров этого прототипа.</summary>
    public bool CanResize { get; }

    /// <summary>Выпуклая форма блока в его нормализованном локальном пространстве.</summary>
    public BlockShapeKind Shape { get; }

    /// <summary>Минимальный размер экземпляра по каждой оси, в метрах.</summary>
    public Vector3 MinimumSize { get; }

    /// <summary>Максимальный размер экземпляра по каждой оси, в метрах.</summary>
    public Vector3 MaximumSize { get; }

    /// <summary>Максимальная тяга на кубический метр.</summary>
    public float MaxThrust { get; }

    /// <summary>Управляющий момент на кубический метр.</summary>
    public float ManeuveringTorque { get; }

    /// <summary>Потребление энергии на кубический метр при полной мощности.</summary>
    public float PowerDraw { get; }

    /// <summary>Выработка энергии на кубический метр.</summary>
    public float PowerOutput { get; }

    /// <summary>Локальное направление силы двигателя в осях установленного блока (нормализовано).</summary>
    public Vector3 ThrustDirection { get; }

    /// <summary>Проверяет, разрешён ли заданный размер этим прототипом.</summary>
    public bool AllowsSize(Vector3 size) =>
        BlockDimensions.IsSupported(size)
        && size.X >= MinimumSize.X && size.Y >= MinimumSize.Y && size.Z >= MinimumSize.Z
        && size.X <= MaximumSize.X && size.Y <= MaximumSize.Y && size.Z <= MaximumSize.Z;

    private static bool IsUnit(float value) => float.IsFinite(value) && value is >= 0f and <= 1f;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static void ValidateNonNegative(float value, string parameterName)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(parameterName, "Характеристика модуля должна быть конечным неотрицательным числом.");
    }
}
