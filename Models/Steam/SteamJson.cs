using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

/// <summary>
/// The options used to read Steam's payloads.
/// <para>
/// Shared, and deliberately a single instance: tests that build their own copy can drift
/// from production and then pass against parsing behaviour the service never performs.
/// Reusing one instance also avoids rebuilding System.Text.Json's type-metadata cache,
/// which is per-options and expensive.
/// </para>
/// </summary>
public static class SteamJson
{
    /// <remarks>
    /// No naming policy: every property name is declared explicitly on the DTOs, because
    /// Steam's payloads are not consistently snake_case.
    /// </remarks>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
}
