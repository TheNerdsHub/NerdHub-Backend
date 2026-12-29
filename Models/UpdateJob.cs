using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public enum UpdateJobKind
{
    Libraries,
    Prices,
    Metadata,
    Wishlists,
    PendingMetadata,
    SteamMatchReview,
    ItadBackfill,
    Availability,
    SteamIgdb
}

public class UpdateJob
{
    [BsonId]
    public string Id { get; init; } = Guid.NewGuid().ToString();
    [BsonIgnoreIfNull]
    public string? ActiveKey { get; set; }
    public UpdateJobKind Kind { get; init; }
    public string? SteamIds { get; init; }
    public bool OverrideExisting { get; init; }
    [BsonIgnoreIfNull]
    public string[]? GameIds { get; init; }
    [BsonIgnoreIfDefault]
    public bool MissingOnly { get; init; }
    public List<int>? AppIds { get; init; }
    public int BatchSize { get; init; }
    public DateTime QueuedAt { get; init; } = DateTime.UtcNow;
    public string? AttemptId { get; set; }
    public int Attempt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? CancelRequestedAt { get; set; }
    public string? RetryOf { get; init; }
    public DateTime? LeaseUntil { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public ProgressInfo Progress { get; set; } = new() { Phase = "Queued", Message = "Waiting to start." };
    public string? ResultJson { get; set; }
}
