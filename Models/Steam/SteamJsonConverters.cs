using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

/// <summary>
/// Steam is inconsistent about scalar types: <c>categories[].id</c> arrives as a number,
/// <c>genres[].id</c> as a string, <c>required_age</c> as either. Newtonsoft coerced these
/// silently; System.Text.Json does not, so we coerce deliberately and keep the string
/// representation the API has always exposed.
/// </summary>
public sealed class FlexibleStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out var l)
                ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            _ => throw new JsonException($"Cannot convert {reader.TokenType} to string.")
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

/// <summary>
/// Steam sends <c>is_recurring_subscription</c> as the string <c>"false"</c> rather than a
/// JSON boolean. Newtonsoft coerced it; preserve that so the field stays a boolean on the wire.
/// </summary>
public sealed class FlexibleBooleanConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Null => false,
            JsonTokenType.Number => reader.GetDouble() != 0,
            JsonTokenType.String => bool.TryParse(reader.GetString(), out var b)
                ? b
                : reader.GetString() is "1" or "yes",
            _ => throw new JsonException($"Cannot convert {reader.TokenType} to bool.")
        };

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) =>
        writer.WriteBooleanValue(value);
}

/// <summary>
/// Same coercion as <see cref="FlexibleStringConverter"/>, for arrays such as
/// <c>content_descriptors.ids</c>, which Steam sends as <c>[2, 5]</c>.
/// </summary>
public sealed class FlexibleStringListConverter : JsonConverter<List<string>?>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected array, got {reader.TokenType}.");

        var scalar = new FlexibleStringConverter();
        var items = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var value = scalar.Read(ref reader, typeof(string), options);
            if (value is not null) items.Add(value);
        }
        return items;
    }

    public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
    {
        if (value is null) { writer.WriteNullValue(); return; }
        writer.WriteStartArray();
        foreach (var item in value) writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

/// <summary>
/// Steam sends the *_requirements fields as an object when present and as an empty
/// array (<c>[]</c>) when the platform is unsupported. Treat the array form as absent.
/// </summary>
public sealed class SteamRequirementsConverter : JsonConverter<SteamRequirements?>
{
    public override SteamRequirements? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.StartObject:
                return JsonSerializer.Deserialize<SteamRequirements>(ref reader, options);
            case JsonTokenType.StartArray:
                reader.Skip();
                return null;
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} for requirements.");
        }
    }

    public override void Write(Utf8JsonWriter writer, SteamRequirements? value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);

    // Passing `options` straight through does not recurse: this converter is attached with
    // [JsonConverter] on the *properties* that use it, never registered in
    // options.Converters, so serializing SteamRequirements itself will not re-enter it.
    // Cloning the options here instead would rebuild System.Text.Json's type-metadata
    // cache on every call — three times per game on the ingest path.
}
