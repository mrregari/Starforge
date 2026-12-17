using System.Numerics;

namespace Engine.Entities;

/// <summary>
/// Описание типа корабельного блока, которое берётся из прототипа: масса, прочность, цвет и правила стройки.
/// Числовой Id блока в сетке здесь не хранится: его назначает <see cref="Structures.BlockRegistry"/> при загрузке,
/// чтобы блоки из разных модов не могли получить один и тот же номер.
/// </summary>
public sealed class ShipBlockComponent : IComponent
{
    public ShipBlockComponent(float mass, ushort maxHealth, bool isCore = false, bool buildable = true,
        Vector3? color = null, int sortOrder = 100)
    {
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса блока должна быть положительным конечным числом.");
        if (maxHealth == 0)
            throw new ArgumentOutOfRangeException(nameof(maxHealth), "Максимальное здоровье блока должно быть больше нуля.");

        Vector3 value = color ?? new Vector3(0.8f, 0.8f, 0.8f);
        if (!IsUnit(value.X) || !IsUnit(value.Y) || !IsUnit(value.Z))
            throw new ArgumentOutOfRangeException(nameof(color), "Компоненты цвета должны быть числами от 0 до 1.");

        Mass = mass;
        MaxHealth = maxHealth;
        IsCore = isCore;
        Buildable = buildable;
        Color = value;
        SortOrder = sortOrder;
    }

    public float Mass { get; }

    /// <summary>Здоровье нового блока этого типа.</summary>
    public ushort MaxHealth { get; }

    /// <summary>Ядро структуры (мостик): создаётся вместе со структурой, его нельзя снять вручную.</summary>
    public bool IsCore { get; }

    /// <summary>Можно ли ставить блок вручную. Ядро ставить нельзя, даже если здесь true.</summary>
    public bool Buildable { get; }

    /// <summary>Цвет блока (RGB от 0 до 1) для отрисовки.</summary>
    public Vector3 Color { get; }

    /// <summary>Порядок в списке блоков для стройки: меньше значит раньше.</summary>
    public int SortOrder { get; }

    private static bool IsUnit(float value) => float.IsFinite(value) && value is >= 0f and <= 1f;
}
