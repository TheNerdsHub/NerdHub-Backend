using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Resolve edition evidence once for cards, detail and filters. Only display
/// labels survive the projection. Ownership is independent of the public labels.</summary>
internal sealed class CatalogAvailability
{
    internal const string CacheKey = "catalog-availability";
    private static readonly StringComparer Labels = StringComparer.OrdinalIgnoreCase;
    private readonly PlatformMap _map;
    private readonly SteamStoreRegion _region;
    private readonly Dictionary<string, int> _platformOrder = new(Labels);
    private readonly Dictionary<string, int> _storeOrder = new(Labels);
    private readonly Dictionary<ObjectId, GameAvailability> _editions = [];
    private readonly Dictionary<string, List<ObjectId>> _platforms = new(Labels);
    private readonly Dictionary<string, List<ObjectId>> _platformIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ObjectId>> _stores = new(Labels);
    private readonly Dictionary<string, List<ObjectId>> _copies = new(Labels);

    internal CatalogAvailability(PlatformMap map, SteamStoreRegion region)
    {
        _map = map;
        _region = region;
        foreach (var entry in map.Entries)
        {
            if (entry.AvailabilityLabel is { } group) _platformOrder.TryAdd(group, entry.Order);
            if (entry.Store) _storeOrder.TryAdd(entry.StoreLabel ?? entry.Name, entry.Order);
        }
    }

    private static string[] Sorted(IEnumerable<string> names, Dictionary<string, int> order) =>
        names.Distinct(Labels).OrderBy(name => order.GetValueOrDefault(name, int.MaxValue)).ThenBy(name => name, Labels).ToArray();

    // Older manual games can have a storefront in the platform field.
    private string? Platform(string? name, HashSet<string>? ids = null)
    {
        var entry = _map.Resolve(name, "platform") ?? _map.Resolve(name, "system") ?? _map.Resolve(name);
        return entry == null ? name?.Trim() : Label(entry, ids);
    }

    private static string? Label(PlatformEntry? entry, HashSet<string>? ids)
    {
        if (entry is { Platform: true } or { System: true }) ids?.Add(entry.Id);
        return entry?.AvailabilityLabel;
    }

    internal GameAvailability Describe(GameDetails game) => Describe(game, null);

    private GameAvailability Describe(GameDetails game, HashSet<string>? ids)
    {
        var platforms = new List<string>();
        var stores = new List<string>();
        void Add(string? label)
        {
            if (!string.IsNullOrWhiteSpace(label)) platforms.Add(label);
        }

        Add(Platform(game.PlatformName, ids));
        foreach (var name in game.IgdbPlatforms ?? []) Add(Platform(name, ids));
        if (game.Platforms is { } systems)
        {
            if (systems.Windows) Add(Label(_map.ById("windows"), ids));
            if (systems.Mac) Add(Label(_map.ById("mac"), ids));
            if (systems.Linux) Add(Label(_map.ById("linux"), ids));
            if (systems.Extra != null)
                foreach (var (id, supported) in systems.Extra)
                    if (supported is true) Add(Label(_map.ById(id), ids));
        }

        // Only product links and the native Steam app support platform inference.
        if (game.Appid > 0)
        {
            stores.Add(_map.StoreName("Steam", "steam"));
            Add(Label(_map.ById("steam"), ids));
        }
        foreach (var store in Storefront.ForEdition(game, _map) ?? [])
        {
            if (Storefront.ValidLink(store.Url) == null) continue;
            stores.Add(store.Name);
            Add(Label(_map.ById(store.StoreId) ?? _map.Resolve(store.Name, "store"), ids));
            Add(Platform(store.ProviderPlatform, ids));
        }
        // An expired discount does not invalidate a product link. A retailer
        // listing alone is never additional evidence of hardware support.
        if (game.UsPrices != null)
            foreach (var (store, _) in GameOffers.PriceListings(game, _region, _map))
                if (Storefront.ValidLink(store.Url) != null) stores.Add(store.Name);
        return new(Sorted(platforms, _platformOrder), Sorted(stores, _storeOrder));
    }

