using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

/// <summary>
/// The persisted edition document. GameDetailResponse defines the client contract.
/// <para>
/// This is deliberately NOT the Steam wire format — see <c>Models/Steam</c> for that.
/// Steam's payload is mapped into this type once, on ingest.
/// </para>
/// <para>
/// Two naming contracts are in play and both are load-bearing:
/// BSON element names must match what is already in Mongo (a camel-case convention is
/// registered at startup, with explicit <see cref="BsonElementAttribute"/> for the
/// handful that differ), and JSON names must match what the frontend and Discord bot
/// already consume (camel-case via <c>JsonSerializerDefaults.Web</c>, with explicit
/// <see cref="JsonPropertyNameAttribute"/> for the exceptions).
/// </para>
/// </summary>
[BsonIgnoreExtraElements]
public class GameDetails
{
    [BsonIgnore]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameEdition[]? Editions { get; set; }

    // Only attached to resolved reads. Provider prices and links belong to the selected edition.
    [BsonIgnore, JsonIgnore]
    internal GameDetails? MatchedEdition { get; set; }

    // Transient metadata patch. An omitted property must leave both the saved
    // value and any default behind a manual override untouched.
    [BsonIgnore, JsonIgnore]
    internal IReadOnlySet<string>? SuppliedMetadataFields { get; init; }

    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MatchedAppId => MatchedEdition?.Appid;

    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? BestOffer { get; set; }

    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? SteamOffer { get; set; }
    [BsonIgnore, JsonIgnore]
    internal StoreListing[]? Listings { get; set; }

    // Only user edits advance this counter. Provider and price refreshes never touch it.
    [BsonIgnoreIfDefault]
    public long EditRevision { get; set; }

    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? EditableManualOwners { get; set; }

    /// <summary>
    /// The game's own identity, independent of any storefront. Deliberately not the Steam
    /// appid: a game may originate from a store that has no appid at all.
    /// </summary>
    /// <remarks>
    /// Generated on construction, not left as <see cref="ObjectId.Empty"/>. A default
    /// value would make every freshly-mapped Steam game share the all-zero id, so the
    /// second insert of a batch would collide on the primary key.
    /// </remarks>
    [BsonId]
    [JsonPropertyName("id")]
    public ObjectId Id { get; set; } = ObjectId.GenerateNewId();

    /// <summary>
    /// Steam's app id, when the game exists on Steam. Null for titles from other stores.
    /// <para>
    /// Uniqueness is enforced by a <b>sparse</b> unique index created at startup — see
    /// <c>MongoIndexInitializer</c>. It used to come free from being <c>_id</c>; that
    /// guarantee is unchanged in strength, but it now lives in an index rather than in
    /// the primary key, so do not remove that index.
    /// </para>
    /// <para>
    /// <see cref="BsonIgnoreIfNullAttribute"/> is load-bearing, not tidiness: a sparse
    /// index skips documents that are *missing* the field but still indexes an explicit
    /// null, so storing <c>appid: null</c> would let only one game without a Steam id
    /// exist — the second would be rejected with a duplicate-key error.
    /// </para>
    /// </summary>
    [BsonIgnoreIfNull]
    [JsonPropertyName("appid")]
    public int? Appid { get; set; }

