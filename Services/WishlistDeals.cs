using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Match wishlists to exact editions. A merged title does not imply interchangeable purchases.</summary>
public sealed class WishlistDeals(IMongoClient mongo, UserMappingService users, SteamStoreRegion region,
    TimeProvider clock, PlatformRegistry platforms)
{
    private readonly IMongoCollection<SteamWishlist> _lists = mongo.GetDatabase("NH-Games").GetCollection<SteamWishlist>("steamWishlists");
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly ProjectionDefinition<SteamWishlist, SteamWishlist> ListFields = Builders<SteamWishlist>.Projection
        .Include(list => list.SyncedAt).Include("items.appId").Include("items.name");
    private static readonly ProjectionDefinition<GameDetails> GameFields = Builders<GameDetails>.Projection
        .Include(game => game.Appid).Include(game => game.Name).Include(game => game.PriceOverview)
        .Include(game => game.IsFree).Include(game => game.PriceObservation).Include(game => game.UsPrices)
        .Include(game => game.ManualFields).Include("storefronts.name").Include("storefronts.storeId").Include("storefronts.url")
        .Include(game => game.ExcludedStoreIds)
        .Include(game => game.PartyPlay!.Solo).Include(game => game.PartyPlay!.Stores)
        .Include(game => game.PartyPlay!.MinPlayers).Include(game => game.PartyPlay!.MaxPlayers)
        .Include("partyPlay.additionalModes.minPlayers").Include("partyPlay.additionalModes.maxPlayers")
        .Include("partyPlay.additionalModes.connection").Include("partyPlay.additionalModes.stores");

    private sealed class Interest
    {
        internal Dictionary<string, string> People { get; } = new(StringComparer.Ordinal);
        internal string? Name { get; private set; }
        internal DateTime? SyncedAt { get; private set; }

        internal void Add((string Id, string Name) person, string? title, DateTime? syncedAt)
        {
            People.TryAdd(person.Id, person.Name);
            if (Name == null && !string.IsNullOrWhiteSpace(title)) Name = title;
            // Every contributing account matters for freshness, even when its person already counted.
            if (SyncedAt == null || syncedAt < SyncedAt) SyncedAt = syncedAt;
        }
    }

    private async Task<Dictionary<int, Interest>> ReadInterest(HashSet<int>? targets, CancellationToken token)
    {
        if (targets is { Count: 0 }) return [];
        var identities = await users.ReadIdentitiesAsync(token);
        var people = identities.Mappings.ToDictionary(account => account.SteamId, account =>
        {
            var member = identities.MemberFor(account.SteamId) ?? account;
            return (Id: identities.PrimaryId(account.SteamId),
                Name: string.IsNullOrWhiteSpace(member.Nickname) ? member.Username : member.Nickname);
        });
        if (people.Count == 0) return [];

        var filters = Builders<SteamWishlist>.Filter;
        var filter = filters.Eq(list => list.Status, "synced") & filters.In(list => list.SteamId, people.Keys);
        var fields = ListFields;
        if (targets != null)
        {
            // Skip unrelated accounts and return all matching items, even when a watch has multiple targets.
            filter &= filters.ElemMatch(list => list.Items, item => targets.Contains(item.AppId));
            fields = Builders<SteamWishlist>.Projection.Expression(list => new SteamWishlist
            {
                SteamId = list.SteamId, SyncedAt = list.SyncedAt,
                Items = list.Items.Where(item => targets.Contains(item.AppId)).ToArray()
            });
        }

        var interest = new Dictionary<int, Interest>();
        using var cursor = await _lists.Find(filter).Project(fields).ToCursorAsync(token);
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var list in cursor.Current)
            {
                var person = people[list.SteamId];
                foreach (var item in list.Items)
                {
                    if (item.AppId <= 0) continue;
                    if (!interest.TryGetValue(item.AppId, out var app)) interest[item.AppId] = app = new();
                    app.Add(person, item.Name, list.SyncedAt);
                }
            }
        }
        return interest;
    }

    internal async Task<Dictionary<int, WishlistDeal>> Load(HashSet<int>? targets, CancellationToken token)
    {
        var interest = await ReadInterest(targets, token);
        if (interest.Count == 0) return [];

        var games = new Dictionary<int, GameDetails>();
        foreach (var batch in interest.Keys.Select(id => (int?)id).Chunk(500))
        {
            var rows = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Appid, batch))
                .Project<GameDetails>(GameFields).ToListAsync(token);
            foreach (var row in rows) games[row.Appid!.Value] = row;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var map = platforms.Current;
        return interest.ToDictionary(entry => entry.Key, entry =>
        {
            var (appId, app) = entry;
            var game = games.GetValueOrDefault(appId);
            return new WishlistDeal(appId, game?.Name ?? app.Name ?? $"Steam App {appId}", game != null,
                app.People.Values.Order(StringComparer.OrdinalIgnoreCase).ToArray(), app.SyncedAt,
                game == null ? [] : Offers(game, region, now, map));
        });
    }

    internal static WishlistOffer[] Offers(GameDetails game, SteamStoreRegion region, DateTime now, PlatformMap map)
    {
        // A single native mode must explicitly pair the seller with Steam.
        var steamModes = game.PartyPlay is { } profile && game.UsPrices?.Offers.Length > 0
            ? PartyPlanner.Modes(profile)
                .Where(mode => mode.Mod == null && mode.MinPlayers >= 2 && mode.MaxPlayers >= mode.MinPlayers && mode.Stores.Length > 1)
                .Select(mode => mode.Stores.Select(name => map.Id(name)).ToHashSet(StringComparer.OrdinalIgnoreCase))
                .Where(stores => stores.Contains("id:steam")).ToArray()
            : [];
        bool Compatible(GameOffer offer)
        {
            // The exact edition's Steam offer has a stable ID even with an empty registry.
            if (offer.StoreId == "steam") return true;
            var seller = map.StoreKey(offer.Store, offer.StoreId);
            return steamModes.Any(stores => stores.Contains(seller));
        }
        return GameOffers.ByStore(GameOffers.Observations(game, region, now, map), map)
            .Select(offer => new WishlistOffer(offer, Compatible(offer), Fresh(offer, region, now))).ToArray();
    }

    internal static bool Fresh(GameOffer offer, SteamStoreRegion region, DateTime now) =>
        offer.Current && offer.Country == region.Country && (offer.Expiry is null || offer.Expiry > now) &&
        (offer.Status == PriceObservation.Free || offer.Price is { Final: >= 0 } price && price.Currency == region.Currency) &&
        offer.ObservedAt is { } observed && observed >= now.AddHours(-48) && observed <= now;
}
