using NerdHub.Models;

namespace NerdHub.Services;

internal static class GameOffers
{
    public static GameOffer? Steam(GameDetails game, SteamStoreRegion region)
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
        return new("Steam", free ? null : price, status, observation?.Country ?? region.Country,
            observation?.ObservedAt ?? observation?.CheckedAt, null, $"https://store.steampowered.com/app/{game.Appid}");
    }

    public static IEnumerable<GameOffer> Current(GameDetails game, SteamStoreRegion region, DateTime now)
    {
        if (Steam(game, region) is { Current: true } steam) yield return steam;
        if (region is not { Country: "us", Currency: "USD" } || game.UsPrices is not { Stale: false } prices) yield break;
        foreach (var offer in prices.Offers)
        {
            if (offer.Price.Currency != region.Currency || offer.Expiry <= now) continue;
            yield return new(offer.Store.Name, offer.Price, PriceObservation.Priced, region.Country,
                prices.CheckedAt, offer.Expiry, offer.Store.Url);
        }
    }

    public static GameDetails Describe(GameDetails game, SteamStoreRegion region, DateTime now)
    {
        var selected = game.MatchedEdition ?? game;
        game.SteamOffer = Steam(selected, region);
        game.BestOffer = Current(selected, region, now).OrderBy(offer => offer.Price?.Final ?? 0).FirstOrDefault();
        return game;
    }
}
