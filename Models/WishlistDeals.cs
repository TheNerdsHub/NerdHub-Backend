using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed record WishlistOffer(GameOffer Offer, bool Compatible, bool Fresh);
public sealed record WishlistDeal(int AppId, string Name, bool InCatalog, string[] Interested,
    DateTime? SyncedAt, WishlistOffer[] Offers);
public sealed record WishlistDealsPage(WishlistDeal[] Items, int Total, int PageSize, string[] Stores,
    string Currency, string Country);

// All amounts use Steam hundredths, including currencies with no fractional display.
public sealed record PriceTarget(int AppId, int Amount, [param: MaxLength(200)] string? Name = null);
public sealed record PriceAlert(int AppId, string Name, string Store, string Country, string Currency, decimal Amount,
    DateTime ObservedAt, DateTime? Expiry, DateTime CreatedAt)
{
    [BsonIgnoreIfNull, JsonIgnore]
    public string? StoreId { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PriceWatchEdit(long Revision, bool Enabled, string Currency, string Country, string TimeZoneId,
    int? QuietFrom, int? QuietUntil, PriceTarget[] Targets) : IValidatableObject
{
    [BsonIgnoreIfDefault] public bool DiscordDm { get; init; }
    // The revision confirms which verified connection the member saw. The
    // recipient ID is resolved on the server and never accepted in a form.
    [BsonIgnore] public long? DiscordLinkRevision { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Revision is < 0 or long.MaxValue || Targets is not { Length: <= 50 } ||
            Targets.Any(item => item is not { AppId: > 0, Amount: >= 0 and <= 100000000 }) ||
            Targets.DistinctBy(item => item.AppId).Count() != Targets.Length)
            yield return new("Set one non-negative price per game, up to 50 games.");
        if (TimeZoneId is not { Length: > 0 and <= 100 } || !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZoneId, out _))
            yield return new("Choose a valid time zone.");
        if (QuietFrom.HasValue != QuietUntil.HasValue || QuietFrom is < 0 or >= 1440 ||
            QuietUntil is < 0 or >= 1440 || QuietFrom.HasValue && QuietFrom == QuietUntil)
            yield return new("Select both ends of the quiet period, with different times.");
    }
}

public sealed record PriceWatch(
    [property: BsonId, JsonIgnore] string Member,
    PriceWatchEdit Settings,
    PriceAlert[] Inbox,
    [property: JsonIgnore] long Version = 0,
    [property: JsonIgnore] PriceAlert[]? LastDeals = null)
{
    [BsonIgnoreIfNull, JsonIgnore] public DiscordDelivery? Discord { get; init; }
    [BsonIgnoreIfNull, JsonIgnore] public string? DiscordIssue { get; init; }
}

// Consent, new matches and the single active delivery move atomically with the
// member's price settings. A retry keeps its nonce separate from later matches.
public sealed record DiscordDelivery(string AccountId, DateTime VerifiedAt)
{
    public PriceAlert[] Pending { get; init; } = [];
    [BsonIgnoreIfNull] public PriceDigest? Digest { get; init; }
    [BsonIgnoreIfNull] public DateTime? DueAt { get; init; }
    [BsonIgnoreIfNull] public DateTime? LastSentAt { get; init; }
}

public sealed record PriceDigest(string Nonce, PriceAlert[] Alerts, int Attempts,
    [property: BsonIgnoreIfNull] string? Token);
