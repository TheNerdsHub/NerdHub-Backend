using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Services;

public sealed partial class IgdbClient
{
    private const string ExternalGamesUrl = "https://api.igdb.com/v4/external_games";

    private sealed record SteamReference(long Id, string? Uid, long? Game,
        [property: JsonPropertyName("external_game_source")] IgdbName? Source);

    // A Steam product can have several regional records or point at competing
    // IGDB editions. Only a complete set of unique game IDs can establish a match.
    internal async Task<Dictionary<int, long[]>> SteamGameIds(IEnumerable<int> appIds, CancellationToken token)
    {
        const int pageSize = 500, maxPages = 10;
        token.ThrowIfCancellationRequested();
        var games = new Dictionary<int, HashSet<long>>();
        foreach (var batch in appIds.Where(id => id > 0).Distinct().Chunk(100))
        {
            // The UID is a string, and the same digits on a different store
            // identify an unrelated product. Check both again on the response.
            var requested = batch.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture));
            var products = string.Join(" | ", requested.Keys.Select(uid => $"uid = \"{uid}\""));
            long lastId = 0;
            for (var offset = 0; ; offset += pageSize)
            {
                var query = FormattableString.Invariant(
                    $"fields id,uid,game,external_game_source.name; where external_game_source.name ~ \"Steam\" & ({products}); sort id asc; limit {pageSize}; offset {offset};");
                var page = await Query<SteamReference>(ExternalGamesUrl, query, token);
                if (page.Length > pageSize) throw Incomplete();
                foreach (var row in page)
                {
                    // An overlapping or repeated page could conceal another edition.
                    if (row == null || (offset > 0 || page.Length == pageSize) && row.Id <= lastId) throw Incomplete();
                    lastId = row.Id;
                    if (row.Uid == null || !requested.TryGetValue(row.Uid, out var appId) ||
                        !string.Equals(row.Source?.Name, "Steam", StringComparison.OrdinalIgnoreCase)) continue;
                    if (row.Game is not > 0) throw Incomplete();
                    if (!games.TryGetValue(appId, out var matches)) games[appId] = matches = [];
                    matches.Add(row.Game.Value);
                }
                if (page.Length < pageSize) break;
                if (offset + pageSize >= pageSize * maxPages) throw Incomplete();
            }
        }
        return games.ToDictionary(pair => pair.Key, pair => pair.Value.Order().ToArray());

        static IgdbUnavailableException Incomplete() =>
            new("IGDB returned an incomplete Steam match list. Try again shortly.", new JsonException());
    }
}