    public string? Type { get; set; }
    public string? Name { get; set; }
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SearchAliases { get; set; }
    public string? RequiredAge { get; set; }
    public bool? IsFree { get; set; }
    public string? ControllerSupport { get; set; }
    public List<int>? Dlc { get; set; }
    public string? DetailedDescription { get; set; }
    public string? AboutTheGame { get; set; }
    [JsonConverter(typeof(GameSummaryConverter))]
    public string? ShortDescription { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlatformName { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LibrarySource { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public string? LibraryGameKey { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public bool? IsPlayniteImport { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public bool? NeedsSteamMetadata { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IgdbId { get; set; }

    // Evidence for manual duplicate review. An IGDB parent can also mean DLC or
    // an expansion, so keep its type alongside it and never merge on ID alone.
    [BsonIgnoreIfNull, JsonIgnore]
    public string? IgdbType { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public long? IgdbParentId { get; set; }

    // Catalog availability is independent of the systems for a particular copy or play mode.
    [BsonIgnoreIfNull, JsonIgnore]
    public string[]? IgdbPlatforms { get; set; }

    // Review evidence is private to admins. It is never an IGDB identity until
    // an exact product match or an administrator actually links this edition.
    [BsonIgnoreIfNull, JsonIgnore]
    public string? SteamIgdbStatus { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public long[]? SteamIgdbCandidates { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public DateTime? SteamIgdbCheckedAt { get; set; }

    // A provider can move a Steam product after it has been linked. Keep
    // how we linked it separate from the latest need for admin review.
    [BsonIgnoreIfNull, JsonIgnore]
    public DateTime? SteamIgdbConflictAt { get; set; }

    [BsonIgnore, JsonIgnore]
    public string? SteamIgdbReviewStatus => SteamIgdbConflictAt.HasValue ? "conflict" : SteamIgdbStatus;

    [BsonIgnore, JsonIgnore]
    internal GameAvailability? Availability { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItadId { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public Dictionary<string, string>? ItadProducts { get; set; }

    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Storefront[]? Storefronts { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public string[]? ExcludedStoreIds { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public DateTime? StorefrontsCheckedAt { get; set; }

    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsPrices? UsPrices { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public bool? IgnoreSteamMatch { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public DateTime? SteamMatchIgnoredAt { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public List<string>? ManualFields { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public BsonDocument? ProviderDefaults { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public Dictionary<string, string>? FieldSources { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public Dictionary<string, int>? ManualPlaytimeMinutes { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? ManualOwners { get; set; }

    // Only the editable links of this document. Merged editions keep their own links.
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OwnerLink>? OwnerLinks { get; set; }

    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? OwnerPlatforms { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore]
    public byte[]? ManualCover { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public byte[]? ManualPortrait { get; set; }

    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortraitImage { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public ImageCredit? HeaderArt { get; set; }

    [BsonIgnoreIfNull, JsonIgnore]
    public ImageCredit? PortraitArt { get; set; }

    public FullGame? FullGame { get; set; }
    public string? SupportedLanguages { get; set; }
    public string? HeaderImage { get; set; }
    public string? CapsuleImage { get; set; }

    // Named with a lowercase "v" on purpose: both wire contracts say "capsuleImagev5".
    public string? CapsuleImagev5 { get; set; }

    public string? Website { get; set; }
    public Requirements? PcRequirements { get; set; }
    public Requirements? MacRequirements { get; set; }
    public Requirements? LinuxRequirements { get; set; }
    public string? LegalNotice { get; set; }
    public string? ExtUserAccountNotice { get; set; }
    public List<string>? Developers { get; set; }
    public List<string>? Publishers { get; set; }
    public List<Demo>? Demos { get; set; }
    public PriceOverview? PriceOverview { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PriceObservation? PriceObservation { get; set; }
    public List<int>? Packages { get; set; }
    public List<PackageGroup>? PackageGroups { get; set; }
    public Platforms? Platforms { get; set; }
    public Metacritic? Metacritic { get; set; }
    public List<Category>? Categories { get; set; }

    [BsonIgnoreIfNull]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyPlay? PartyPlay { get; set; }

    public List<Genre>? Genres { get; set; }
    public List<Screenshot>? Screenshots { get; set; }
    public List<Movie>? Movies { get; set; }
    public Recommendations? Recommendations { get; set; }
    public Achievements? Achievements { get; set; }
    public ReleaseDate? ReleaseDate { get; set; }
    public SupportInfo? SupportInfo { get; set; }
    public string? Background { get; set; }
    public string? BackgroundRaw { get; set; }
    public ContentDescriptors? ContentDescriptors { get; set; }
    public Ratings? Ratings { get; set; }

    [BsonElement("LastModifiedTime")]
    public string LastModifiedTime { get; set; } = DateTime.UtcNow.ToString("o");

    public OwnedBy? OwnedBy { get; set; } = new OwnedBy();

    [BsonElement("PlaytimeByUser")]
    public Dictionary<string, UserPlaytimeData>? PlaytimeByUser { get; set; }

    [BsonIgnore]
    public int TotalPlaytimeMinutes => (int)Math.Clamp(
        (PlaytimeByUser?.Values.Sum(p => (long)p.PlaytimeForever) ?? 0) +
        (ManualOwners?.Sum(owner => (long)(owner.PlaytimeMinutes ?? 0)) ?? 0), 0, int.MaxValue);

    [BsonIgnore]
    public string TotalPlaytimeFormatted => FormatPlaytime(TotalPlaytimeMinutes);

    /// <summary>
    /// Most recent play across all owners, as UTC. Returns null when nobody has played it.
    /// </summary>
    [BsonIgnore]
    public DateTime? LastPlayedDate
    {
        get
        {
            var latest = PlaytimeByUser?.Values
                .Where(p => p.RtimeLastPlayed > 0)
                .Select(p => p.RtimeLastPlayed)
                .DefaultIfEmpty(0)
                .Max() ?? 0;

            return latest > 0 ? DateTimeOffset.FromUnixTimeSeconds(latest).UtcDateTime : null;
        }
    }

    [BsonIgnore]
    public string? LastPlayedDateFormatted => LastPlayedDate?.ToString("MMM dd, yyyy");

    internal static string FormatPlaytime(int minutes)
    {
        if (minutes == 0) return "Never played";

        var hours = minutes / 60;
        var remainingMinutes = minutes % 60;

        if (hours == 0) return $"{remainingMinutes}m";
        if (remainingMinutes == 0) return $"{hours}h";

        return $"{hours}h {remainingMinutes}m";
    }
}

[BsonIgnoreExtraElements]
public record ManualGameOwner(string Name, int? PlaytimeMinutes);

public sealed record OwnerLink(string SteamId, string? Platform);

public sealed record GameEdition(ObjectId Id, int? Appid, string? Name, string? PlatformName, string? LibrarySource)
{
    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAvailability? Availability { get; init; }
    public long EditRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyPlay? PartyPlay { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IgdbId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItadId { get; init; }
}

[BsonIgnoreExtraElements]
public class OwnedBy
{
    // Indexed union of linked accounts from imports and editor links, across stores.
    public List<string>? SteamId { get; set; }
    public string? EpicId { get; set; }

    // Absent on legacy documents where all linked accounts belong to this edition.
    [BsonIgnoreIfNull, JsonIgnore]
    public List<OwnerLink>? LibraryOwners { get; set; }
}

[BsonIgnoreExtraElements]
public class FullGame
{
    [BsonElement("appid")]
    [JsonPropertyName("appid")]
    public int AppId { get; set; }

    public string? Name { get; set; }
}

[BsonIgnoreExtraElements]
public class Demo
{
    [BsonElement("appid")]
    [JsonPropertyName("appid")]
    public int AppId { get; set; }

    public string? Description { get; set; }
}

[BsonIgnoreExtraElements]
public class Requirements
{
    public string? Minimum { get; set; }
    public string? Recommended { get; set; }
}

[BsonIgnoreExtraElements]
public class PriceOverview
{
    public string? Currency { get; set; }

    /// <summary>Price in Steam Store hundredths, including for currencies such as JPY. Stored as Decimal128.</summary>
    public decimal Initial { get; set; }

    /// <summary>Price in Steam Store hundredths, including for currencies such as JPY. Stored as Decimal128.</summary>
    public decimal Final { get; set; }

    public int DiscountPercent { get; set; }
    public string? InitialFormatted { get; set; }
    public string? FinalFormatted { get; set; }
}

[BsonIgnoreExtraElements]
public class Platforms
{
    // Registry IDs extend the same boolean map as the Steam wire fields.
    [BsonExtraElements, JsonExtensionData]
    public Dictionary<string, object>? Extra { get; set; }

    public bool Windows { get; set; }
    public bool Mac { get; set; }
    public bool Linux { get; set; }
}

[BsonIgnoreExtraElements]
public class ReleaseDate
{
    public bool ComingSoon { get; set; }
    public string? Date { get; set; }
}

[BsonIgnoreExtraElements]
public class Recommendations
{
    public int Total { get; set; }
}

[BsonIgnoreExtraElements]
public class PackageGroup
{
    public string? Name { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? SelectionText { get; set; }
    public string? SaveText { get; set; }
    public string? DisplayType { get; set; }
    public bool IsRecurringSubscription { get; set; }
    public List<Subscription>? Subs { get; set; }
}

[BsonIgnoreExtraElements]
public class Subscription
{
    public int PackageId { get; set; }
    public string? PercentSavingsText { get; set; }
    public int PercentSavings { get; set; }
    public string? OptionText { get; set; }
    public string? OptionDescription { get; set; }
    public string? CanGetFreeLicense { get; set; }
    public bool IsFreeLicense { get; set; }
    public int PriceInCentsWithDiscount { get; set; }
}

[BsonIgnoreExtraElements]
public class Metacritic
{
    public int Score { get; set; }
    public string? Url { get; set; }
}

[BsonIgnoreExtraElements]
public class Category
{
    [BsonElement("categoryId")]
    public string? CategoryId { get; set; }

    public string? Description { get; set; }
}

[BsonIgnoreExtraElements]
public class Genre
{
    [BsonElement("genreId")]
    public string? GenreId { get; set; }

    public string? Description { get; set; }
}

[BsonIgnoreExtraElements]
public class Screenshot
{
    [BsonElement("screenshotId")]
    public string? ScreenshotId { get; set; }

    [BsonElement("path_thumbnail")]
    [JsonPropertyName("path_thumbnail")]
    public string? PathThumbnail { get; set; }

    [BsonElement("path_full")]
    [JsonPropertyName("path_full")]
    public string? PathFull { get; set; }
}

[BsonIgnoreExtraElements]
public class Movie
{
    [BsonElement("movieId")]
    public string? MovieId { get; set; }

    public string? Name { get; set; }
    public string? Thumbnail { get; set; }
    public VideoFormats? Webm { get; set; }
    public VideoFormats? Mp4 { get; set; }
    public bool? Highlight { get; set; }
}

[BsonIgnoreExtraElements]
public class VideoFormats
{
    public string? Res480 { get; set; }
    public string? Max { get; set; }
}

[BsonIgnoreExtraElements]
public class Achievements
{
    public int Total { get; set; }
    public List<HighlightedAchievements>? Highlighted { get; set; }
}

[BsonIgnoreExtraElements]
public class HighlightedAchievements
{
    public string? Name { get; set; }
    public string? Path { get; set; }
    public string? Description { get; set; }
    public string? Icon { get; set; }
    public string? IconGray { get; set; }
}

[BsonIgnoreExtraElements]
public class SupportInfo
{
    public string? Url { get; set; }
    public string? Email { get; set; }
}

[BsonIgnoreExtraElements]
public class ContentDescriptors
{
    public List<string>? Ids { get; set; }
    public string? Notes { get; set; }
}

[BsonIgnoreExtraElements]
public class Ratings
{
    public RatingDetails? Esrb { get; set; }
    public RatingDetails? Usk { get; set; }
    public RatingDetails? Oflc { get; set; }

    // Lowercase "o" on purpose: both wire contracts say "nzoflc".
    public RatingDetails? Nzoflc { get; set; }

    public RatingDetails? Cero { get; set; }
    public RatingDetails? Fpb { get; set; }
    public RatingDetails? Csrr { get; set; }
    public RatingDetails? Crl { get; set; }
    public RatingDetails? Mda { get; set; }
    public RatingDetails? Dejus { get; set; }
    public RatingDetails? Pegi { get; set; }
    public RatingDetails? Kgrb { get; set; }
    public SteamGermanyRatingDetails? SteamGermany { get; set; }
}

[BsonIgnoreExtraElements]
public class RatingDetails
{
    public string? Rating { get; set; }
    public string? UseAgeGate { get; set; }
    public string? RequiredAge { get; set; }
    public string? Descriptors { get; set; }
    public string? InteractiveElements { get; set; }
}

[BsonIgnoreExtraElements]
public class SteamGermanyRatingDetails
{
    public string? RatingGenerated { get; set; }
    public string? Rating { get; set; }
    public string? RequiredAge { get; set; }
    public string? Banned { get; set; }
    public string? UseAgeGate { get; set; }
    public string? Descriptors { get; set; }
}

/// <summary>
/// Per-owner playtime. Field names are snake_case in both Mongo and JSON because that is
/// what is already stored and what clients already read.
/// </summary>
[BsonIgnoreExtraElements]
public record UserPlaytimeData
{
    [BsonElement("isPlaynite")]
    [BsonIgnoreIfNull]
    [JsonIgnore]
    public bool? IsPlaynite { get; set; }

    [BsonElement("playtime_forever")]
    [JsonPropertyName("playtime_forever")]
    public int PlaytimeForever { get; set; }

    [BsonElement("playtime_windows_forever")]
    [JsonPropertyName("playtime_windows_forever")]
    public int PlaytimeWindowsForever { get; set; }

    [BsonElement("playtime_mac_forever")]
    [JsonPropertyName("playtime_mac_forever")]
    public int PlaytimeMacForever { get; set; }

    [BsonElement("playtime_linux_forever")]
    [JsonPropertyName("playtime_linux_forever")]
    public int PlaytimeLinuxForever { get; set; }

    [BsonElement("playtime_deck_forever")]
    [JsonPropertyName("playtime_deck_forever")]
    public int PlaytimeDeckForever { get; set; }

    /// <summary>Unix seconds. 64-bit to survive 2038.</summary>
    [BsonElement("rtime_last_played")]
    [JsonPropertyName("rtime_last_played")]
    public long RtimeLastPlayed { get; set; }

    [BsonElement("playtime_disconnected")]
    [JsonPropertyName("playtime_disconnected")]
    public int PlaytimeDisconnected { get; set; }
}


public sealed record ImageCredit(string Source, string? ImageId, int Width, int Height)
{
    /// <summary>The IGDB game that supplied this image. A later relink can leave the image in place.</summary>
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IgdbId { get; init; }

    /// <summary>Older SteamGridDB selections are grids. Heroes use a separate ID space.</summary>
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SteamGridType { get; init; }

    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Author { get; init; }
}
