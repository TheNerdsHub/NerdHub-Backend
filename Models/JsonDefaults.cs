using System.Text.Json;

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
