using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed class UpdateRequest
{
    public string Kind { get; set; } = "";
    public string[] SteamIds { get; set; } = [];
    public int[] AppIds { get; set; } = [];
    public bool OverrideExisting { get; set; }
    public int BatchSize { get; set; } = 400;
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameId { get; set; }
    [BsonIgnoreIfDefault, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MissingOnly { get; set; }
    // Inspect misspelled targets at the API boundary. Normalized schedules
    // discard these fields, including optional caller tracing information.
    [BsonIgnore, JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}
