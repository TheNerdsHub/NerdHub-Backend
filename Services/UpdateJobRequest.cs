using NerdHub.Models;

namespace NerdHub.Services;

internal static class UpdateJobRequest
{
    public static UpdateRequest Normalize(UpdateRequest request)
    {
        var apps = request.AppIds.Distinct().Order().ToArray();
        if (apps.Any(id => id <= 0)) throw new ArgumentException("App IDs must be positive.");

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
            case "wishlists":
            case "itad-backfill":
            case "steam-match-review":
                return new UpdateRequest { Kind = request.Kind };
            default:
                throw new ArgumentException("Choose a libraries, prices, metadata, wishlists, itad-backfill, or steam-match-review update.");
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
            "wishlists" => UpdateJobKind.Wishlists,
            "itad-backfill" => UpdateJobKind.ItadBackfill,
            "steam-match-review" => UpdateJobKind.SteamMatchReview,
            _ => throw new InvalidOperationException("Unknown update job type.")
        },
        SteamIds = request.Kind == "libraries" ? string.Join(",", request.SteamIds) : null,
        OverrideExisting = request.OverrideExisting,
        AppIds = request.AppIds.Length > 0 ? request.AppIds.ToList() : null,
        BatchSize = request.Kind == "prices" ? request.BatchSize : 0
    };
}
