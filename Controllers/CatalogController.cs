using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/catalog")]
public class CatalogController(IMongoClient client, IMemoryCache cache, SteamStoreRegion region, GameMerges merges) : ControllerBase
{
    internal const string FiltersCacheKey = "catalog-filters";
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    [HttpGet]
    public async Task<PageResult<CatalogCard>> Get([FromQuery] CatalogQuery query, CancellationToken cancellationToken)
    {
        var filters = Builders<GameDetails>.Filter;
        var state = await merges.Read(cancellationToken);
        var filter = filters.Empty;
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            var exactId = int.TryParse(search, out var id) && id > 0 ? filters.Eq(game => game.Appid, id) : null;
            if (exactId is not null && await _games.Find(exactId).AnyAsync(cancellationToken))
                filter &= state.Parents.Count == 0 ? exactId : exactId | filters.Eq("variants.appid", id);
            else
            {
                var pattern = System.Text.RegularExpressions.Regex.Escape(search);
                filter &= filters.Or(
                filters.Regex(game => game.Name, new BsonRegularExpression(pattern, "i")),
                new BsonDocument("$expr", new BsonDocument("$regexMatch", new BsonDocument
                {
                    { "input", new BsonDocument("$ifNull", new BsonArray { new BsonDocument("$toString", "$appid"), "" }) },
                    { "regex", pattern }
                })));
                if (state.Parents.Count > 0)
                    filter |= filters.Regex("variants.name", new BsonRegularExpression(pattern, "i"));
            }
        }

        if (query.Genres.Length > 0)
            filter &= filters.In("genres.description", query.Genres);
        if (query.Categories.Length > 0)
            filter &= filters.In("categories.description", query.Categories);
        if (query.Owners.Length > 0)
            filter &= filters.All("ownedBy.steamId", query.Owners);
        var priced = filters.And(filters.Eq("priceObservation.status", PriceObservation.Priced),
            filters.Eq("priceObservation.country", region.Country), filters.Eq("priceOverview.currency", region.Currency));
        if (query.HideNoPrice)
        {
            var legacyPrice = filters.And(filters.Eq(game => game.PriceObservation, null),
                filters.Eq("priceOverview.currency", region.Currency),
                filters.Exists("priceOverview.finalFormatted"),
                filters.Nin<string?>("priceOverview.finalFormatted", [null, ""]));
            filter &= filters.Or(filters.Eq(game => game.Appid, null), priced, legacyPrice,
                filters.Eq("priceObservation.status", PriceObservation.Free),
                filters.And(filters.Eq(game => game.PriceObservation, null), filters.Eq(game => game.IsFree, true)));
        }

        if (query.OnlyOnSale)
            filter &= priced & filters.Gt("priceOverview.discountPercent", 0);
        if (query.MultiOwner)
            filter &= new BsonDocument("$expr", new BsonDocument("$gte", new BsonArray { OwnerCount, 2 }));

        var direction = query.Descending ? -1 : 1;
        var sort = query.Sort switch
        {
            "name" => new BsonDocument("name", direction),
            "appid" => new BsonDocument("appid", direction),
            "price" => new BsonDocument { { "priceMissing", 1 }, { "comparablePrice", direction } },
            "discount" => new BsonDocument { { "comparableDiscount", direction }, { "comparablePrice", direction } },
            "lastModified" => new BsonDocument { { "LastModifiedTime", direction }, { "comparablePrice", direction } },
            _ => new BsonDocument("ownerCount", direction)
        };
        sort.Add("_id", 1);

