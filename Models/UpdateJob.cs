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
    ItadBackfill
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
    public List<int>? AppIds { get; init; }
    public int BatchSize { get; init; }
    public DateTime QueuedAt { get; init; } = DateTime.UtcNow;
    public DateTime? LeaseUntil { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public ProgressInfo Progress { get; set; } = new() { Phase = "Queued", Message = "Waiting to start." };
    public string? ResultJson { get; set; }
}
