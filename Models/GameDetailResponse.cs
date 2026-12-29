using System.Text.Json.Serialization;

namespace NerdHub.Models;

/// <summary>Public, read-only view of the resolved title. Adding a persistence
/// property to an edition never adds it to the public detail response.</summary>
public sealed class GameDetailResponse(GameDetails game, bool includeOwners = false)
{
    // Discord joins the collapsed Steam IDs to the labels supplied by the
    // lookup. Exclude unmapped IDs, manual names and activity from the bot even
    // when the merge resolver has loaded every edition's owner information.
    private OwnedBy? LinkedOwners { get; init; }
    internal static GameDetailResponse ForBot(GameDetails game, IReadOnlyCollection<string> linkedIds) => new(game)
    {
        LinkedOwners = linkedIds.Count > 0 ? new OwnedBy { SteamId = [.. linkedIds] } : null
    };

    public int OwnerCount => (game.OwnedBy?.SteamId?.Count ?? 0) + (game.ManualOwners?.Count ?? 0);
    private GameDetails Selected => game.MatchedEdition ?? game;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAvailability? Availability => Selected.Availability;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameEdition[]? Editions => game.Editions;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MatchedAppId => game.MatchedAppId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MatchedEditionId => game.MatchedEdition?.Id.ToString();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? BestOffer => game.BestOffer;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? SteamOffer => game.SteamOffer;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StoreListing[]? Listings => game.Listings;
    public long EditRevision => game.EditRevision;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? EditableManualOwners => includeOwners ? game.EditableManualOwners : null;
    public string Id => game.Id.ToString();
    public int? Appid => game.Appid;
    public string? Type => Selected.Type;
    public string? Name => game.Name;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SearchAliases => game.SearchAliases;
    public string? RequiredAge => Selected.RequiredAge;
    public bool? IsFree => Selected.IsFree;
    public string? ControllerSupport => Selected.ControllerSupport;
    public List<int>? Dlc => Selected.Dlc;
    public string? DetailedDescription => Selected.DetailedDescription;
    public string? AboutTheGame => Selected.AboutTheGame;
    [JsonConverter(typeof(GameSummaryConverter))]
    public string? ShortDescription => Selected.ShortDescription;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlatformName => Selected.PlatformName;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LibrarySource => Selected.LibrarySource;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IgdbId => Selected.IgdbId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItadId => Selected.ItadId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Storefront[]? Storefronts => Selected.Storefronts;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsPrices? UsPrices => Selected.UsPrices;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes => Selected.Notes;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? ManualOwners => includeOwners ? game.ManualOwners : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OwnerLink>? OwnerLinks => includeOwners ? game.OwnerLinks : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? OwnerPlatforms => includeOwners ? game.OwnerPlatforms : null;
    public FullGame? FullGame => Selected.FullGame;
    public string? SupportedLanguages => Selected.SupportedLanguages;
    public string? HeaderImage => Selected.HeaderImage;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageCredit? HeaderCredit => Selected.HeaderArt is { Source: "SteamGridDB" } credit ? credit : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageCredit? PortraitCredit => Selected.PortraitArt is { Source: "SteamGridDB" } credit ? credit : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortraitImage => Selected.PortraitImage;
    public string? CapsuleImage => Selected.CapsuleImage;
    public string? CapsuleImagev5 => Selected.CapsuleImagev5;
    public string? Website => Selected.Website;
    public Requirements? PcRequirements => Selected.PcRequirements;
    public Requirements? MacRequirements => Selected.MacRequirements;
    public Requirements? LinuxRequirements => Selected.LinuxRequirements;
    public string? LegalNotice => Selected.LegalNotice;
    public string? ExtUserAccountNotice => Selected.ExtUserAccountNotice;
    public List<string>? Developers => Selected.Developers;
    public List<string>? Publishers => Selected.Publishers;
    public List<Demo>? Demos => Selected.Demos;
    public PriceOverview? PriceOverview => Selected.PriceOverview;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PriceObservation? PriceObservation => Selected.PriceObservation;
    public List<int>? Packages => Selected.Packages;
    public List<PackageGroup>? PackageGroups => Selected.PackageGroups;
    public Platforms? Platforms => Selected.Platforms;
    public Metacritic? Metacritic => Selected.Metacritic;
    public List<Category>? Categories => Selected.Categories;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyPlay? PartyPlay => game.PartyPlay?.Normalized();
    public List<Genre>? Genres => Selected.Genres;
    public List<Screenshot>? Screenshots => Selected.Screenshots;
    public List<Movie>? Movies => Selected.Movies;
    public Recommendations? Recommendations => Selected.Recommendations;
    public Achievements? Achievements => Selected.Achievements;
    public ReleaseDate? ReleaseDate => Selected.ReleaseDate;
    public SupportInfo? SupportInfo => Selected.SupportInfo;
    public string? Background => Selected.Background;
    public string? BackgroundRaw => Selected.BackgroundRaw;
    public ContentDescriptors? ContentDescriptors => Selected.ContentDescriptors;
    public Ratings? Ratings => Selected.Ratings;
    public string LastModifiedTime => Selected.LastModifiedTime;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OwnedBy? OwnedBy => includeOwners ? game.OwnedBy : LinkedOwners;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, UserPlaytimeData>? PlaytimeByUser => includeOwners ? game.PlaytimeByUser : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalPlaytimeMinutes => includeOwners ? game.TotalPlaytimeMinutes : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TotalPlaytimeFormatted => includeOwners ? game.TotalPlaytimeFormatted : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastPlayedDate => includeOwners ? game.LastPlayedDate : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastPlayedDateFormatted => includeOwners ? game.LastPlayedDateFormatted : null;
}
