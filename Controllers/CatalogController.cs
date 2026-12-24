using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/catalog")]
public class CatalogController(IMongoClient client, CatalogChanges changes, SteamStoreRegion region, GameMerges merges) : ControllerBase
{
    [HttpGet("revision")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public object Revision() => new { revision = changes.Revision };

    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    [HttpGet]
    public async Task<PageResult<CatalogCard>> Get([FromQuery] CatalogQuery query, CancellationToken cancellationToken)
    {
        var filters = Builders<GameDetails>.Filter;
        var state = await merges.Read(cancellationToken);
        var filter = filters.Empty;
        HashSet<ObjectId>? matchedGroups = null;
        int? selectedAppId = null;
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            var exact = int.TryParse(search, out var id) && id > 0
                ? await _games.Find(game => game.Appid == id)
                    .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Id))
                    .FirstOrDefaultAsync(cancellationToken)
                : null;
            if (exact is not null)
            {
                if (state.Root(exact.Id) != exact.Id) selectedAppId = id;
                matchedGroups = [state.Root(exact.Id)];
                filter &= filters.Eq(game => game.Id, state.Root(exact.Id));
            }
            else
            {
                var pattern = System.Text.RegularExpressions.Regex.Escape(search);
                var byName = new BsonRegularExpression(pattern, "i");
                var searchFilter = filters.Regex(game => game.Name, byName);
                if (search.All(char.IsAsciiDigit))
                {
                    searchFilter |= new BsonDocument("$expr", new BsonDocument("$regexMatch", new BsonDocument
                    {
                        { "input", new BsonDocument("$ifNull", new BsonArray { new BsonDocument("$toString", "$appid"), "" }) },
                        { "regex", pattern }
                    }));
                }

                if (state.Parents.Count > 0)
                {
                    // Resolve only matches in the small set of grouped editions. This avoids
                    // joining every alias on each keystroke and still includes alias-only hits.
                    var members = state.Parents.Keys.Select(ObjectId.Parse).Concat(state.Parents.Values);
                    var matches = await _games.Find(filters.In(game => game.Id, members) & searchFilter)
                        .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Id))
                        .ToListAsync(cancellationToken);
                    matchedGroups = matches.Select(game => state.Root(game.Id)).ToHashSet();
                    if (matchedGroups.Count > 0) searchFilter |= filters.In(game => game.Id, matchedGroups);
                }
                filter &= searchFilter;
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
        // For ordinary browsing only the visible page needs storefront comparison.
        // Sort all titles first, keeping the ID tie-breaker common to both paths.
        var priceFilter = query.HideNoPrice || query.OnlyOnSale;
        var priceOrder = query.Sort is "price" or "discount" or "lastModified";
        var rows = merges.Catalog(state, matchedGroups, selectedAppId);
        var matching = (priceFilter ? PriceRows(rows) : rows).Match(filter);
        IAggregateFluent<BsonDocument> page;
        if (priceOrder)
        {
            page = (priceFilter ? matching : PriceRows(matching))
                .Project<BsonDocument>(CardFields()).Sort(sort)
                .Skip(skip).Limit(CatalogQuery.PageSize + 1);
        }
        else
        {
            var ordered = sort.Contains("ownerCount")
                ? matching.AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("ownerCount", OwnerCount)))
                : matching;
            var window = ordered.Sort(sort).Skip(skip).Limit(CatalogQuery.PageSize + 1);
            page = (priceFilter ? window : PriceRows(window)).Project<BsonDocument>(CardFields());
        }
        var results = await page.As<CatalogCard>().ToListAsync(cancellationToken);
        EnforceRegion(results);
        var hasMore = results.Count > CatalogQuery.PageSize;
        if (hasMore) results.RemoveAt(CatalogQuery.PageSize);
        long? count = null, unfiltered = null;
        if (query.IncludeTotal || (skip > 0 && results.Count == 0))
        {
            // Name and ID searches already include matching roots. Only ownership
            // and facet filters need the joined edition data when counting.
            var combinedFilter = query.MultiOwner || query.Owners.Length != 0 ||
                query.Genres.Length != 0 || query.Categories.Length != 0;
            if (priceFilter || combinedFilter && state.Parents.Count > 0)
                count = (await matching.Count().FirstOrDefaultAsync(cancellationToken))?.Count ?? 0;
            else
            {
                var countFilter = state.Parents.Count == 0 ? filter : filter & state.Roots;
                count = await _games.CountDocumentsAsync(countFilter, cancellationToken: cancellationToken);
            }
            unfiltered = priceFilter || combinedFilter || !string.IsNullOrWhiteSpace(query.Search)
                ? await _games.CountDocumentsAsync(state.Roots, cancellationToken: cancellationToken)
                : count;
        }
        return new PageResult<CatalogCard>(results, count, hasMore, unfiltered);
    }

    [HttpGet("featured")]
    public async Task<List<CatalogCard>> Featured(CancellationToken cancellationToken)
    {
        var filter = Builders<GameDetails>.Filter;
        var state = await merges.Read(cancellationToken);
        var results = await PriceRows(merges.Catalog(state))
            .Match(filter.Exists(game => game.HeaderImage) & filter.Nin(game => game.HeaderImage, [null, ""]))
            .Project<BsonDocument>(CardFields())
            .Sort(new BsonDocument { { "featuredScore", -1 }, { "_id", 1 } })
            .Limit(4)
            .As<CatalogCard>()
            .ToListAsync(cancellationToken);
        EnforceRegion(results);
        return results;
    }

    private void EnforceRegion(List<CatalogCard> cards)
    {
        foreach (var card in cards)
        {
            var observation = card.PriceObservation;
            if (observation?.Status == PriceObservation.Free || observation == null && card.IsFree == true) continue;
            if (card.PriceOverview is not { } price || price.Currency == region.Currency &&
                (observation?.Country == region.Country || observation?.Country == null && observation?.Status != PriceObservation.Priced))
                continue;
            card.PriceOverview = null;
            if (observation != null)
                card.PriceObservation = observation with { Status = PriceObservation.Unavailable };
        }
    }

    private IAggregateFluent<GameDetails> PriceRows(IAggregateFluent<GameDetails> rows) =>
        region.Country == "us" && region.Currency == "USD" ? WithBestPrice(rows) : rows;

    // US offers are stored cheapest first. Keep native Steam when free or tied.
    private static IAggregateFluent<GameDetails> WithBestPrice(IAggregateFluent<GameDetails> games) =>
        games.AppendStage<GameDetails>(BsonDocument.Parse("""
        { "$set": { "offer": { "$arrayElemAt": [
            { "$filter": { "input": "$usPrices.offers", "as": "item", "cond": { "$and": [
                { "$eq": ["$usPrices.stale", false] },
                { "$eq": ["$$item.price.currency", "USD"] },
                { "$or": [
                    { "$eq": [{ "$ifNull": ["$$item.expiry", null] }, null] },
                    { "$gt": ["$$item.expiry", "$$NOW"] }
                ] },
                { "$ne": ["$priceObservation.status", "free"] },
                { "$or": [
                    { "$ne": ["$isFree", true] },
                    { "$ne": [{ "$ifNull": ["$priceObservation", null] }, null] }
                ] },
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
            "priceStore": "$offer.store.name", "priceExpiry": "$offer.expiry",
            "priceOverview": { "$ifNull": ["$offer.price", "$priceOverview"] },
            "priceObservation": { "$cond": ["$offer",
                { "status": "priced", "country": "us", "checkedAt": "$usPrices.checkedAt", "observedAt": "$usPrices.checkedAt" },
                "$priceObservation"
            ] }
        } }
        """));

    [HttpGet("owners")]
    public async Task<object> Owners([FromServices] UserMappingService mappings)
    {
        return (await mappings.GetAllUserMappingsAsync()).Select(mapping =>
            new { mapping.SteamId, username = string.IsNullOrWhiteSpace(mapping.Nickname) ? mapping.Username : mapping.Nickname });
    }

    [HttpGet("filters")]
    public async Task<object> Filters(CancellationToken cancellationToken)
    {
        return await changes.Read("catalog-facets", async () =>
        {
            var genres = await DistinctValues("genres.description", cancellationToken);
            var categories = await DistinctValues("categories.description", cancellationToken);
            var owners = await DistinctValues("ownedBy.steamId", cancellationToken);
            return new { genres, categories, owners };
        });
    }

    private async Task<string[]> DistinctValues(string field, CancellationToken cancellationToken)
    {
        // A multikey index may yield BSON undefined for an empty owner array.
        // Accept valid labels even if an older document contains a mixed array.
        using var cursor = await _games.DistinctAsync<BsonValue>(field, Builders<GameDetails>.Filter.Type(field, BsonType.String),
            cancellationToken: cancellationToken);
        return (await cursor.ToListAsync(cancellationToken)).Where(value => value.IsString)
            .Select(value => value.AsString).Where(value => !string.IsNullOrWhiteSpace(value))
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
            { "mergedAppIds", "$variants.appid" }, { "editionCount", ArraySize("$variants") },
            { "matchedAppId", 1 }, { "priceExpiry", 1 }, { "priceStore", 1 }, { "priceOverview", 1 }, { "priceObservation", 1 }, { "isFree", 1 }, { "genres", 1 },
            { "ownedBy.steamId", 1 }, { "ownedBy.epicId", 1 },
            { "partyPlay", 1 }, { "editRevision", 1 },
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