        var skip = (int)Math.Min((long)(Math.Max(1, query.Page) - 1) * CatalogQuery.PageSize, int.MaxValue);
        var matching = Catalog(state).Match(filter);
        var results = await matching
            .Project<BsonDocument>(CardFields())
            .Sort(sort)
            .Skip(skip)
            .Limit(CatalogQuery.PageSize + 1)
            .As<CatalogCard>()
            .ToListAsync(cancellationToken);
        var hasMore = results.Count > CatalogQuery.PageSize;
        if (hasMore) results.RemoveAt(CatalogQuery.PageSize);
        long? count = null;
        if (query.IncludeTotal)
            count = state.Parents.Count == 0 && !query.HideNoPrice && !query.OnlyOnSale
                ? await _games.CountDocumentsAsync(filter, cancellationToken: cancellationToken)
                : (await matching.Count().FirstOrDefaultAsync(cancellationToken))?.Count ?? 0;
        return new PageResult<CatalogCard>(results, count, hasMore);
    }

    [HttpGet("featured")]
    public async Task<List<CatalogCard>> Featured(CancellationToken cancellationToken)
    {
        var filter = Builders<GameDetails>.Filter;
        var state = await merges.Read(cancellationToken);
        return await Catalog(state)
            .Match(filter.Exists(game => game.HeaderImage) & filter.Nin(game => game.HeaderImage, [null, ""]))
            .Project<BsonDocument>(CardFields())
            .Sort(new BsonDocument { { "featuredScore", -1 }, { "_id", 1 } })
            .Limit(4)
            .As<CatalogCard>()
            .ToListAsync(cancellationToken);
    }

    private IAggregateFluent<GameDetails> Catalog(GameMergeState state)
    {
        var catalog = _games.Aggregate();
        if (region.Country == "us" && region.Currency == "USD")
            catalog = WithBestPrice(catalog);
        if (state.Parents.Count == 0) return catalog;

        var groups = state.Parents.GroupBy(entry => entry.Value);
        var aliasIds = new BsonDocument("$switch", new BsonDocument
        {
            { "branches", new BsonArray(groups.Select(group => new BsonDocument
                {
                    { "case", new BsonDocument("$eq", new BsonArray { "$_id", group.Key }) },
                    { "then", new BsonArray(group.Select(entry => (BsonValue)ObjectId.Parse(entry.Key))) }
                })) },
            { "default", new BsonArray() }
        });
        return catalog.Match(state.Roots)
            .AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("variantIds", aliasIds)))
            .AppendStage<GameDetails>(new BsonDocument("$lookup", new BsonDocument
            {
                { "from", "games" }, { "localField", "variantIds" }, { "foreignField", "_id" }, { "as", "variants" },
                { "pipeline", new BsonArray { new BsonDocument("$project", new BsonDocument
                    { { "appid", 1 }, { "name", 1 }, { "ownedBy.steamId", 1 }, { "manualOwners.name", 1 } }) } }
            }))
            .AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument
            {
                { "ownedBy.steamId", UnionVariants("ownedBy.steamId") },
                { "manualOwnerNames", UnionVariants("manualOwners.name") }
            }));
    }

    // US offers are stored cheapest first. Keep native Steam when free or tied.
    private static IAggregateFluent<GameDetails> WithBestPrice(IAggregateFluent<GameDetails> games) =>
        games.AppendStage<GameDetails>(BsonDocument.Parse("""
        { "$set": { "offer": { "$arrayElemAt": [
            { "$filter": { "input": "$usPrices.offers", "as": "item", "cond": { "$and": [
                { "$eq": ["$usPrices.stale", false] },
                { "$eq": ["$$item.price.currency", "USD"] },
                { "$or": [
                    { "$eq": ["$$item.expiry", null] },
                    { "$gt": ["$$item.expiry", "$$NOW"] }
                ] },
                { "$ne": ["$priceObservation.status", "free"] },
                { "$or": [
                    { "$ne": ["$priceObservation.status", "priced"] },
                    { "$ne": ["$priceObservation.country", "us"] },
                    { "$ne": ["$priceOverview.currency", "USD"] },
                    { "$lt": ["$$item.price.final", "$priceOverview.final"] }
                ] }
            ] } } }, 0
        ] } } }
        """)).AppendStage<GameDetails>(BsonDocument.Parse("""
        { "$set": {
            "priceStore": "$offer.store.name",
            "priceOverview": { "$ifNull": ["$offer.price", "$priceOverview"] },
            "priceObservation": { "$cond": ["$offer",
                { "status": "priced", "country": "us", "checkedAt": "$usPrices.checkedAt", "observedAt": "$usPrices.checkedAt" },
                "$priceObservation"
            ] }
        } }
        """));

    private static BsonDocument UnionVariants(string field) =>
        new("$reduce", new BsonDocument
        {
            { "input", "$variants" },
            { "initialValue", LibraryGame.IfMissing(field, new BsonArray()) },
            { "in", new BsonDocument("$setUnion", new BsonArray
                {
                    "$$value", new BsonDocument("$ifNull", new BsonArray { "$$this." + field, new BsonArray() })
                }) }
        });

    [HttpGet("owners")]
    public async Task<object> Owners([FromServices] UserMappingService mappings)
    {
        return (await mappings.GetAllUserMappingsAsync()).Select(mapping =>
            new { mapping.SteamId, mapping.Username, mapping.Nickname });
    }

    [HttpGet("filters")]
    public async Task<object> Filters(CancellationToken cancellationToken)
    {
        return (await cache.GetOrCreateAsync(FiltersCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var genres = await DistinctValues("genres.description", cancellationToken);
            var categories = await DistinctValues("categories.description", cancellationToken);
            var owners = await DistinctValues("ownedBy.steamId", cancellationToken);
            return new { genres, categories, owners };
        }))!;
    }

    private async Task<string[]> DistinctValues(string field, CancellationToken cancellationToken)
    {
        using var cursor = await _games.DistinctAsync<string>(field, Builders<GameDetails>.Filter.Empty,
            cancellationToken: cancellationToken);
        return (await cursor.ToListAsync(cancellationToken)).Where(value => !string.IsNullOrEmpty(value))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static readonly BsonDocument OwnerCount = new("$add", new BsonArray
    {
        ArraySize("$ownedBy.steamId"),
        new BsonDocument("$cond", new BsonArray
            { new BsonDocument("$isArray", "$manualOwnerNames"), ArraySize("$manualOwnerNames"), ArraySize("$manualOwners") })
    });

    private static BsonDocument ArraySize(string field) => new("$cond", new BsonArray
    {
        new BsonDocument("$isArray", field), new BsonDocument("$size", field), 0
    });

    private BsonDocument CardFields()
    {
        var priced = new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { "$priceObservation.status", PriceObservation.Priced }),
            new BsonDocument("$eq", new BsonArray { "$priceObservation.country", region.Country }),
            new BsonDocument("$eq", new BsonArray { "$priceOverview.currency", region.Currency })
        });
        var free = new BsonDocument("$eq", new BsonArray { "$priceObservation.status", PriceObservation.Free });
        var discount = new BsonDocument("$cond", new BsonArray { priced, "$priceOverview.discountPercent", 0 });
        return new BsonDocument
        {
            { "appid", 1 }, { "name", 1 }, { "shortDescription", 1 }, { "headerImage", 1 },
            { "platformName", 1 }, { "librarySource", 1 },
            { "manualOwnerNames", LibraryGame.IfMissing("manualOwnerNames", "$manualOwners.name") },
            { "mergedAppIds", "$variants.appid" }, { "editionCount", ArraySize("$variantIds") },
            { "priceStore", 1 }, { "priceOverview", 1 }, { "priceObservation", 1 }, { "isFree", 1 }, { "genres", 1 }, { "ownedBy", 1 },
            { "partyPlay", 1 },
            { "ownerCount", OwnerCount },
            { "priceMissing", new BsonDocument("$cond", new BsonArray
                { new BsonDocument("$or", new BsonArray { priced, free }), 0, 1 }) },
            { "comparablePrice", new BsonDocument("$cond", new BsonArray { priced, "$priceOverview.final", 0 }) },
            { "comparableDiscount", discount },
            { "featuredScore", new BsonDocument("$add", new BsonArray { OwnerCount,
                new BsonDocument("$cond", new BsonArray { new BsonDocument("$gt", new BsonArray { discount, 0 }), 100, 0 }) }) },
            { "LastModifiedTime", 1 }
        };
    }
}
