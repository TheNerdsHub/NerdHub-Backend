using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

// One bounded snapshot per account and source. Missing items are review hints.
// No operation on a review can mutate an edition or its ownership.
public sealed record LibraryReview
{
    [BsonId] public required string Id { get; init; }
    public required string SteamId { get; init; }
    public required string Source { get; init; }
    public required DateTime CheckedAt { get; init; }
    public required string Status { get; init; }
    public DateTime? LastSuccess { get; init; }
    public DateTime? LastComplete { get; init; }
    public long Revision { get; init; }
    public ObjectId[] Added { get; init; } = [];
    public ObjectId[] Missing { get; init; } = [];
    public ObjectId[] Kept { get; init; } = [];
}
