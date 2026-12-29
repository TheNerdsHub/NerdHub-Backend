using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

// Discovery is scoped to one IGDB game. Candidates for other editions are
// reviewed separately and their identifiers never enter a price lookup.
internal sealed partial record IgdbDiscovery(Storefront[] Listings, Storefront[] Ambiguous)
{
    // Shared by full IGDB metadata and supplemental matches on Steam games.
    // Evaluate the override on the stored document so a late response can
    // only refresh the provider default under a manual correction.
    internal static BsonDocument Fields(IgdbGame match, DateTimeOffset now, PlatformMap map)
    {
        var fields = new BsonDocument
        {
            { "igdbId", match.Id },
            { "igdbType", match.GameType?.Type is { Length: > 0 } type ? LibraryGame.Literal(type) : "$$REMOVE" },
            { "igdbParentId", match.ParentId is long parent ? new BsonInt64(parent) : "$$REMOVE" },
            { "igdbPlatforms", LibraryGame.Literal(new BsonArray(match.PlatformNames())) },
            { "storefrontsCheckedAt", now.UtcDateTime }
        };
        GameFieldSync.Provider(fields, "storefronts", LibraryGame.Literal(new BsonArray(
            match.Listings(map).Select(store => store.ToBsonDocument()))), "IGDB");
        return fields;
    }

    internal static IgdbDiscovery For(IgdbGame game, PlatformMap map)
    {
        var accepted = new List<Storefront>();
        var ambiguous = new List<Storefront>();
        var products = new List<Storefront>();
        var productLinks = new HashSet<(string, string)>();
        foreach (var item in game.ExternalGames ?? [])
        {
            if (item == null) continue;
            var exact = (item.Game == null || item.Game == game.Id) &&
                (item.Countries is not { Length: > 0 } || item.Countries.Contains(840));
            if (!exact && game.Websites is not { Length: > 0 }) continue;
            foreach (var row in Candidates(map, item.Source?.Name, item.Platform?.Name, item.Uid, item.Url))
            {
                if (exact) products.Add(row);
                if (row.Url != null) productLinks.Add(DestinationKey(row.Url));
            }
        }

        // A website lacks the product's region and platform. It cannot
        // override an explicit match, rejected product or unresolved conflict,
        // even if its unscoped seller differs (e.g. Xbox on a Windows PC).
        var websites = (game.Websites ?? []).SelectMany(item => Candidates(map, null, null, null, item?.Url))
            .Where(row => productLinks.Count == 0 || !productLinks.Contains(DestinationKey(row.Url!)));
        var groups = products.Concat(websites).OrderBy(row => row.Priority).GroupBy(row => row.StoreId);
        foreach (var group in groups)
        {
            // Keep a provider's product ID even if only the website supplies
            // a destination. Never manufacture a price lookup ID from a URL.
            var ids = group.Key is "microsoft" or "xbox" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var identified = group.Where(row => row.ProductId != null)
                .OrderByDescending(row => row.Url != null).DistinctBy(row => row.ProductId, ids).ToArray();
            var urls = group.Where(row => row.Url != null)
                .DistinctBy(row => DestinationKey(row.Url!)).ToArray();
            if (identified.Length > 1 || urls.Length > 1)
            {
                ambiguous.AddRange(identified.Concat(urls).Distinct());
                continue;
            }
            if (identified.Length > 0) accepted.Add(identified[0]);
            if (urls.Length > 0 && urls[0].ProductId == null && identified.FirstOrDefault()?.Url == null)
                accepted.Add(urls[0]);
        }
        return new([.. accepted], [.. ambiguous]);
    }

    private static IEnumerable<Storefront> Candidates(PlatformMap map, string? source, string? platform, string? uid, string? url)
    {
        // A known website with an unfamiliar provider is link-only. Its UID
        // can belong to a different service even if the host is recognizable.
        if (map.Resolve(source, "store", platform) == null || uid is not { Length: > 0 and <= 250 } ||
            uid.Any(char.IsControl)) uid = null;
        var row = Storefront.Create(map, source, platform, uid?.Trim(), url);
        if (row?.StoreId == null) yield break;
        var destination = ProductUrl(map, row, row.Url);
        if (destination != null) yield return row with { Url = destination };
        if (row.ProductId == null) yield break;

        // Distinct products on either side of an ID / URL mismatch are
        // review candidates, even if the provider returned a single row.
        var derived = ProductUrl(map, row, DirectLink(row.StoreId, row.ProductId));
        if (destination == null || derived != null && DestinationKey(derived) != DestinationKey(destination))
            yield return row with { Url = derived };
    }

