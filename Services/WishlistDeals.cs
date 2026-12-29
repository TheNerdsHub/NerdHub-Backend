using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Match wishlists to exact editions. A merged title does not imply interchangeable purchases.</summary>
public sealed class WishlistDeals(IMongoClient mongo, UserMappingService users, SteamStoreRegion region,
    TimeProvider clock, PlatformRegistry platforms)
{
    private readonly IMongoCollection<SteamWishlist> _lists = mongo.GetDatabase("NH-Games").GetCollection<SteamWishlist>("steamWishlists");
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly ProjectionDefinition<GameDetails> Fields = Builders<GameDetails>.Projection
        .Include(game => game.Appid).Include(game => game.Name).Include(game => game.PriceOverview)
        .Include(game => game.IsFree).Include(game => game.PriceObservation).Include(game => game.UsPrices)
        .Include(game => game.ManualFields).Include(game => game.Storefronts)
        .Include(game => game.PartyPlay);

    internal async Task<Dictionary<int, WishlistDeal>> Load(HashSet<int>? targets, CancellationToken token)
    {
        var people = (await users.GetSteamMappingsAsync(token)).ToDictionary(user => user.SteamId,
            user => string.IsNullOrWhiteSpace(user.Nickname) ? user.Username : user.Nickname);
        if (people.Count == 0) return [];
        var lists = await _lists.Find(list => list.Status == "synced" && people.Keys.Contains(list.SteamId)).ToListAsync(token);
        var interest = lists.SelectMany(list => list.Items.DistinctBy(item => item.AppId)
                .Where(item => item.AppId > 0 && (targets == null || targets.Contains(item.AppId)))
                .Select(item => new { item.AppId, item.Name, list.SyncedAt, Person = people[list.SteamId] }))
            .ToLookup(item => item.AppId);
        if (interest.Count == 0) return [];

        var games = new Dictionary<int, GameDetails>();
        foreach (var batch in interest.Select(group => (int?)group.Key).Chunk(500))
        {
            var rows = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Appid, batch))
                .Project<GameDetails>(Fields).ToListAsync(token);
            foreach (var row in rows) games[row.Appid!.Value] = row;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        return interest.ToDictionary(group => group.Key, group =>
        {
            var game = games.GetValueOrDefault(group.Key);
            var name = game?.Name ?? group.Select(item => item.Name).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return new WishlistDeal(group.Key, name ?? $"Steam App {group.Key}", game != null,
                group.Select(item => item.Person).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                group.Min(item => item.SyncedAt), game == null ? [] : Offers(game, region, now, platforms.Current));
        });
    }

    internal static WishlistOffer[] Offers(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap map)
    {
        var stores = game.PartyPlay is { Solo: false, MinPlayers: >= 2 } profile
            ? profile.Stores?.Select(name => map.Id(name)).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        string Store(GameOffer offer) => map.StoreKey(offer.Store, offer.StoreId);
        bool Compatible(GameOffer offer) => Store(offer) == "id:steam" ||
            stores?.Contains("id:steam") == true && stores.Contains(Store(offer));
        return GameOffers.ByStore(GameOffers.Observations(game, region, now, map), map)
            .Select(offer => new WishlistOffer(offer, Compatible(offer), Fresh(offer, region, now))).ToArray();
    }

    internal static bool Fresh(GameOffer offer, SteamStoreRegion region, DateTime now) =>
        offer.Current && offer.Country == region.Country && (offer.Expiry is null || offer.Expiry > now) &&
        (offer.Status == PriceObservation.Free || offer.Price is { Final: >= 0 } price && price.Currency == region.Currency) &&
        offer.ObservedAt is { } observed && observed >= now.AddHours(-48) && observed <= now;
}
