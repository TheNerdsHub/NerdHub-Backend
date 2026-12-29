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
        game.BestOffer = Current(selected, region, now, map).OrderBy(offer => offer.Price?.Final ?? 0).FirstOrDefault();
        return game;
    }
}
