using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

/// <summary>
/// The single point where Steam's wire format becomes our domain model. Keeping this
/// mapping explicit is what allows <see cref="GameDetails"/> to stop carrying Steam's
/// naming, Steam's scratch fields, and Steam's type inconsistencies.
/// </summary>
public static class SteamMapping
{
    // Top-level mapped names match the DTO properties ignoring case. Use the
    // declared wire names so an unknown Steam property cannot write local data.
    private static readonly Dictionary<string, string> WireFields = typeof(SteamAppDetails).GetProperties()
        .Where(property => property.Name != nameof(SteamAppDetails.SteamAppId))
        .ToDictionary(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name,
            property => property.Name, StringComparer.OrdinalIgnoreCase);

    internal static readonly IReadOnlySet<string> MetadataFields =
        WireFields.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static GameDetails ToGameDetails(this SteamAppDetails source, JsonElement? data = null) => new()
    {
        // Empty objects carry no evidence. In particular, {} must not turn
        // platform support into three false defaults or reset a release date.
        SuppliedMetadataFields = data?.EnumerateObject()
            .Where(property => property.Value.ValueKind != JsonValueKind.Object || property.Value.EnumerateObject().Any())
            .Select(property => WireFields.GetValueOrDefault(property.Name))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase),
        Appid = source.SteamAppId,
        Type = source.Type,
        Name = source.Name,
        RequiredAge = source.RequiredAge,
        IsFree = source.IsFree,
        ControllerSupport = source.ControllerSupport,
        Dlc = source.Dlc,
        DetailedDescription = source.DetailedDescription,
        AboutTheGame = source.AboutTheGame,
        ShortDescription = source.ShortDescription,
        FullGame = source.FullGame is null ? null : new FullGame
        {
            AppId = int.TryParse(source.FullGame.AppId, out var fg) ? fg : 0,
            Name = source.FullGame.Name
        },
        SupportedLanguages = source.SupportedLanguages,
        HeaderImage = source.HeaderImage,
        CapsuleImage = source.CapsuleImage,
        CapsuleImagev5 = source.CapsuleImageV5,
        Website = source.Website,
        PcRequirements = ToRequirements(source.PcRequirements),
        MacRequirements = ToRequirements(source.MacRequirements),
        LinuxRequirements = ToRequirements(source.LinuxRequirements),
        LegalNotice = source.LegalNotice,
        ExtUserAccountNotice = source.ExtUserAccountNotice,
        Developers = source.Developers,
        Publishers = source.Publishers,
        Demos = source.Demos?.Select(d => new Demo { AppId = d.AppId, Description = d.Description }).ToList(),
        PriceOverview = ToPriceOverview(source.PriceOverview),
        Packages = source.Packages,
        PackageGroups = source.PackageGroups?.Select(g => new PackageGroup
        {
            Name = g.Name,
            Title = g.Title,
            Description = g.Description,
            SelectionText = g.SelectionText,
            SaveText = g.SaveText,
            DisplayType = g.DisplayType,
            IsRecurringSubscription = g.IsRecurringSubscription,
            Subs = g.Subs?.Select(s => new Subscription
            {
                PackageId = s.PackageId,
                PercentSavingsText = s.PercentSavingsText,
                PercentSavings = s.PercentSavings,
                OptionText = s.OptionText,
                OptionDescription = s.OptionDescription,
                CanGetFreeLicense = s.CanGetFreeLicense,
                IsFreeLicense = s.IsFreeLicense,
                PriceInCentsWithDiscount = s.PriceInCentsWithDiscount
            }).ToList()
        }).ToList(),
        Platforms = source.Platforms is null ? null : new Platforms
        {
            Windows = source.Platforms.Windows,
            Mac = source.Platforms.Mac,
            Linux = source.Platforms.Linux
        },
        Metacritic = source.Metacritic is null ? null : new Metacritic
        {
            Score = source.Metacritic.Score,
            Url = source.Metacritic.Url
        },
        Categories = source.Categories?.Select(c => new Category
        {
            CategoryId = c.Id,
            Description = c.Description
        }).ToList(),
        Genres = source.Genres?.Select(g => new Genre
        {
            GenreId = g.Id,
            Description = g.Description
        }).ToList(),
        Screenshots = source.Screenshots?.Select(s => new Screenshot
        {
            ScreenshotId = s.Id,
            PathThumbnail = s.PathThumbnail,
            PathFull = s.PathFull
        }).ToList(),
        Movies = source.Movies?.Select(m => new Movie
        {
            MovieId = m.Id,
            Name = m.Name,
            Thumbnail = m.Thumbnail,
            Webm = ToVideoFormats(m.Webm),
            Mp4 = ToVideoFormats(m.Mp4),
            Highlight = m.Highlight
        }).ToList(),
        Recommendations = source.Recommendations is null ? null : new Recommendations
        {
            Total = source.Recommendations.Total
        },
        Achievements = source.Achievements is null ? null : new Achievements
        {
            Total = source.Achievements.Total,
            Highlighted = source.Achievements.Highlighted?.Select(h => new HighlightedAchievements
            {
                Name = h.Name,
                Path = h.Path,
                Description = h.Description,
                Icon = h.Icon,
                IconGray = h.IconGray
            }).ToList()
        },
        ReleaseDate = source.ReleaseDate is null ? null : new ReleaseDate
        {
            ComingSoon = source.ReleaseDate.ComingSoon,
            Date = source.ReleaseDate.Date
        },
        SupportInfo = source.SupportInfo is null ? null : new SupportInfo
        {
            Url = source.SupportInfo.Url,
            Email = source.SupportInfo.Email
        },
        Background = source.Background,
        BackgroundRaw = source.BackgroundRaw,
        ContentDescriptors = source.ContentDescriptors is null ? null : new ContentDescriptors
        {
            Ids = source.ContentDescriptors.Ids,
            Notes = source.ContentDescriptors.Notes
        },
        Ratings = ToRatings(source.Ratings)
    };

    private static Requirements? ToRequirements(SteamRequirements? source) =>
        source is null ? null : new Requirements
        {
            Minimum = source.Minimum,
            Recommended = source.Recommended
        };

    private static VideoFormats? ToVideoFormats(SteamVideoFormats? source) =>
        source is null ? null : new VideoFormats { Res480 = source.Res480, Max = source.Max };

    internal static PriceOverview? ToPriceOverview(this SteamPriceOverview? source) =>
        source is null ? null : new PriceOverview
        {
            Currency = source.Currency,
            Initial = source.Initial,
            Final = source.Final,
            DiscountPercent = source.DiscountPercent,
            InitialFormatted = source.InitialFormatted,
            FinalFormatted = source.FinalFormatted
        };

    private static Ratings? ToRatings(SteamRatings? source) =>
        source is null ? null : new Ratings
        {
            Esrb = ToRatingDetails(source.Esrb),
            Usk = ToRatingDetails(source.Usk),
            Oflc = ToRatingDetails(source.Oflc),
            Nzoflc = ToRatingDetails(source.NzOflc),
            Cero = ToRatingDetails(source.Cero),
            Fpb = ToRatingDetails(source.Fpb),
            Csrr = ToRatingDetails(source.Csrr),
            Crl = ToRatingDetails(source.Crl),
            Mda = ToRatingDetails(source.Mda),
            Dejus = ToRatingDetails(source.Dejus),
            Pegi = ToRatingDetails(source.Pegi),
            Kgrb = ToRatingDetails(source.Kgrb),
            SteamGermany = source.SteamGermany is null ? null : new NerdHub.Models.SteamGermanyRatingDetails
            {
                RatingGenerated = source.SteamGermany.RatingGenerated,
                Rating = source.SteamGermany.Rating,
                RequiredAge = source.SteamGermany.RequiredAge,
                Banned = source.SteamGermany.Banned,
                UseAgeGate = source.SteamGermany.UseAgeGate,
                Descriptors = source.SteamGermany.Descriptors
            }
        };

    private static RatingDetails? ToRatingDetails(SteamRatingDetails? source) =>
        source is null ? null : new RatingDetails
        {
            Rating = source.Rating,
            UseAgeGate = source.UseAgeGate,
            RequiredAge = source.RequiredAge,
            Descriptors = source.Descriptors,
            InteractiveElements = source.InteractiveElements
        };
}
