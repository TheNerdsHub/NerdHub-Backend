using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed record SpeakerAlias(string Source, string Target);
public sealed record SpeakerChange(string Source, string? Target, long Revision);
public sealed record SpeakerGroup(string Id, string Name, List<string> Members);
public sealed record SpeakerGroupEdit(string? Id, string Name, string[] Members, long? Revision);

public sealed class QuoteAliases
{
    [BsonId]
    public string Id { get; set; } = "speakers";
    public long Revision { get; set; }
    public List<SpeakerAlias> Rules { get; set; } = [];
    // Separate from aliases, but committed under the same revision so a concurrent
    // merge cannot put one person in two groups. Older books start with no groups.
    public List<SpeakerGroup> Groups { get; set; } = [];
}
