using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed record SpeakerAlias(string Source, string Target);
public sealed record SpeakerChange(string Source, string? Target, long Revision);

public sealed class QuoteAliases
{
    [BsonId]
    public string Id { get; set; } = "speakers";
    public long Revision { get; set; }
    public List<SpeakerAlias> Rules { get; set; } = [];
}