    // Only documented or unambiguous product URL forms. Slugs, search terms,
    // package names guessed from a title, and regional IDs cannot substitute.
    private static string? DirectLink(string store, string uid) => store switch
    {
        "steam" when SteamAppId(uid) => $"https://store.steampowered.com/app/{uid}",
        "microsoft" when MicrosoftId(uid) => $"https://apps.microsoft.com/detail/{uid}",
        "xbox" when MicrosoftId(uid) => $"https://www.xbox.com/en-US/games/store/-/{uid}",
        "playstation" when UsPlayStationId().IsMatch(uid) => $"https://store.playstation.com/en-us/product/{uid}",
        "googleplay" when Package().IsMatch(uid) => $"https://play.google.com/store/apps/details?id={uid}",
        "appstore" when PositiveId(uid) => $"https://apps.apple.com/app/id{uid}",
        "meta" when PositiveId(uid) => $"https://www.meta.com/experiences/{uid}/",
        _ => null
    };

    private static bool PositiveId(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;

    private static bool SteamAppId(string value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;

    private static bool MicrosoftId(string value) => value.Length == 12 && value.All(char.IsAsciiLetterOrDigit);

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\z")]
    private static partial Regex Package();

    [GeneratedRegex(@"\AUP[0-9]{4}-[A-Z]{4}[0-9]{5}_[0-9]{2}-[A-Z0-9_]{16}\z")]
    private static partial Regex UsPlayStationId();

    private static string? ProductUrl(PlatformMap map, Storefront row, string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || Storefront.ValidLink(value) is not { } url) return null;
        var uri = new Uri(url);
        if (!uri.IsDefaultPort || map.ByHost(uri.Host) is not { Retired: false } host ||
            host.Id != row.StoreId && map.Resolve(host.Name, "store", row.ProviderPlatform)?.Id != row.StoreId)
            return null;

        // Whole domains such as microsoft.com and epicgames.com contain
        // support pages and searches as well as direct product listings.
        var path = uri.AbsolutePath.ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path.Length == 0 || path.Any(segment => segment is "search" or "browse" or "redirect")) return null;
        var product = uri.Host switch
        {
            "store.steampowered.com" => path is ["app", var id, ..] && SteamAppId(id),
            "play.google.com" => path is ["store", "apps", "details"] &&
                QueryHelpers.ParseQuery(uri.Query).TryGetValue("id", out var package) &&
                Package().IsMatch(package.ToString()),
            "apps.apple.com" or "itunes.apple.com" => path.Contains("app") && path[^1].StartsWith("id", StringComparison.Ordinal)
                && PositiveId(path[^1][2..]),
            "www.microsoft.com" or "microsoft.com" or "apps.microsoft.com" =>
                path.Any(segment => segment is "detail" or "p" or "apps" or "product") && path.Length >= 2,
            "www.xbox.com" or "xbox.com" or "marketplace.xbox.com" => path[..^1].Any(segment => segment is "games" or "product"),
            "www.meta.com" or "www.oculus.com" or "oculus.com" => path.Contains("experiences") && PositiveId(path[^1]),
            "www.ea.com" => path.Contains("games") && path[^1] == "buy",
            "www.nintendo.com" or "nintendo.com" or "ec.nintendo.com" =>
                path[..^1].Any(segment => segment is "products" or "games" or "titles"),
            "store.playstation.com" => path is [.., "concept" or "product", _],
            "www.gog.com" or "gog.com" => path is [.., "game", _],
            "store.epicgames.com" or "www.epicgames.com" or "epicgames.com" =>
                path[..^1].Any(segment => segment is "p" or "product"),
            "itch.io" or "www.itch.io" or "steampowered.com" => false,
            // A registry domain accepts subdomains. Unrelated built-in hosts
            // like help.steampowered.com are not configured product pages.
            _ when host.Id is "steam" or "epic" or "microsoft" or "xbox" or "gog" or "nintendo" or "meta" or
                "playstation" or "googleplay" or "appstore" or "ubisoft" or "ea" =>
                host.Domains.Contains(uri.Host, StringComparer.OrdinalIgnoreCase),
            _ => true // Creator-hosted itch.io pages and additional admin-configured stores.
        };
        return product ? url : null;
    }

    private static (string Provider, string Product) DestinationKey(string url)
    {
        // Compare identities across locale, slug and campaign variants.
        // Different services can use the same number for unrelated products.
        var uri = new Uri(url);
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return uri.Host switch
        {
            "store.steampowered.com" => ("steam", parts[1]),
            "play.google.com" => ("googleplay", QueryHelpers.ParseQuery(uri.Query)["id"].ToString()),
            "apps.apple.com" or "itunes.apple.com" => ("appstore", parts[^1]),
            "www.meta.com" or "www.oculus.com" or "oculus.com" => ("meta", parts[^1]),
            "store.playstation.com" => ("playstation", parts[^1]),
            "www.gog.com" or "gog.com" => ("gog", parts[^1]),
            "www.microsoft.com" or "microsoft.com" or "apps.microsoft.com" or "www.xbox.com" or "xbox.com"
                when MicrosoftId(parts[^1]) => ("microsoft", parts[^1].ToUpperInvariant()),
            "store.epicgames.com" or "www.epicgames.com" or "epicgames.com" when parts is [.., "p", _] => ("epic", parts[^1]),
            "www.nintendo.com" or "nintendo.com" when parts is [.., "products", _] => ("nintendo", parts[^1]),
            _ => ("url", url.TrimEnd('/'))
        };
    }
}
