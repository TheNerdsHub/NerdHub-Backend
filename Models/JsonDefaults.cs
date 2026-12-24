using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Models;

/// <summary>
/// The JSON configuration used for API responses.
/// <para>
/// This lives with the models, and is applied from a single place, so that tests
/// serialize exactly the way the running service does. A test that constructs its own
/// options will happily pass against a contract the app never actually produces.
/// </para>
/// </summary>
public static class JsonDefaults
{
    /// <summary>Applies NerdHub's converters to an existing options instance (e.g. MVC's).</summary>
    public static void Apply(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Converters.Add(new ObjectIdJsonConverter());
    }

    /// <summary>
    /// A standalone copy of the response options, matching what MVC is configured with.
    /// </summary>
    public static JsonSerializerOptions CreateResponseOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Apply(options);
        return options;
    }
}

// Steam encodes its plain-text summaries. Decode once on output, including for
// previously imported games. Rich descriptions and user notes have separate contracts.
internal sealed class GameSummaryConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(WebUtility.HtmlDecode(value));
}
