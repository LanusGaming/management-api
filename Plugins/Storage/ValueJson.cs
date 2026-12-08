using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Runtime;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Management.Api.Plugins.Storage;

// Language values as JSON, for jsonb columns. Records are objects; durations and times, which JSON
// doesn't have, are {"$duration": seconds} and {"$time": "ISO 8601"}.
public static class ValueJson
{
    private const string DurationMarker = "$duration";
    private const string TimeMarker = "$time";

    public static string SerializeFields(IReadOnlyDictionary<string, Value> fields) =>
        Serialize(writer => WriteFields(writer, fields));

    public static IReadOnlyDictionary<string, Value> DeserializeFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReadFields(document.RootElement);
    }

    public static string SerializeFiring(Firing firing) => Serialize(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("name", firing.Name);
        writer.WriteString("key", firing.Key);
        writer.WriteString("time", firing.Time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        writer.WritePropertyName("fields");
        WriteFields(writer, firing.Fields);
        if (firing.OccurrenceId is { } id)
            writer.WriteNumber("occurrenceId", id);
        else
            writer.WriteNull("occurrenceId");
        writer.WriteEndObject();
    });

    public static Firing DeserializeFiring(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new Firing(
            root.GetProperty("name").GetString()!,
            root.GetProperty("key").GetString(),
            DateTimeOffset.Parse(root.GetProperty("time").GetString()!, CultureInfo.InvariantCulture).ToUniversalTime(),
            ReadFields(root.GetProperty("fields")),
            root.GetProperty("occurrenceId").ValueKind == JsonValueKind.Number ? root.GetProperty("occurrenceId").GetInt64() : null);
    }

    public static void Write(Utf8JsonWriter writer, Value value)
    {
        switch (value.Kind)
        {
            case ValueKind.Null:
                writer.WriteNullValue();
                break;
            case ValueKind.Bool:
                writer.WriteBooleanValue(value.AsBool);
                break;
            case ValueKind.Number:
                writer.WriteNumberValue(value.AsNumber);
                break;
            case ValueKind.String:
                writer.WriteStringValue(value.AsString);
                break;
            case ValueKind.Duration:
                writer.WriteStartObject();
                writer.WriteNumber(DurationMarker, value.AsDuration.TotalSeconds);
                writer.WriteEndObject();
                break;
            case ValueKind.Time:
                writer.WriteStartObject();
                writer.WriteString(TimeMarker, value.AsTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
                break;
            case ValueKind.List:
                writer.WriteStartArray();
                foreach (var item in value.AsList)
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                WriteFields(writer, value.AsRecord);
                break;
        }
    }

    public static Value Read(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return Value.List(element.EnumerateArray().Select(Read).ToList());
        if (element.ValueKind != JsonValueKind.Object)
            return Value.FromJson(element);

        var list = element.EnumerateObject().ToList();
        if (list is [{ Name: DurationMarker, Value.ValueKind: JsonValueKind.Number } duration])
            return Value.Duration(TimeSpan.FromSeconds(duration.Value.GetDouble()));
        if (list is [{ Name: TimeMarker, Value.ValueKind: JsonValueKind.String } time])
            return Value.Time(DateTimeOffset.Parse(time.Value.GetString()!, CultureInfo.InvariantCulture).ToUniversalTime());
        return Value.Record(ReadFields(element));
    }

    private static Dictionary<string, Value> ReadFields(JsonElement element)
    {
        var fields = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            fields[property.Name] = Read(property.Value);
        return fields;
    }

    private static void WriteFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, Value> fields)
    {
        writer.WriteStartObject();
        foreach (var (name, value) in fields)
        {
            writer.WritePropertyName(name);
            Write(writer, value);
        }
        writer.WriteEndObject();
    }

    private static string Serialize(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        // Relaxed escaping keeps text readable in the database (this JSON never ends up in HTML)
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // EF Core: data is never changed after it's written, so comparing references is enough
    public static readonly ValueConverter<IReadOnlyDictionary<string, Value>, string> FieldsConverter =
        new(fields => SerializeFields(fields), json => DeserializeFields(json));

    public static readonly ValueComparer<IReadOnlyDictionary<string, Value>> FieldsComparer =
        new((a, b) => ReferenceEquals(a, b), fields => fields.Count, fields => fields);

    public static readonly ValueConverter<Firing, string> FiringConverter =
        new(firing => SerializeFiring(firing), json => DeserializeFiring(json));

    public static readonly ValueComparer<Firing> FiringComparer =
        new((a, b) => ReferenceEquals(a, b), firing => firing.Name.GetHashCode(), firing => firing);
}
