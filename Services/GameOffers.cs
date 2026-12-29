using NerdHub.Models;

namespace NerdHub.Services;

internal static class GameOffers
{
    public static GameOffer? Steam(GameDetails game, SteamStoreRegion region, PlatformMap? map = null)
    {
        if (game.Appid is not > 0) return null;
        var observation = game.PriceObservation;
        var free = observation?.Status == PriceObservation.Free || observation is null && game.IsFree == true;
        var price = game.PriceOverview;
        var status = free ? PriceObservation.Free : observation?.Status ?? "unverified";
        if (!free && (price?.Currency != region.Currency ||
            observation is { Country: not null } && observation.Country != region.Country ||
            status == PriceObservation.Priced && observation?.Country != region.Country))
        {
            price = null;
            status = PriceObservation.Unavailable;
        }
        if (status is PriceObservation.Failed or PriceObservation.Unavailable) price = null;
        return new(map?.StoreName("Steam", "steam") ?? "Steam", free ? null : price, status, observation?.Country ?? region.Country,
            observation?.ObservedAt ?? (status is PriceObservation.Priced or PriceObservation.Free ? observation?.CheckedAt : null), null, $"https://store.steampowered.com/app/{game.Appid}")
            { StoreId = "steam" };
    }

    // The observation status, store region and explicit expiry determine display
    // eligibility. Alert freshness and ownership compatibility are independent.
    internal static IEnumerable<GameOffer> Observations(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null)
    {
        if (Steam(game, region, map) is { } steam) yield return steam;
        if (region is not { Country: "us", Currency: "USD" } || game.UsPrices is not { } prices) yield break;
        foreach (var offer in prices.Offers)
        {
            if (offer.Price.Currency != region.Currency || offer.Price.Final < 0) continue;
            var store = map == null ? offer.Store : offer.Store.Resolved(map);
            var status = offer.Expiry <= now ? "expired" : prices.Stale ? PriceObservation.Stale : PriceObservation.Priced;
            yield return new(store.Name, offer.Price, status, region.Country,
                prices.CheckedAt, offer.Expiry, store.Url) { StoreId = store.StoreId };
        }
    }

    public static IEnumerable<GameOffer> Current(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null) =>
        Observations(game, region, now, map).Where(offer => offer.Current);

    // Product listings are edition-specific. Never infer purchase links from
    // ownership, the library source or the name of a sibling edition.
    private static StoreListing[] Listings(GameDetails game, GameOffer[] observations, PlatformMap map)
    {
        var rows = new Dictionary<string, StoreListing>(StringComparer.OrdinalIgnoreCase);
        static string? Link(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString()
                ? uri.AbsoluteUri : null;
        void Add(Storefront store, GameOffer? offer = null)
        {
            var key = map.StoreKey(store.Name, store.StoreId);
            var link = Link(offer?.Url) ?? Link(store.Url);
            if (rows.TryGetValue(key, out var previous))
            {
                if (offer == null && previous.Store.Url != null) return;
                link ??= previous.Store.Url;
            }
            if (link == null && offer == null) return;
            rows[key] = new(store with { Url = link }, offer);
        }

        foreach (var store in game.Storefronts ?? []) Add(store);
        var stores = (game.UsPrices?.Offers ?? []).Select(item => item.Store)
            .DistinctBy(item => map.StoreKey(item.Name, item.StoreId))
            .ToDictionary(item => map.StoreKey(item.Name, item.StoreId));
        foreach (var offer in observations.OrderByDescending(item => item.Current)
            .ThenByDescending(item => item.Status == PriceObservation.Stale)
            .ThenBy(item => item.Price?.Final ?? 0)
            .DistinctBy(item => map.StoreKey(item.Store, item.StoreId)))
        {
            if (offer.StoreId == "steam" && game.Appid > 0 && map.ById("steam") is { Store: true } steam)
                Add(new Storefront(offer.Store, game.Appid.ToString(), $"https://store.steampowered.com/app/{game.Appid}", steam.Order)
                    { Group = steam.Group!, StoreId = steam.Id }, offer);
            else if (stores.TryGetValue(map.StoreKey(offer.Store, offer.StoreId), out var store))
                Add(store, offer);
        }
        return rows.Values.OrderBy(row => row.Store.Priority).ThenBy(row => row.Store.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static GameDetails Describe(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null)
    {
        var selected = game.MatchedEdition ?? game;
        if (map != null)
        {
            game.PartyPlay = game.PartyPlay?.Normalized(map);
            game.Editions = game.Editions?.Select(e => e with { PartyPlay = e.PartyPlay?.Normalized(map) }).ToArray();
            selected.Storefronts = selected.Storefronts?.Select(store => store.Resolved(map, selected.PlatformName))
                .OrderBy(store => store.Priority).ToArray();
            if (selected.UsPrices is { } prices)
                selected.UsPrices = prices with
                {
                    Offers = prices.Offers.Select(o => o with { Store = o.Store.Resolved(map) }).ToArray()
                };
        }
        game.SteamOffer = Steam(selected, region, map);
        var observations = Observations(selected, region, now, map).ToArray();
        game.BestOffer = observations.Where(item => item.Current).OrderBy(offer => offer.Price?.Final ?? 0).FirstOrDefault();
        if (map != null) game.Listings = Listings(selected, observations, map);
        return game;
    }
}
