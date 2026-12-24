using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed record PartySuggestion([property: BsonId] string Id, ObjectId GameId, string Ticket,
    string Summary, bool Broken, DateTime CreatedAt);

// The shared group list contains no player or Discord identifiers.
public sealed record GameNightList([property: BsonId] string Id, DateTime? ExpiresAt, int Players,
    GameNightItem[] Items);
public sealed record GameNightItem(string GameId, string Name, string Note, string? SetupUrl);