    private HashSet<string> Copies(GameDetails game)
    {
        var labels = new HashSet<string>(Labels);
        void Copy(string? name, bool imported)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            // An imported source can need the edition's platform to tell a PC
            // Microsoft Store copy from an Xbox console copy. Editor links are explicit.
            var scope = imported ? game.PlatformName : null;
            var copy = _map.Resolve(name, "copy", scope);
            if (copy?.Store == true && scope != null && _map.Resolve(name, "store")?.Id == copy.Id)
                copy = _map.Resolve(name, "store", scope) ?? copy;
            var label = copy?.AvailabilityLabel ?? (imported ? Platform(scope) : null) ?? name.Trim();
            if (!string.IsNullOrWhiteSpace(label)) labels.Add(label);
        }
        foreach (var link in GameOwnershipMerge.LibraryLinks(game)) Copy(link.Platform, true);
        foreach (var link in game.OwnerLinks ?? []) Copy(link.Platform, false);
        if (game.ManualOwners is { Count: > 0 })
            Copy(game.PlatformName ?? game.LibrarySource ?? (game.Appid > 0 ? "Steam" : null), true);
        return labels;
    }

    private static void Index(Dictionary<string, List<ObjectId>> bucket, IEnumerable<string> labels, ObjectId id)
    {
        foreach (var label in labels)
        {
            if (!bucket.TryGetValue(label, out var ids)) bucket[label] = ids = [];
            ids.Add(id);
        }
    }

    // Facets and filters share a revision-scoped index of the whole library. Plain
    // browsing with a cold cache needs one bounded read for just the visible titles.
    internal static async Task<CatalogAvailability> Load(IMongoCollection<GameDetails> games, PlatformMap map,
        SteamStoreRegion region, CancellationToken token, HashSet<ObjectId>? page = null)
    {
        var fields = Builders<GameDetails>.Projection.Include(g => g.Id).Include(g => g.Appid)
            .Include(g => g.PlatformName).Include(g => g.Platforms).Include(g => g.IgdbPlatforms)
            .Include(g => g.Storefronts).Include(g => g.ManualFields).Include(g => g.ExcludedStoreIds)
            .Include("providerDefaults.storefronts");
        if (region is { Country: "us", Currency: "USD" })
            fields = fields.Include("usPrices.offers.store").Include("usPrices.offers.price.currency")
                .Include("usPrices.offers.price.final");
        if (page == null)
        {
            // Linked copies need just their platform. Legacy accounts and named
            // owners inherit one edition-level label, regardless of owner count.
            fields = fields.Include(g => g.LibrarySource).Include("ownedBy.libraryOwners.platform")
                .Include("ownerLinks.platform").Slice("ownedBy.steamId", 1).Slice("manualOwners", 1);
        }
        var filter = page == null ? Builders<GameDetails>.Filter.Empty : Builders<GameDetails>.Filter.In(g => g.Id, page);
        var index = new CatalogAvailability(map, region);
        var platformIds = page == null ? new HashSet<string>(StringComparer.Ordinal) : null;
        await games.Find(filter).Project<GameDetails>(fields).ForEachAsync(game =>
        {
            platformIds?.Clear();
            var labels = index.Describe(game, platformIds);
            index._editions[game.Id] = labels;
            if (platformIds == null) return;
            Index(index._platforms, labels.Platforms, game.Id);
            Index(index._platformIds, platformIds, game.Id);
            Index(index._stores, labels.Stores, game.Id);
            Index(index._copies, index.Copies(game), game.Id);
        }, token);
        return index;
    }

    internal string[] AvailableOn => Sorted(_platforms.Keys, _platformOrder);
    internal string[] AvailableFrom => Sorted(_stores.Keys, _storeOrder);
    internal string[] OwnedOn => Sorted(_copies.Keys, _platformOrder);

    // Discord accepts configured families and individual platforms. A PlayStation
    // product link is evidence for the family, but it cannot establish PS5 support.
    internal IReadOnlyList<ObjectId> PlatformEditions(string value)
    {
        var name = value.Trim();
        if (_platforms.TryGetValue(name, out var group)) return group;
        var entry = _map.Resolve(name, "platform") ?? _map.Resolve(name, "system");
        if (entry == null) return [];
        if (entry.AvailabilityLabel is { } family &&
            (Labels.Equals(entry.Name, family) || PlatformMap.Key(name) == PlatformMap.Key(family)))
            return _platforms.GetValueOrDefault(family) ?? [];
        return _platformIds.GetValueOrDefault(entry.Id) ?? [];
    }

    internal void Apply(List<CatalogCard> cards, GameMergeState state)
    {
        var aliases = state.Parents.ToLookup(pair => pair.Value, pair => ObjectId.Parse(pair.Key));
        foreach (var card in cards)
        {
            if (!aliases.Contains(card.Id))
            {
                card.Availability = _editions.GetValueOrDefault(card.Id);
                continue;
            }
            var group = aliases[card.Id].Prepend(card.Id).Select(id => _editions.GetValueOrDefault(id))
                .OfType<GameAvailability>().ToArray();
            card.Availability = new(Sorted(group.SelectMany(e => e.Platforms), _platformOrder),
                Sorted(group.SelectMany(e => e.Stores), _storeOrder));
        }
    }

    internal HashSet<ObjectId> Matching(CatalogQuery query, GameMergeState state)
    {
        // Match any selected value in each facet. Combine at title level, so a
        // seller or copy recorded on an alternate edition still finds the card.
        HashSet<ObjectId>? matches = null;
        void Require(string[] choices, Dictionary<string, List<ObjectId>> index)
        {
            if (choices.Length == 0 || matches is { Count: 0 }) return;
            var ids = choices.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(Labels)
                .SelectMany(label => index.GetValueOrDefault(label) ?? [])
                .Select(id => state.Parents.Count == 0 ? id : state.Root(id));
            if (matches == null) matches = ids.ToHashSet();
            else matches.IntersectWith(ids);
        }
        Require(query.AvailableOn, _platforms);
        Require(query.AvailableFrom, _stores);
        Require(query.OwnedOn, _copies);
        return matches ?? [];
    }
}
