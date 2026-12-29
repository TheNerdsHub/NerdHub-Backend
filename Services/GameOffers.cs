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
        return new(map?.StoreName("Steam", "steam") ?? "Steam", free ? null : price, status, observation?.Country ?? region.Country,
            observation?.ObservedAt ?? observation?.CheckedAt, null, $"https://store.steampowered.com/app/{game.Appid}")
            { StoreId = "steam" };
    }

    public static IEnumerable<GameOffer> Current(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap? map = null)
    {
        if (Steam(game, region, map) is { Current: true } steam) yield return steam;
        if (region is not { Country: "us", Currency: "USD" } || game.UsPrices is not { Stale: false } prices) yield break;
        foreach (var offer in prices.Offers)
        {
            if (offer.Price.Currency != region.Currency || offer.Expiry <= now) continue;
            var store = map == null ? offer.Store : offer.Store.Resolved(map);
            yield return new(store.Name, offer.Price, PriceObservation.Priced, region.Country,
                prices.CheckedAt, offer.Expiry, store.Url) { StoreId = store.StoreId };
        }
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
        game.BestOffer = Current(selected, region, now, map).OrderBy(offer => offer.Price?.Final ?? 0).FirstOrDefault();
        return game;
    }
}
