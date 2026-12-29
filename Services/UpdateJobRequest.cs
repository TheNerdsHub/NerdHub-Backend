using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

internal static class UpdateJobRequest
{
    private static readonly HashSet<string> InvalidTargets = new(StringComparer.OrdinalIgnoreCase)
        { "gameIds", "editionId", "editionIds", "appId", "steamId" };

    internal static string? IgdbRequirement(UpdateJobKind kind) => kind switch
    {
        UpdateJobKind.Availability => "Configure IGDB before refreshing platform and storefront availability.",
        UpdateJobKind.SteamIgdb => "Configure IGDB before matching Steam games.",
        _ => null
    };

    internal static string? ConfigurationError(UpdateRequest request, SteamSocialService social, IgdbClient igdb)
    {
        if (request.Kind == "wishlists" && !social.IsConfigured)
            return "Configure the Steam Web API key before syncing wishlists.";
        return igdb.Enabled ? null : IgdbRequirement(ParseKind(request.Kind));
    }

    public static UpdateRequest Normalize(UpdateRequest request)
    {
        if (request.Extensions?.Keys.Any(InvalidTargets.Contains) == true)
            throw new ArgumentException("Use gameId for an edition, appIds for Steam apps, or steamIds for accounts.");
        var apps = request.AppIds.Distinct().Order().ToArray();
        if (apps.Any(id => id <= 0)) throw new ArgumentException("App IDs must be positive.");
        if (request.Kind != "availability" && request.MissingOnly)
            throw new ArgumentException("The missing storefront filter applies only to availability updates.");
        if (request.Kind is not ("availability" or "steam-igdb") && request.GameId != null)
            throw new ArgumentException("Edition IDs apply only to availability and Steam-to-IGDB updates.");

        switch (request.Kind)
        {
            case "libraries":
                return new UpdateRequest
                {
                    Kind = request.Kind,
                    SteamIds = SteamLibrarySync.ParseSteamIds(string.Join(",", request.SteamIds))
                        .Order(StringComparer.Ordinal).ToArray(),
                    OverrideExisting = request.OverrideExisting,
                    AppIds = apps
                };
            case "prices":
                if (request.BatchSize is < 1 or > 500)
                    throw new ArgumentException("Batch size must be between 1 and 500.");
                return new UpdateRequest { Kind = request.Kind, BatchSize = request.BatchSize };
            case "metadata":
                if (apps.Length > 1)
                    throw new ArgumentException("Supply one App ID or omit it to refresh the catalog.");
                return new UpdateRequest { Kind = request.Kind, AppIds = apps };
            case "availability":
            case "steam-igdb":
                if (apps.Length > 0 || request.SteamIds.Length > 0)
                    throw new ArgumentException("Use a NerdHub game ID to refresh one edition.");
                if (request.Kind == "steam-igdb" && request.OverrideExisting)
                    throw new ArgumentException("Steam matching keeps existing IGDB links.");
                if (request.GameId == null)
                    return new UpdateRequest { Kind = request.Kind, MissingOnly = request.MissingOnly };
                if (request.MissingOnly || !ObjectId.TryParse(request.GameId, out var id))
                    throw new ArgumentException("Supply one valid NerdHub game ID without other filters.");
                return new UpdateRequest { Kind = request.Kind, GameId = id.ToString() };
            case "wishlists":
            case "itad-backfill":
            case "steam-match-review":
                return new UpdateRequest { Kind = request.Kind };
            default:
                throw new ArgumentException("Choose a libraries, prices, metadata, availability, wishlists, itad-backfill, steam-match-review, or steam-igdb update.");
        }
    }

    private static UpdateJobKind ParseKind(string kind) => kind switch
    {
        "libraries" => UpdateJobKind.Libraries,
        "prices" => UpdateJobKind.Prices,
        "metadata" => UpdateJobKind.Metadata,
        "availability" => UpdateJobKind.Availability,
        "wishlists" => UpdateJobKind.Wishlists,
        "itad-backfill" => UpdateJobKind.ItadBackfill,
        "steam-match-review" => UpdateJobKind.SteamMatchReview,
        "steam-igdb" => UpdateJobKind.SteamIgdb,
        _ => throw new InvalidOperationException("Unknown update job type.")
    };

    public static UpdateJob CreateJob(UpdateRequest request, string id) => new()
    {
        Id = id,
        Kind = ParseKind(request.Kind),
        SteamIds = request.Kind == "libraries" ? string.Join(",", request.SteamIds) : null,
        OverrideExisting = request.OverrideExisting,
        GameIds = request.GameId is { } gameId ? [gameId] : null,
        MissingOnly = request.MissingOnly,
        AppIds = request.AppIds.Length > 0 ? request.AppIds.ToList() : null,
        BatchSize = request.Kind == "prices" ? request.BatchSize : 0
    };
}
