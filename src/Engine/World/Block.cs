namespace Engine.World;

/// <summary>Компактное описание типа блока. Id=0 зарезервирован под воздух.</summary>
public readonly record struct Block(ushort Id)
{
    public bool IsAir => Id == 0;
    public static Block Air => default;
}
