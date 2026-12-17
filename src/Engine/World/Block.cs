namespace Engine.World;

/// <summary>
/// Один блок: тип и текущее здоровье. Id=0 зарезервирован под воздух.
/// Здесь лежат только «горячие» данные, которые есть у каждого блока. Дополнительные свойства,
/// задаваемые позднее, хранятся в <see cref="Engine.Structures.BlockStructure"/> отдельно и только у тех блоков, которым они нужны.
/// </summary>
public readonly record struct Block(ushort Id, ushort Health)
{
    /// <summary>Создаёт блок без здоровья. Для блоков в составе структуры здоровье задаёт сама структура.</summary>
    public Block(ushort id) : this(id, 0)
    {
    }

    public bool IsAir => Id == 0;
    public static Block Air => default;

    public Block WithHealth(ushort health) => this with { Health = health };
}
