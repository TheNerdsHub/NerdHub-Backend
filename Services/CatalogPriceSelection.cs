using System.Runtime.CompilerServices;
using MongoDB.Bson;

namespace NerdHub.Services;

// Build one immutable selection stage per registry snapshot. Match the effective
// seller before choosing a price so filters, ordering and paging agree with detail.
internal static class CatalogPriceSelection
{
    private static readonly ConditionalWeakTable<PlatformMap, BsonDocument> Stages = new();

    internal static BsonDocument For(PlatformMap map) => Stages.GetValue(map, Build);

    // US offers are stored cheapest first. Keep native Steam when free or tied.
    private static BsonDocument Build(PlatformMap map)
    {
        var criteria = BsonDocument.Parse("""
            { "$and": [
                { "$eq": ["$usPrices.stale", false] },
                { "$eq": ["$$item.price.currency", "USD"] },
                { "$gte": ["$$item.price.final", 0] },
                { "$or": [
                    { "$eq": [{ "$ifNull": ["$$item.expiry", null] }, null] },
                    { "$gt": ["$$item.expiry", "$$NOW"] }
                ] },
                { "$or": [
                    { "$ne": ["$priceObservation.status", "free"] },
                    { "$ne": ["$priceObservation.country", "us"] }
                ] },
                { "$or": [
                    { "$ne": ["$isFree", true] },
                    { "$ne": [{ "$ifNull": ["$priceObservation", null] }, null] }
                ] },
                { "$or": [
                    { "$ne": ["$priceObservation.status", "priced"] },
                    { "$ne": ["$priceObservation.country", "us"] },
                    { "$ne": ["$priceOverview.currency", "USD"] },
                    { "$lt": ["$priceOverview.final", 0] },
                    { "$lt": ["$$item.price.final", "$priceOverview.final"] }
                ] }
            ] }
            """);
        criteria["$and"].AsBsonArray.Add(SellerAllowed(map));
        var offers = new BsonDocument("$filter", new BsonDocument
        {
            { "input", "$usPrices.offers" }, { "as", "item" }, { "cond", criteria }
        });
        var first = new BsonDocument("$arrayElemAt", new BsonArray { offers, 0 });
        return new("$set", new BsonDocument("offer", first));
    }

    // Follow Storefront.Resolved for offers, including old rows without a storeId.
    // Only editions with exclusions pay for normalizing the provider source and
    // platform. Literal dictionaries keep administrator labels out of field paths.
    private static BsonDocument SellerAllowed(PlatformMap map)
    {
        var stores = new BsonDocument();
        var scoped = new BsonDocument();
        var platforms = new BsonDocument();
        foreach (var ((role, key, platform), id) in map.Aliases)
        {
            if (role == "platform") platforms[key] = id;
            if (role != "store") continue;
            if (platform == null) stores[key] = id;
            else scoped[platform + ":" + key] = id;
        }

        static BsonDocument Lookup(BsonDocument table, BsonValue key) =>
            new("$getField", new BsonDocument { { "input", LibraryGame.Literal(table) }, { "field", key } });
        static BsonDocument Fallback(params BsonValue[] values) => new("$ifNull", new BsonArray(values));
        var scope = Lookup(platforms, Key(Fallback("$$item.store.providerPlatform", "")));
        var scopedKey = new BsonDocument("$concat", new BsonArray { Fallback(scope, ""), ":", "$$seller" });
        var idForOffer = new BsonDocument("$let", new BsonDocument
        {
            { "vars", new BsonDocument("seller", Key(Fallback("$$item.store.providerSource", "$$item.store.name", ""))) },
            { "in", Fallback(Lookup(scoped, scopedKey), Lookup(stores, "$$seller"), "$$item.store.storeId") }
        });
        var excluded = new BsonDocument("$in", new BsonArray { idForOffer, "$excludedStoreIds" });
        var size = new BsonDocument("$size", LibraryGame.IfMissing("excludedStoreIds", new BsonArray()));
        return GameFieldSync.When(new BsonDocument("$gt", new BsonArray { size, 0 }),
            new BsonDocument("$not", new BsonArray { excluded }), true);
    }

    private static BsonDocument Key(BsonValue text)
    {
        var words = new BsonDocument("$regexFindAll", new BsonDocument
        {
            { "input", text }, { "regex", @"[^\s_.-]+" }
        });
        return new("$toLower", new BsonDocument("$reduce", new BsonDocument
        {
            { "input", words }, { "initialValue", "" },
            { "in", new BsonDocument("$concat", new BsonArray { "$$value", "$$this.match" }) }
        }));
    }
}
