using NerdHub.Models;

namespace NerdHub.Services;

internal static class GameOffers
{
    // Apply the same validation to the catalog's chosen price and the native
    // Steam row. A failed check without an older amount is distinct from a
    // successful check that found no price.
    internal static (string Status, PriceOverview? Price) DisplayPrice(PriceObservation? observation,
        PriceOverview? price, bool? isFree, SteamStoreRegion region)
    {
        var status = observation?.Status ?? (isFree == true ? PriceObservation.Free : "unverified");
        if (observation is { Country: not null } && observation.Country != region.Country ||
            observation is { Country: null, Status: PriceObservation.Priced or PriceObservation.Free })
            return (PriceObservation.Unavailable, null);
        if (status is PriceObservation.Free or PriceObservation.Unavailable or PriceObservation.Failed)
            return (status, null);
        return price?.Currency == region.Currency && price.Final >= 0
            ? (status, price) : (PriceObservation.Unavailable, null);
    }

    private static string SteamUrl(int appId) => $"https://store.steampowered.com/app/{appId}";

    // Apply edition-specific corrections to the offer itself so party purchases,
    // wishlists and listings all point to the same product. Keep provider data intact.
    private static string? Destination(GameDetails game, Storefront store, PlatformMap? map)
    {
        if (game.Appid is > 0 && StringComparer.OrdinalIgnoreCase.Equals(store.StoreId ?? store.Name, "steam"))
            return SteamUrl(game.Appid.Value);
        if (game.ManualFields?.Contains("storefronts") == true && game.Storefronts != null)
        {
            string Key(Storefront row) => map?.StoreKey(row.Name, row.StoreId) ?? row.StoreId ?? row.Name;
            var key = Key(store);
            // Detail reads can already contain both automatic and manual rows.
            // Wishlists and the party planner see the original manual rows.
            var selected = game.Storefronts.FirstOrDefault(row => row.Source != "IGDB" &&
                key.Equals(Key(row), StringComparison.OrdinalIgnoreCase));
            if (Storefront.ValidLink(selected?.Url) is { } url) return url;
        }
        return Storefront.ValidLink(store.Url);
    }

    public static GameOffer? Steam(GameDetails game, SteamStoreRegion region, PlatformMap? map = null)
    {
        if (game.Appid is not > 0) return null;
        var observation = game.PriceObservation;
        var (status, price) = DisplayPrice(observation, game.PriceOverview, game.IsFree, region);
        return new(map?.StoreName("Steam", "steam") ?? "Steam", price, status, observation?.Country ?? region.Country,
            observation?.ObservedAt ?? (status is PriceObservation.Priced or PriceObservation.Free ? observation?.CheckedAt : null), null, SteamUrl(game.Appid.Value))
            { StoreId = "steam" };
    }

    // A price can expire while its seller link is still useful. Check region,
    // currency and seller exclusions once for both listings and observations.
    internal static IEnumerable<(Storefront Store, StoreOffer Offer)> PriceListings(GameDetails game,
        SteamStoreRegion region, PlatformMap? map)
    {
        if (region is not { Country: "us", Currency: "USD" } || game.UsPrices?.Offers is not { } offers) yield break;
        foreach (var offer in offers)
        {
            if (offer.Price.Currency != region.Currency || offer.Price.Final < 0) continue;
            var store = map == null ? offer.Store : offer.Store.Resolved(map);
            if (store.StoreId != null && game.ExcludedStoreIds?.Contains(store.StoreId) == true) continue;
            yield return (store, offer);
        }
    }

    // The observation status, store region and explicit expiry determine display
    // eligibility. Alert freshness and ownership compatibility are independent.
    internal static IEnumerable<GameOffer> Observations(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null)
    {
        if (Steam(game, region, map) is { } steam) yield return steam;
        if (game.UsPrices is not { } prices) yield break;
        foreach (var (store, offer) in PriceListings(game, region, map))
        {
            var status = offer.Expiry <= now ? "expired" : prices.Stale ? PriceObservation.Stale : PriceObservation.Priced;
            yield return new(store.Name, offer.Price, status, region.Country,
                prices.CheckedAt, offer.Expiry, Destination(game, store, map)) { StoreId = store.StoreId };
        }
    }

    public static IEnumerable<GameOffer> Current(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null) =>
        Observations(game, region, now, map).Where(offer => offer.Current);

    internal static IEnumerable<GameOffer> ByStore(IEnumerable<GameOffer> observations, PlatformMap map) =>
        observations.OrderByDescending(item => item.Current)
            .ThenByDescending(item => item.Status == PriceObservation.Stale)
            .ThenBy(item => item.Status == PriceObservation.Free ? 0 : item.Price?.Final ?? decimal.MaxValue)
            .DistinctBy(item => map.StoreKey(item.Store, item.StoreId), StringComparer.OrdinalIgnoreCase);

    // Product listings are edition-specific. Never infer purchase links from
    // ownership, the library source or the name of a sibling edition.
    private static StoreListing[] Listings(GameDetails game, GameOffer[] observations, PlatformMap map)
    {
        var rows = new Dictionary<string, StoreListing>(StringComparer.OrdinalIgnoreCase);
        void Add(Storefront store, GameOffer? offer = null)
        {
            var key = map.StoreKey(store.Name, store.StoreId);
            var link = offer?.Url ?? Storefront.ValidLink(store.Url);
            if (rows.TryGetValue(key, out var previous))
            {
                if (offer == null && previous.Store.Url != null) return;
                // Keep a corrected destination even when the provider still knows
                // an old link. Steam app IDs always have their own canonical URL.
                if (offer != null && previous.Store.Url != null && (previous.Store.Source == "Manual" || !offer.Current) &&
                    !(offer.StoreId == "steam" && game.Appid > 0))
                {
                    rows[key] = previous with { Offer = offer };
                    return;
                }
                link ??= previous.Store.Url;
            }
            if (link == null && offer == null) return;
            rows[key] = new(store with { Url = link }, offer);
        }

        foreach (var store in game.Storefronts ?? []) Add(store);
        var stores = (game.UsPrices?.Offers ?? []).Select(item => item.Store)
            .DistinctBy(item => map.StoreKey(item.Name, item.StoreId))
            .ToDictionary(item => map.StoreKey(item.Name, item.StoreId));
        foreach (var offer in ByStore(observations, map))
        {
            if (offer.StoreId == "steam" && game.Appid > 0)
            {
                var steam = map.ById("steam");
                Add(new Storefront(offer.Store, game.Appid.ToString(), SteamUrl(game.Appid.Value), steam?.Order ?? 0)
                    { Group = steam?.Group ?? "", StoreId = "steam", Source = "Steam" }, offer);
            }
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
            selected.Storefronts = Storefront.ForEdition(selected, map);
            if (selected.UsPrices is { } prices)
                selected.UsPrices = prices with
                {
                    Offers = prices.Offers.Select(o => o with { Store = o.Store.Resolved(map) with { Source = "IsThereAnyDeal" } })
                        .Where(o => o.Store.StoreId == null || selected.ExcludedStoreIds?.Contains(o.Store.StoreId) != true)
                        .ToArray()
                };
        }
        game.SteamOffer = Steam(selected, region, map);
        var observations = Observations(selected, region, now, map).ToArray();
        game.BestOffer = observations.Where(item => item.Current).OrderBy(offer => offer.Price?.Final ?? 0).FirstOrDefault();
        if (map != null) game.Listings = Listings(selected, observations, map);
        return game;
    }
}
