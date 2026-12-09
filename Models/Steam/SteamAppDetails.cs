using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

/// <summary>
/// Wire format of https://store.steampowered.com/api/appdetails. Deserialize-only:
/// nothing here is persisted or served. Map to <see cref="GameDetails"/> first.
/// </summary>
public sealed class SteamAppDetailsEnvelope
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("data")] public SteamAppDetails? Data { get; set; }
}

public sealed class SteamAppDetails
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("steam_appid")] public int? SteamAppId { get; set; }

    [JsonPropertyName("required_age")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? RequiredAge { get; set; }

    [JsonPropertyName("is_free")] public bool? IsFree { get; set; }
    [JsonPropertyName("controller_support")] public string? ControllerSupport { get; set; }
    [JsonPropertyName("dlc")] public List<int>? Dlc { get; set; }
    [JsonPropertyName("detailed_description")] public string? DetailedDescription { get; set; }
    [JsonPropertyName("about_the_game")] public string? AboutTheGame { get; set; }
    [JsonPropertyName("short_description")] public string? ShortDescription { get; set; }
    [JsonPropertyName("fullgame")] public SteamFullGame? FullGame { get; set; }
    [JsonPropertyName("supported_languages")] public string? SupportedLanguages { get; set; }
    [JsonPropertyName("header_image")] public string? HeaderImage { get; set; }
    [JsonPropertyName("capsule_image")] public string? CapsuleImage { get; set; }
    [JsonPropertyName("capsule_imagev5")] public string? CapsuleImageV5 { get; set; }
    [JsonPropertyName("website")] public string? Website { get; set; }

    [JsonPropertyName("pc_requirements")]
    [JsonConverter(typeof(SteamRequirementsConverter))]
    public SteamRequirements? PcRequirements { get; set; }

    [JsonPropertyName("mac_requirements")]
    [JsonConverter(typeof(SteamRequirementsConverter))]
    public SteamRequirements? MacRequirements { get; set; }

    [JsonPropertyName("linux_requirements")]
    [JsonConverter(typeof(SteamRequirementsConverter))]
    public SteamRequirements? LinuxRequirements { get; set; }

    [JsonPropertyName("legal_notice")] public string? LegalNotice { get; set; }
    [JsonPropertyName("ext_user_account_notice")] public string? ExtUserAccountNotice { get; set; }
    [JsonPropertyName("developers")] public List<string>? Developers { get; set; }
    [JsonPropertyName("publishers")] public List<string>? Publishers { get; set; }
    [JsonPropertyName("demos")] public List<SteamDemo>? Demos { get; set; }
    [JsonPropertyName("price_overview")] public SteamPriceOverview? PriceOverview { get; set; }
    [JsonPropertyName("packages")] public List<int>? Packages { get; set; }
    [JsonPropertyName("package_groups")] public List<SteamPackageGroup>? PackageGroups { get; set; }
    [JsonPropertyName("platforms")] public SteamPlatforms? Platforms { get; set; }
    [JsonPropertyName("metacritic")] public SteamMetacritic? Metacritic { get; set; }
    [JsonPropertyName("categories")] public List<SteamCategory>? Categories { get; set; }
    [JsonPropertyName("genres")] public List<SteamGenre>? Genres { get; set; }
    [JsonPropertyName("screenshots")] public List<SteamScreenshot>? Screenshots { get; set; }
    [JsonPropertyName("movies")] public List<SteamMovie>? Movies { get; set; }
    [JsonPropertyName("recommendations")] public SteamRecommendations? Recommendations { get; set; }
    [JsonPropertyName("achievements")] public SteamAchievements? Achievements { get; set; }
    [JsonPropertyName("release_date")] public SteamReleaseDate? ReleaseDate { get; set; }
    [JsonPropertyName("support_info")] public SteamSupportInfo? SupportInfo { get; set; }
    [JsonPropertyName("background")] public string? Background { get; set; }
    [JsonPropertyName("background_raw")] public string? BackgroundRaw { get; set; }
    [JsonPropertyName("content_descriptors")] public SteamContentDescriptors? ContentDescriptors { get; set; }
    [JsonPropertyName("ratings")] public SteamRatings? Ratings { get; set; }
}

public sealed class SteamFullGame
{
    [JsonPropertyName("appid")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? AppId { get; set; }

    [JsonPropertyName("name")] public string? Name { get; set; }
}

public sealed class SteamDemo
{
    [JsonPropertyName("appid")] public int AppId { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
}

public sealed class SteamRequirements
{
    [JsonPropertyName("minimum")] public string? Minimum { get; set; }
    [JsonPropertyName("recommended")] public string? Recommended { get; set; }
}

public sealed class SteamPriceOverview
{
    [JsonPropertyName("currency")] public string? Currency { get; set; }

    /// <summary>Price in the currency's minor unit (cents), as Steam reports it.</summary>
    [JsonPropertyName("initial")] public long Initial { get; set; }

    /// <summary>Price in the currency's minor unit (cents), as Steam reports it.</summary>
    [JsonPropertyName("final")] public long Final { get; set; }

    [JsonPropertyName("discount_percent")] public int DiscountPercent { get; set; }
    [JsonPropertyName("initial_formatted")] public string? InitialFormatted { get; set; }
    [JsonPropertyName("final_formatted")] public string? FinalFormatted { get; set; }
}

public sealed class SteamPlatforms
{
    [JsonPropertyName("windows")] public bool Windows { get; set; }
    [JsonPropertyName("mac")] public bool Mac { get; set; }
    [JsonPropertyName("linux")] public bool Linux { get; set; }
}

public sealed class SteamMetacritic
{
    [JsonPropertyName("score")] public int Score { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
}

public sealed class SteamCategory
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    [JsonPropertyName("description")] public string? Description { get; set; }
}

public sealed class SteamGenre
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    [JsonPropertyName("description")] public string? Description { get; set; }
}

public sealed class SteamScreenshot
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    [JsonPropertyName("path_thumbnail")] public string? PathThumbnail { get; set; }
    [JsonPropertyName("path_full")] public string? PathFull { get; set; }
}

