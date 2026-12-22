using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed class ScheduledTask
{
    [BsonId]
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public required UpdateRequest Task { get; init; }
    public required string Frequency { get; init; }
    public int? IntervalHours { get; init; }
    public required string TimeZoneId { get; init; }
    public required string LocalRunAt { get; init; }
    public DateTime? NextRunAt { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTime? DispatchLeaseUntil { get; init; }
    public string? LastOperationId { get; init; }
    public DateTime? LastQueuedAt { get; init; }
    public ProgressInfo? LastProgress { get; init; }
}
