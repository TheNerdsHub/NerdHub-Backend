namespace NerdHub.Models;

public sealed record AvailabilityChange(string GameId, string Name, string[] Added, string? Issue = null);

// Only the review sample is capped. Keep all failed identifiers for a targeted retry.
public sealed record AvailabilityResult(int Checked, int Updated, int NewStores, int Unmatched,
    int Ambiguous, int Failed, string[] FailedGameIds, AvailabilityChange[] Changes);