public sealed class SteamMovie
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("thumbnail")] public string? Thumbnail { get; set; }
    [JsonPropertyName("webm")] public SteamVideoFormats? Webm { get; set; }
    [JsonPropertyName("mp4")] public SteamVideoFormats? Mp4 { get; set; }
    [JsonPropertyName("highlight")] public bool? Highlight { get; set; }
}

public sealed class SteamVideoFormats
{
    [JsonPropertyName("480")] public string? Res480 { get; set; }
    [JsonPropertyName("max")] public string? Max { get; set; }
}

public sealed class SteamRecommendations
{
    [JsonPropertyName("total")] public int Total { get; set; }
}

public sealed class SteamAchievements
{
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("highlighted")] public List<SteamHighlightedAchievement>? Highlighted { get; set; }
}

public sealed class SteamHighlightedAchievement
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("icon")] public string? Icon { get; set; }
    [JsonPropertyName("icongray")] public string? IconGray { get; set; }
}

public sealed class SteamReleaseDate
{
    [JsonPropertyName("coming_soon")] public bool ComingSoon { get; set; }
    [JsonPropertyName("date")] public string? Date { get; set; }
}

public sealed class SteamSupportInfo
{
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
}

public sealed class SteamContentDescriptors
{
    [JsonPropertyName("ids")]
    [JsonConverter(typeof(FlexibleStringListConverter))]
    public List<string>? Ids { get; set; }

    [JsonPropertyName("notes")] public string? Notes { get; set; }
}

public sealed class SteamPackageGroup
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("selection_text")] public string? SelectionText { get; set; }
    [JsonPropertyName("save_text")] public string? SaveText { get; set; }
    [JsonPropertyName("display_type")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? DisplayType { get; set; }

    [JsonPropertyName("is_recurring_subscription")]
    [JsonConverter(typeof(FlexibleBooleanConverter))]
    public bool IsRecurringSubscription { get; set; }

    [JsonPropertyName("subs")] public List<SteamSubscription>? Subs { get; set; }
}

public sealed class SteamSubscription
{
    [JsonPropertyName("packageid")] public int PackageId { get; set; }
    [JsonPropertyName("percent_savings_text")] public string? PercentSavingsText { get; set; }
    [JsonPropertyName("percent_savings")] public int PercentSavings { get; set; }
    [JsonPropertyName("option_text")] public string? OptionText { get; set; }
    [JsonPropertyName("option_description")] public string? OptionDescription { get; set; }
    [JsonPropertyName("can_get_free_license")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? CanGetFreeLicense { get; set; }

    [JsonPropertyName("is_free_license")]
    [JsonConverter(typeof(FlexibleBooleanConverter))]
    public bool IsFreeLicense { get; set; }
    [JsonPropertyName("price_in_cents_with_discount")] public int PriceInCentsWithDiscount { get; set; }
}

public sealed class SteamRatings
{
    [JsonPropertyName("esrb")] public SteamRatingDetails? Esrb { get; set; }
    [JsonPropertyName("usk")] public SteamRatingDetails? Usk { get; set; }
    [JsonPropertyName("oflc")] public SteamRatingDetails? Oflc { get; set; }
    [JsonPropertyName("nzoflc")] public SteamRatingDetails? NzOflc { get; set; }
    [JsonPropertyName("cero")] public SteamRatingDetails? Cero { get; set; }
    [JsonPropertyName("fpb")] public SteamRatingDetails? Fpb { get; set; }
    [JsonPropertyName("csrr")] public SteamRatingDetails? Csrr { get; set; }
    [JsonPropertyName("crl")] public SteamRatingDetails? Crl { get; set; }
    [JsonPropertyName("mda")] public SteamRatingDetails? Mda { get; set; }
    [JsonPropertyName("dejus")] public SteamRatingDetails? Dejus { get; set; }
    [JsonPropertyName("pegi")] public SteamRatingDetails? Pegi { get; set; }
    [JsonPropertyName("kgrb")] public SteamRatingDetails? Kgrb { get; set; }
    [JsonPropertyName("steam_germany")] public SteamGermanyRatingDetails? SteamGermany { get; set; }
}

public sealed class SteamRatingDetails
{
    [JsonPropertyName("rating")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Rating { get; set; }

    [JsonPropertyName("use_age_gate")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? UseAgeGate { get; set; }

    [JsonPropertyName("required_age")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? RequiredAge { get; set; }

    [JsonPropertyName("descriptors")] public string? Descriptors { get; set; }

    [JsonPropertyName("interactive_elements")] public string? InteractiveElements { get; set; }
}

public sealed class SteamGermanyRatingDetails
{
    [JsonPropertyName("rating_generated")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? RatingGenerated { get; set; }

    [JsonPropertyName("rating")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Rating { get; set; }

    [JsonPropertyName("required_age")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? RequiredAge { get; set; }

    [JsonPropertyName("banned")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Banned { get; set; }

    [JsonPropertyName("use_age_gate")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? UseAgeGate { get; set; }

    [JsonPropertyName("descriptors")] public string? Descriptors { get; set; }
}
