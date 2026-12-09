using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;

namespace NerdHub.Models;

/// <summary>
/// Serializes <see cref="ObjectId"/> as its 24-character hex string.
/// <para>
/// System.Text.Json has no knowledge of ObjectId and would otherwise reflect over it,
/// emitting an object of Timestamp/Machine/Pid/Increment — which is neither usable by
/// clients nor round-trippable.
/// </para>
/// </summary>
public sealed class ObjectIdJsonConverter : JsonConverter<ObjectId>
{
    public override ObjectId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return ObjectId.Empty;

        var value = reader.GetString();
        return string.IsNullOrEmpty(value) ? ObjectId.Empty : ObjectId.Parse(value);
    }

    public override void Write(Utf8JsonWriter writer, ObjectId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
