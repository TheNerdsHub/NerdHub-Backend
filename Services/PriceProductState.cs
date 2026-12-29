using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Keep the last verified products for an ITAD match independent of
/// the links currently shown. A seller can disappear for a refresh and return
/// with a different product. Missing evidence alone does not invalidate prices.</summary>
internal sealed record PriceProductState(bool Replaced, Dictionary<string, string> Products)
{
    internal static readonly PriceProductState Reset = new(true, []);

    internal static PriceProductState Compare(GameDetails game, Storefront[] listings, PlatformMap map)
    {
        if (game.Appid > 0) return new(false, []);
        var next = Verified(listings, map);
        if (game.ItadId == null) return new(false, next);
        var known = game.ItadProducts ?? Verified(Storefront.ProviderLinks(game) ?? [], map);
        if (next.Any(item => known.TryGetValue(item.Key, out var previous) &&
                !Comparer(item.Key).Equals(previous, item.Value))) return new(true, next);
        foreach (var (store, product) in known) next.TryAdd(store, product);
        return new(false, next);
    }

    private static StringComparer Comparer(string store) =>
        store is "microsoft" or "xbox" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static Dictionary<string, string> Verified(IEnumerable<Storefront> listings, PlatformMap map)
    {
        var result = new Dictionary<string, string>();
        var candidates = listings.Where(row =>
            row is { StoreId: not null, ProviderSource.Length: > 0, ProductId.Length: > 0 }
            && map.Resolve(row.ProviderSource, "store", row.ProviderPlatform) is { PriceLookup: true, Retired: false } store
            && store.Id == row.StoreId);
        foreach (var seller in candidates.GroupBy(row => row.StoreId!))
        {
            var ids = seller.Select(row => row.ProductId!).Distinct(Comparer(seller.Key)).Take(2).ToArray();
            if (ids.Length == 1) result.Add(seller.Key, ids[0]);
        }
        return result;
    }

    // Used by the admin pipeline updates. Price workers can resolve the new
    // product immediately, while a manual edit clears it for the next price run.
    internal void Apply(BsonDocument fields)
    {
        if (Replaced) Clear(fields);
        else if (Products.Count > 0) fields["itadProducts"] = LibraryGame.Literal(Products.ToBsonDocument());
    }

    internal static void Clear(BsonDocument fields, BsonValue? when = null)
    {
        foreach (var name in new[] { "itadId", "itadProducts", "usPrices" })
            fields[name] = when == null ? "$$REMOVE" : GameFieldSync.When(when, "$$REMOVE", "$" + name);
    }
}
