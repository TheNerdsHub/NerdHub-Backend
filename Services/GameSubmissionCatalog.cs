using NerdHub.Models;

namespace NerdHub.Services;

// Index only the searchable names and identities. A match on a child edition
// should take the member to its combined game, even if the title has changed.
internal sealed class GameSubmissionCatalog
{
    private sealed record Entry(string Id, string Name, string? Platform, int? AppId, long? IgdbId,
        string Label, string Term, bool IsAlias);
    private readonly List<Entry> _entries = [];

    internal GameSubmissionCatalog(IReadOnlyList<GameDetails> games, GameMergeState state)
    {
        var byId = games.ToDictionary(item => item.Id);
        foreach (var game in games)
        {
            var root = byId.GetValueOrDefault(state.Root(game.Id)) ?? game;
            var platform = Platform(game);
            void Add(string? label, bool alias)
            {
                if (alias && string.IsNullOrWhiteSpace(label)) return;
                var title = label?.Trim() ?? "";
                _entries.Add(new(root.Id.ToString(), root.Name ?? game.Name ?? "Untitled game",
                    platform, game.Appid, game.IgdbId, title, Normalize(title), alias));
            }
            Add(game.Name, false);
            foreach (var alias in game.SearchAliases ?? []) Add(alias, true);
        }
    }

    private static string Normalize(string value) =>
        PlayniteDuplicateIndex.Normalize(value) is { Length: > 0 } term ? term : value.Trim().ToUpperInvariant();

    private static string? Platform(GameDetails game) =>
        game.PlatformName ?? (game.Appid > 0 ? "Steam" : game.LibrarySource);

    private static bool SamePlatform(string system, string? candidate, PlatformMap map) =>
        system.Length > 0 && system.Equals(map.Id(candidate), StringComparison.OrdinalIgnoreCase);

    internal static bool HasDuplicate(IEnumerable<GameDetails> games, string title, string platform, PlatformMap map)
    {
        var query = Normalize(title);
        var system = map.Id(platform);
        return games.Any(game => query == Normalize(game.Name ?? "") && SamePlatform(system, Platform(game), map));
    }

    internal sealed record Suggestion(string Id, string Name, string? Platform, int? AppId, long? IgdbId,
        string Reason, string? MatchedAs, bool Duplicate);

    internal Suggestion[] Find(string? title, string? platform, int? appId, long? igdbId, PlatformMap map)
    {
        var query = Normalize(title ?? "");
        var system = map.Id(platform);
        var manual = appId == null && igdbId == null;

        // Provider IDs are unambiguous. An alias, a close spelling or a title on
        // another platform is a suggestion, never authority to modify a game.
        int Rank(Entry entry)
        {
            if (!entry.IsAlias && (appId != null && entry.AppId == appId || igdbId != null && entry.IgdbId == igdbId))
                return 0;
            if (query.Length == 0) return -1;
            if (query == entry.Term)
            {
                if (entry.IsAlias) return 3;
                return manual && SamePlatform(system, entry.Platform, map) ? 1 : 2;
            }
            if (query.Length >= 8 && PlayniteDuplicateIndex.IsCloseTitle(query, entry.Term)) return 4;
            if (query.Length >= 3 && entry.Term.Contains(query, StringComparison.Ordinal)) return 5;
            return -1;
        }

        return _entries.Select(entry => (Entry: entry, Rank: Rank(entry))).Where(hit => hit.Rank >= 0)
            .OrderBy(hit => hit.Rank).ThenBy(hit => hit.Entry.Term.Length)
            .ThenBy(hit => hit.Entry.Name, StringComparer.OrdinalIgnoreCase).ThenBy(hit => hit.Entry.Id)
            .DistinctBy(hit => hit.Entry.Id).Take(6).Select(hit =>
            {
                var entry = hit.Entry;
                var reason = hit.Rank switch
                {
                    0 => appId != null ? "Same Steam App ID" : "Same IGDB ID",
                    1 => "Same title and platform",
                    2 => "Same title",
                    3 => "Matching alias",
                    4 => "Similar spelling",
                    _ => "Related title"
                };
                return new Suggestion(entry.Id, entry.Name, entry.Platform, entry.AppId, entry.IgdbId,
                    reason, entry.Label == entry.Name ? null : entry.Label, hit.Rank <= 1);
            }).ToArray();
    }
}
