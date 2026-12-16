using System.Numerics;
using Engine.Parameters;
using Engine.Rendering;

namespace Engine.Scene;

/// <summary>Базовый объект сцены с локальным Transform и динамическими параметрами.</summary>
public class SceneObject
{
    private readonly List<SceneObject> _children = [];

    public SceneObject(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Имя объекта не может быть пустым.", nameof(name));

        Name = name;
    }

    public string Name { get; set; }
    public Transform Transform { get; } = new();
    public Mesh? Mesh { get; set; }
    public SceneObject? Parent { get; private set; }
    public IReadOnlyList<SceneObject> Children => _children;
    public ParameterSet Parameters { get; } = new();

    public Matrix4x4 WorldMatrix =>
        Parent is null ? Transform.LocalMatrix : Transform.LocalMatrix * Parent.WorldMatrix;

    public Vector3 WorldPosition => Vector3.Transform(Vector3.Zero, WorldMatrix);

    public void AddChild(SceneObject child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (ReferenceEquals(child, this))
            throw new InvalidOperationException("Объект не может быть собственным родителем.");

        for (SceneObject? ancestor = this; ancestor is not null; ancestor = ancestor.Parent)
            if (ReferenceEquals(ancestor, child))
                throw new InvalidOperationException("Нельзя добавить объект в собственного потомка.");

        child.Parent?._children.Remove(child);
        child.Parent = this;
        if (!_children.Contains(child))
            _children.Add(child);
    }

    public bool RemoveChild(SceneObject child)
    {
        if (!_children.Remove(child))
            return false;

        child.Parent = null;
        return true;
    }

    public Matrix4x4 GetWorldMatrix() => WorldMatrix;
}
