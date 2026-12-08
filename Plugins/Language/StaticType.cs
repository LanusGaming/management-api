namespace Management.Api.Plugins.Language;

public enum TypeKind { Any, Null, Bool, Number, String, Duration, Time, Record, List }

// The type of an expression as far as it is known when a plugin loads. Raw source input (e.g. Docker's
// JSON) is `Any`: its structure isn't declared, so nothing about it can be checked. Declared data
// (source outputs, events) are records with known fields.
public sealed class StaticType
{
    private StaticType(TypeKind kind, IReadOnlyDictionary<string, StaticType>? fields = null)
    {
        Kind = kind;
        Fields = fields;
    }

    public TypeKind Kind { get; }

    // Fields of a record type; null when the record's fields aren't known
    public IReadOnlyDictionary<string, StaticType>? Fields { get; }

    public static readonly StaticType Any = new(TypeKind.Any);
    public static readonly StaticType Null = new(TypeKind.Null);
    public static readonly StaticType Bool = new(TypeKind.Bool);
    public static readonly StaticType Number = new(TypeKind.Number);
    public static readonly StaticType String = new(TypeKind.String);
    public static readonly StaticType Duration = new(TypeKind.Duration);
    public static readonly StaticType Time = new(TypeKind.Time);

    public static StaticType Record(IReadOnlyDictionary<string, StaticType> fields) => new(TypeKind.Record, fields);

    // Lists: the type of their items isn't tracked (they come from raw input)
    public static readonly StaticType List = new(TypeKind.List);

    // Known types can be checked against each other; Any and Null fit everywhere
    public bool IsKnown => Kind is not (TypeKind.Any or TypeKind.Null);

    public static StaticType Of(ValueKind kind) => kind switch
    {
        ValueKind.Null => Null,
        ValueKind.Bool => Bool,
        ValueKind.Number => Number,
        ValueKind.String => String,
        ValueKind.Duration => Duration,
        ValueKind.Time => Time,
        ValueKind.List => List,
        _ => Any
    };

    public static StaticType FromKind(TypeKind kind) => kind switch
    {
        TypeKind.Null => Null,
        TypeKind.Bool => Bool,
        TypeKind.Number => Number,
        TypeKind.String => String,
        TypeKind.Duration => Duration,
        TypeKind.Time => Time,
        TypeKind.List => List,
        _ => Any
    };

    public string Describe() => Kind switch
    {
        TypeKind.Any => "any value",
        TypeKind.Null => "null",
        TypeKind.Bool => "true/false",
        TypeKind.Number => "a number",
        TypeKind.String => "text",
        TypeKind.Duration => "a duration",
        TypeKind.Time => "a time",
        TypeKind.List => "a list",
        _ => "an event"
    };

    public override string ToString() => Kind.ToString();
}
