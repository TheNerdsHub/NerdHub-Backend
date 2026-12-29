using NerdHub.Models;

namespace NerdHub.Services;

internal sealed record StoreCandidate(string StoreId, string Name, string Url, long IgdbId, string Title,
    string Reason, string[] Platforms, string? ReleaseDate);
internal sealed record StoreSearch(string StoreId, string Name, string Url);
internal sealed record StoreReview(string Title, StoreCandidate[] Candidates, StoreSearch[] Searches);

public sealed partial class IgdbClient
{
    private const string SuggestionFields =
        "id,name,game_type.type,parent_game,version_parent,platforms.name,first_release_date," + StoreFields;

    // Only a user opening the review requests other games. None of their identifiers enter the
    // linked edition, the automated discovery feed or the provider's price lookups.
    internal async Task<StoreReview?> SuggestStores(GameDetails edition, string? title, PlatformMap map, CancellationToken token)
    {
        if (edition.IgdbId is not > 0) return null;
        var source = await Find(edition.IgdbId.Value, SuggestionFields + ",ports", token);
        if (source == null) return null;
        var term = SearchText(string.IsNullOrWhiteSpace(title) ? source.Name ?? "" : title);
        if (term.Length > 200) term = term[..200];
        var matches = Eligible(source) ? await RelatedGames(source, term, token) : [];
        return ReviewStores(edition, map, source, term, matches);
    }

    private async Task<IgdbGame[]> RelatedGames(IgdbGame source, string term, CancellationToken token)
    {
        // IGDB identifies ports by ID, and each edition points back to a version parent.
        // Ask for each group independently so a popular title cannot crowd out a real port.
        var family = source.VersionParent is > 0 ? source.VersionParent.Value : source.Id;
        var ids = (source.Ports ?? []).Append(family).Append(IsPort(source) ? source.ParentId ?? 0 : 0)
            .Where(id => id > 0 && id != source.Id).Distinct().Take(20).ToArray();
        var queries = new List<string>();
        void Add(string name, string condition) =>
            queries.Add($"query games \"{name}\" {{ fields {SuggestionFields}; {condition}; limit 20; }};");
        if (ids.Length > 0) Add("linked", $"where id = ({string.Join(',', ids)})");
        Add("editions", $"where version_parent = {family}");
        if (term.Length > 0) Add("title", $"search \"{term}\"; where game_type = ({MainGame},11)");
        var groups = await Query<IgdbSearchGroup>(MultiQueryUrl, string.Join('\n', queries), token);
        return groups.SelectMany(group => group.Result ?? []).Where(game => game.Id > 0 && game.Id != source.Id)
            .DistinctBy(game => game.Id).ToArray();
    }

    private static bool IsPort(IgdbGame game) => PlatformMap.Key(game.GameType?.Type) == "port";
    private static bool Eligible(IgdbGame game) =>
        PlatformMap.Key(game.GameType?.Type) is "maingame" or "edition" or "port";

    private static string? Reason(IgdbGame source, IgdbGame game, string title)
    {
        if (!Eligible(game) || game.Id == source.Id || string.IsNullOrWhiteSpace(game.Name)) return null;
        if (source.Ports?.Contains(game.Id) == true || IsPort(game) && game.ParentId == source.Id ||
            IsPort(source) && source.ParentId == game.Id) return "Related port";
        if (game.VersionParent == source.Id || source.VersionParent is > 0 &&
            (game.Id == source.VersionParent || game.VersionParent == source.VersionParent)) return "Related edition";
        // A search engine's relevance ranking alone is not evidence for a sequel or a spinoff.
        return title.Length > 0 && string.Equals(game.Name.Trim(), title, StringComparison.OrdinalIgnoreCase)
            ? "Title match only" : null;
    }

    internal static HashSet<string> CoveredStores(GameDetails edition, PlatformMap map, Storefront[]? preview = null)
    {
        var skip = new HashSet<string>(edition.ExcludedStoreIds ?? [], StringComparer.Ordinal);
        if (edition.Appid is > 0) skip.Add("steam");
        foreach (var link in Storefront.ForEdition(edition, map, preview) ?? [])
            if (link.StoreId != null && Storefront.ValidLink(link.Url) != null) skip.Add(link.StoreId);
        return skip;
    }

    internal static StoreReview ReviewStores(GameDetails edition, PlatformMap map, IgdbGame source, string title,
        IgdbGame[] matches)
    {
        var skip = CoveredStores(edition, map);
        var candidates = new List<StoreCandidate>();
        void Add(IgdbGame game, string reason, IEnumerable<Storefront> listings)
        {
            foreach (var link in listings)
            {
                // Discover has already checked the product URL against the current store registry.
                if (link.StoreId is not { } id || link.Url is not { } url || skip.Contains(id) ||
                    map.ById(id) is not { Store: true, Hidden: false, Retired: false }) continue;
                var systems = link.ProviderPlatform is { Length: > 0 } platform ? [platform] : game.PlatformNames();
                candidates.Add(new(id, link.Name, url, game.Id, game.Name, reason, systems, game.ReleaseDate));
            }
        }

        // An exact match may supply conflicting products for a store. Let a human choose one.
        Add(source, "Multiple products", source.Discover(map).Ambiguous);
        foreach (var (game, reason) in matches.Select(game => (game, reason: Reason(source, game, title)))
            .Where(pair => pair.reason != null)
            .OrderBy(pair => pair.reason switch { "Related port" => 0, "Related edition" => 1, _ => 2 }))
        {
            var discovery = game.Discover(map);
            Add(game, reason!, discovery.Listings.Concat(discovery.Ambiguous));
        }

        var links = candidates.DistinctBy(item => (item.StoreId, item.Url)).Take(40).ToArray();
        var searches = new List<StoreSearch>();
        if (title.Length > 0)
        {
            var query = Uri.EscapeDataString(title);
            foreach (var entry in map.Entries.Where(entry => entry.Store && !entry.Retired && !entry.Hidden && !skip.Contains(entry.Id)))
            {
                var url = SearchUrl(entry.Id, query);
                if (url != null && map.ByHost(new Uri(url).Host)?.Id == entry.Id)
                    searches.Add(new(entry.Id, entry.StoreLabel ?? entry.Name, url));
            }
        }
        return new(title, links, searches.ToArray());
    }

    // These open in a browser only on request. A search URL cannot be added as a suggested product.
    private static string? SearchUrl(string id, string term) => id switch
    {
        "steam" => $"https://store.steampowered.com/search/?term={term}",
        "epic" => $"https://store.epicgames.com/en-US/browse?q={term}",
        "gog" => $"https://www.gog.com/en/games?query={term}",
        "itch" => $"https://itch.io/search?q={term}",
        "microsoft" => $"https://apps.microsoft.com/search?query={term}",
        "xbox" => $"https://www.xbox.com/en-US/search?q={term}",
        "playstation" => $"https://store.playstation.com/en-us/search/{term}",
        "nintendo" => $"https://www.nintendo.com/us/search/#q={term}",
        "googleplay" => $"https://play.google.com/store/search?c=apps&q={term}",
        "appstore" => $"https://apps.apple.com/us/search?term={term}",
        _ => null
    };
}
