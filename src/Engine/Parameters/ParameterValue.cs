using System.Numerics;

namespace Engine.Parameters;

public enum ParameterType : byte
{
    Number,
    Text,
    Vector3,
    Boolean
}

/// <summary>Типизированное значение динамического параметра.</summary>
public readonly struct ParameterValue
{
    private readonly double _number;
    private readonly string? _text;
    private readonly Vector3 _vector;
    private readonly bool _boolean;

    public ParameterType Type { get; }

    private ParameterValue(ParameterType type, double number = 0, string? text = null,
        Vector3 vector = default, bool boolean = false)
    {
        Type = type;
        _number = number;
        _text = text;
        _vector = vector;
        _boolean = boolean;
    }

    public static ParameterValue Number(double value) => new(ParameterType.Number, number: value);
    public static ParameterValue Text(string value) =>
        new(ParameterType.Text, text: value ?? throw new ArgumentNullException(nameof(value)));
    public static ParameterValue Vector(Vector3 value) => new(ParameterType.Vector3, vector: value);
    public static ParameterValue Boolean(bool value) => new(ParameterType.Boolean, boolean: value);

    public double AsNumber() => Type == ParameterType.Number ? _number : throw WrongType();
    public string AsText() => Type == ParameterType.Text ? _text! : throw WrongType();
    public Vector3 AsVector() => Type == ParameterType.Vector3 ? _vector : throw WrongType();
    public bool AsBoolean() => Type == ParameterType.Boolean ? _boolean : throw WrongType();

    private InvalidOperationException WrongType() =>
        new($"Нельзя прочитать параметр типа {Type} как другой тип.");
}
