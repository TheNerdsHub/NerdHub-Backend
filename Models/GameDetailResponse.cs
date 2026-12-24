using System.Text.Json.Serialization;

namespace NerdHub.Models;

/// <summary>Public, read-only view of the resolved title. Adding a persistence
/// property to an edition never adds it to the public detail response.</summary>
public sealed class GameDetailResponse(GameDetails game)
{
    private GameDetails Selected => game.MatchedEdition ?? game;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameEdition[]? Editions => game.Editions;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MatchedAppId => game.MatchedAppId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? BestOffer => game.BestOffer;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameOffer? SteamOffer => game.SteamOffer;
    public long EditRevision => game.EditRevision;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? EditableManualOwners => game.EditableManualOwners;
    public string Id => game.Id.ToString();
    public int? Appid => game.Appid;
    public string? Type => game.Type;
    public string? Name => game.Name;
    public string? RequiredAge => game.RequiredAge;
    public bool? IsFree => Selected.IsFree;
    public string? ControllerSupport => game.ControllerSupport;
    public List<int>? Dlc => game.Dlc;
    public string? DetailedDescription => game.DetailedDescription;
    public string? AboutTheGame => game.AboutTheGame;
    [JsonConverter(typeof(GameSummaryConverter))]
    public string? ShortDescription => game.ShortDescription;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlatformName => game.PlatformName;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LibrarySource => game.LibrarySource;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IgdbId => game.IgdbId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItadId => Selected.ItadId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Storefront[]? Storefronts => Selected.Storefronts;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsPrices? UsPrices => Selected.UsPrices;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes => game.Notes;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ManualGameOwner>? ManualOwners => game.ManualOwners;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OwnerLink>? OwnerLinks => game.OwnerLinks;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? OwnerPlatforms => game.OwnerPlatforms;
    public FullGame? FullGame => game.FullGame;
    public string? SupportedLanguages => game.SupportedLanguages;
    public string? HeaderImage => game.HeaderImage;
    public string? CapsuleImage => game.CapsuleImage;
    public string? CapsuleImagev5 => game.CapsuleImagev5;
    public string? Website => game.Website;
    public Requirements? PcRequirements => game.PcRequirements;
    public Requirements? MacRequirements => game.MacRequirements;
    public Requirements? LinuxRequirements => game.LinuxRequirements;
    public string? LegalNotice => game.LegalNotice;
    public string? ExtUserAccountNotice => game.ExtUserAccountNotice;
    public List<string>? Developers => game.Developers;
    public List<string>? Publishers => game.Publishers;
    public List<Demo>? Demos => game.Demos;
    public PriceOverview? PriceOverview => Selected.PriceOverview;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PriceObservation? PriceObservation => Selected.PriceObservation;
    public List<int>? Packages => game.Packages;
    public List<PackageGroup>? PackageGroups => game.PackageGroups;
    public Platforms? Platforms => game.Platforms;
    public Metacritic? Metacritic => game.Metacritic;
    public List<Category>? Categories => game.Categories;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyPlay? PartyPlay => game.PartyPlay?.Normalized();
    public List<Genre>? Genres => game.Genres;
    public List<Screenshot>? Screenshots => game.Screenshots;
    public List<Movie>? Movies => game.Movies;
    public Recommendations? Recommendations => game.Recommendations;
    public Achievements? Achievements => game.Achievements;
    public ReleaseDate? ReleaseDate => game.ReleaseDate;
    public SupportInfo? SupportInfo => game.SupportInfo;
    public string? Background => game.Background;
    public string? BackgroundRaw => game.BackgroundRaw;
    public ContentDescriptors? ContentDescriptors => game.ContentDescriptors;
    public Ratings? Ratings => game.Ratings;
    public string LastModifiedTime => game.LastModifiedTime;
    public OwnedBy? OwnedBy => game.OwnedBy;
    public Dictionary<string, UserPlaytimeData>? PlaytimeByUser => game.PlaytimeByUser;
    public int TotalPlaytimeMinutes => game.TotalPlaytimeMinutes;
    public string TotalPlaytimeFormatted => game.TotalPlaytimeFormatted;
    public DateTime? LastPlayedDate => game.LastPlayedDate;
    public string? LastPlayedDateFormatted => game.LastPlayedDateFormatted;
}
