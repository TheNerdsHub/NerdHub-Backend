namespace NerdHub.Models;

public sealed record PriceObservation(string Status, string? Country, DateTime CheckedAt, DateTime? ObservedAt = null)
{
    public const string Priced = "priced";
    public const string Free = "free";
    public const string Unavailable = "unavailable";
    public const string Stale = "stale";
    public const string Failed = "failed";
}
