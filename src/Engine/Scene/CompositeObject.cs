namespace Engine.Scene;

/// <summary>Объект-контейнер, предназначенный для объединения дочерних объектов в составную сущность.</summary>
public sealed class CompositeObject : SceneObject
{
    public CompositeObject(string name) : base(name) { }

    public SceneObject AddPart(SceneObject part)
    {
        AddChild(part);
        return part;
    }
}
