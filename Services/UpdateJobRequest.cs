using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

internal static class UpdateJobRequest
{
    internal const string IgdbRequired = "Configure IGDB before refreshing platform and storefront availability.";

    internal static string? ConfigurationError(UpdateRequest request, SteamSocialService social, IgdbClient igdb) =>
        request.Kind switch
        {
            "availability" when !igdb.Enabled => IgdbRequired,
            "wishlists" when !social.IsConfigured => "Configure the Steam Web API key before syncing wishlists.",
            _ => null
        };

    public static UpdateRequest Normalize(UpdateRequest request)
    {
        var apps = request.AppIds.Distinct().Order().ToArray();
        if (apps.Any(id => id <= 0)) throw new ArgumentException("App IDs must be positive.");
        if (request.Kind != "availability" && (request.GameId != null || request.MissingOnly))
            throw new ArgumentException("The game ID and missing storefront filters apply only to availability updates.");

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
                if (apps.Length > 0 || request.SteamIds.Length > 0)
                    throw new ArgumentException("Use a NerdHub game ID to refresh one edition.");
                if (request.GameId == null)
                    return new UpdateRequest { Kind = request.Kind, MissingOnly = request.MissingOnly };
                if (request.MissingOnly || !ObjectId.TryParse(request.GameId, out var id))
                    throw new ArgumentException("Supply one valid NerdHub game ID or choose missing storefronts only.");
                return new UpdateRequest { Kind = request.Kind, GameId = id.ToString() };
            case "wishlists":
            case "itad-backfill":
            case "steam-match-review":
                return new UpdateRequest { Kind = request.Kind };
            default:
                throw new ArgumentException("Choose a libraries, prices, metadata, availability, wishlists, itad-backfill, or steam-match-review update.");
        }
    }

    public static UpdateJob CreateJob(UpdateRequest request, string id) => new()
    {
        Id = id,
        Kind = request.Kind switch
        {
            "libraries" => UpdateJobKind.Libraries,
            "prices" => UpdateJobKind.Prices,
            "metadata" => UpdateJobKind.Metadata,
            "availability" => UpdateJobKind.Availability,
            "wishlists" => UpdateJobKind.Wishlists,
            "itad-backfill" => UpdateJobKind.ItadBackfill,
            "steam-match-review" => UpdateJobKind.SteamMatchReview,
            _ => throw new InvalidOperationException("Unknown update job type.")
        },
        SteamIds = request.Kind == "libraries" ? string.Join(",", request.SteamIds) : null,
        OverrideExisting = request.OverrideExisting,
        GameIds = request.GameId is { } gameId ? [gameId] : null,
        MissingOnly = request.MissingOnly,
        AppIds = request.AppIds.Length > 0 ? request.AppIds.ToList() : null,
        BatchSize = request.Kind == "prices" ? request.BatchSize : 0
    };
}
