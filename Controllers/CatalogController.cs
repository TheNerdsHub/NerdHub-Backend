using Microsoft.AspNetCore.Authorization;
using NerdHub.Authentication;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/catalog")]
public class CatalogController(IMongoClient client, CatalogChanges changes, SteamStoreRegion region, GameMerges merges,
    UserMappingService mappings, PlatformRegistry platforms) : ControllerBase
{
    [HttpGet("revision")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public object Revision() => new { revision = changes.Revision };

    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    [HttpGet]
    public async Task<ActionResult<PageResult<CatalogCard>>> Get([FromQuery] CatalogQuery query, CancellationToken cancellationToken)
    {
        var includeOwners = await HttpContext.CanReadOwners();
        if (!includeOwners && (query.Owners.Length > 0 || Request.Query.ContainsKey("owner") || Request.Query.ContainsKey("owners")))
            return Unauthorized();
        if (Request.Query.TryGetValue("owner", out var owner))
            query.Owners = [.. query.Owners, .. owner.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!)];
        var filters = Builders<GameDetails>.Filter;
        var state = await merges.Read(cancellationToken);
        var identities = await mappings.ReadIdentitiesAsync(cancellationToken);
        var ownerCount = OwnerCount(identities);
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
                var searchFilter = filters.Regex(game => game.Name, byName) | filters.Regex("searchAliases", byName);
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

        if (query.HasPartyFilters)
        {
            var editions = await _games.Find(filters.Ne(game => game.PartyPlay, null))
                .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Id).Include(game => game.PartyPlay))
                .ToListAsync(cancellationToken);
            if (query.PartyMode == "unverified")
            {
                // Like the review queue, a confirmed profile on any edition marks
                // the whole title as reviewed, including an explicit solo profile.
                var reviewed = editions.Select(game => state.Root(game.Id)).ToHashSet();
                filter &= filters.Nin(game => game.Id, reviewed);
                matchedGroups?.ExceptWith(reviewed);
            }
            else
            {
                var connection = PartyPlay.NormalizeConnection(query.PartyConnection);
                // One confirmed mode on one edition must satisfy every criterion.
                var partyTitles = editions.Where(game => game.PartyPlay is { } profile &&
                    PartyPlanner.Modes(profile).Any(mode =>
                        (query.PartyPlayers is not int players || (players >= mode.MinPlayers && players <= mode.MaxPlayers)) &&
                        (connection == null || mode.Connection == connection) &&
                        (query.PartyMode == null || (mode.Mod == null ? "native" : "modded") == query.PartyMode) &&
                        (!query.PartySingleCopy || mode.SingleCopy) &&
                        (!query.PartyCrossplay || platforms.Current.Distinct(mode.Stores) is { Length: > 1 })))
                    .Select(game => state.Root(game.Id)).ToHashSet();
                filter &= filters.In(game => game.Id, partyTitles);
                if (matchedGroups == null) matchedGroups = partyTitles;
                else matchedGroups.IntersectWith(partyTitles);
            }
        }

        if (query.Genres.Length > 0)
            filter &= filters.In("genres.description", query.Genres);
        if (query.Categories.Length > 0)
            filter &= filters.In("categories.description", query.Categories);
        if (query.Owners.Length > 0)
        {
            var groups = query.Owners.Select(identities.PrimaryId).Distinct(StringComparer.Ordinal)
                .Select(identities.AccountsFor).ToArray();
            if (groups.All(group => group.Length == 1))
                filter &= filters.All("ownedBy.steamId", groups.Select(group => group[0]));
            else
                filter &= filters.And(groups.Select(group => filters.AnyIn("ownedBy.steamId", group)));
        }
        var priced = filters.And(filters.Eq("priceObservation.status", PriceObservation.Priced),
            filters.Eq("priceObservation.country", region.Country), filters.Eq("priceOverview.currency", region.Currency),
            filters.Gte("priceOverview.final", 0m));
        if (query.HideNoPrice)
        {
            var legacyPrice = filters.And(filters.Eq(game => game.PriceObservation, null),
                filters.Eq("priceOverview.currency", region.Currency), filters.Gte("priceOverview.final", 0m),
                filters.Exists("priceOverview.finalFormatted"),
                filters.Nin<string?>("priceOverview.finalFormatted", [null, ""]));
            filter &= filters.Or(filters.Eq(game => game.Appid, null), priced, legacyPrice,
                filters.And(filters.Eq("priceObservation.status", PriceObservation.Free),
                    filters.Eq("priceObservation.country", region.Country)),
                filters.And(filters.Eq(game => game.PriceObservation, null), filters.Eq(game => game.IsFree, true)));
        }

        if (query.OnlyOnSale)
            filter &= priced & filters.Gt("priceOverview.discountPercent", 0);
        if (query.MultiOwner)
            filter &= new BsonDocument("$expr", new BsonDocument("$gte", new BsonArray { ownerCount, 2 }));

        var direction = query.Descending ? -1 : 1;
        var sort = query.Sort switch
        {
            "name" => new BsonDocument("name", direction),
            "appid" => new BsonDocument("appid", direction),
            "playtime" => new BsonDocument("totalPlaytimeMinutes", direction),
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
        var playtimeOrder = query.Sort == "playtime";
        var rows = merges.Catalog(state, matchedGroups, selectedAppId, includePlaytime: playtimeOrder);
        var matching = (priceFilter ? PriceRows(rows) : rows).Match(filter);
        IAggregateFluent<BsonDocument> page;
        if (priceOrder)
        {
            page = (priceFilter ? matching : PriceRows(matching))
                .Project<BsonDocument>(CardFields(ownerCount, includeOwners)).Sort(sort)
                .Skip(skip).Limit(CatalogQuery.PageSize + 1);
        }
        else
        {
            var ordered = sort.Contains("ownerCount")
                ? matching.AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("ownerCount", ownerCount)))
                : matching;
            if (playtimeOrder)
            {
                var minutes = new BsonDocument("$ifNull", new BsonArray { "$mergedPlaytime", GameMerges.EditionPlaytime() });
                var clamped = new BsonDocument("$min", new BsonArray
                    { int.MaxValue, new BsonDocument("$max", new BsonArray { 0, minutes }) });
                ordered = ordered.AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("totalPlaytimeMinutes", clamped)));
            }
            var window = ordered.Sort(sort).Skip(skip).Limit(CatalogQuery.PageSize + 1);
            page = (priceFilter ? window : PriceRows(window)).Project<BsonDocument>(CardFields(ownerCount, includeOwners));
        }
        var results = await page.As<CatalogCard>().ToListAsync(cancellationToken);
        foreach (var card in results) identities.Collapse(card.OwnedBy);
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
            unfiltered = priceFilter || combinedFilter || query.HasPartyFilters || !string.IsNullOrWhiteSpace(query.Search)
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
        var identities = await mappings.ReadIdentitiesAsync(cancellationToken);
        var results = await PriceRows(merges.Catalog(state))
            .AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("headerImage", GameFieldSync.HeaderUrl)))
            .Match(filter.Exists(game => game.HeaderImage) & filter.Nin(game => game.HeaderImage, [null, ""]))
            .Project<BsonDocument>(CardFields(OwnerCount(identities), await HttpContext.CanReadOwners()))
            .Sort(new BsonDocument { { "featuredScore", -1 }, { "_id", 1 } })
            .Limit(4)
            .As<CatalogCard>()
            .ToListAsync(cancellationToken);
        foreach (var card in results) identities.Collapse(card.OwnedBy);
        EnforceRegion(results);
        return results;
    }

    private void EnforceRegion(List<CatalogCard> cards)
    {
        foreach (var card in cards)
        {
            card.PartyPlay = card.PartyPlay?.Normalized(platforms.Current);
            if (card.PriceStore != null) card.PriceStore = platforms.Current.StoreName(card.PriceStore);
            var observation = card.PriceObservation;
            var (status, price) = GameOffers.DisplayPrice(observation, card.PriceOverview, card.IsFree, region);
            card.PriceOverview = price;
            if (observation != null && observation.Status != status)
                card.PriceObservation = observation with { Status = status };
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

    [Authorize(Policy = Access.Member)]
    [HttpGet("owners")]
    public async Task<object> Owners(CancellationToken token)
    {
        return (await mappings.ReadIdentitiesAsync(token)).Members.Select(mapping =>
            new { mapping.SteamId, username = string.IsNullOrWhiteSpace(mapping.Nickname) ? mapping.Username : mapping.Nickname });
    }

    [HttpGet("filters")]
    public async Task<object> Filters(CancellationToken cancellationToken)
    {
        var facets = await changes.Read("catalog-facets", async () =>
        {
            var genres = await DistinctValues("genres.description", cancellationToken);
            var categories = await DistinctValues("categories.description", cancellationToken);
            return new { genres, categories };
        });
        if (!await HttpContext.CanReadOwners()) return facets;
        var owners = await changes.Read("catalog-owner-facets", async () =>
        {
            var identities = await mappings.ReadIdentitiesAsync(cancellationToken);
            return (await DistinctValues("ownedBy.steamId", cancellationToken)).Select(identities.PrimaryId)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        });
        return new { facets.genres, facets.categories, owners };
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

    private static BsonDocument OwnerCount(SteamAccountIdentities identities) => new("$add", new BsonArray
    {
        SteamOwnerCount(identities),
        new BsonDocument("$cond", new BsonArray
            { new BsonDocument("$isArray", "$manualOwnerNames"), ArraySize("$manualOwnerNames"), ArraySize("$manualOwners") })
    });

    private static BsonDocument SteamOwnerCount(SteamAccountIdentities identities)
    {
        const string ownerIds = "$ownedBy.steamId";
        var alternates = new BsonDocument(identities.Mappings.Where(account => account.AlternateOf != null)
            .Select(account => new BsonElement(account.SteamId, account.AlternateOf!)));
        if (alternates.ElementCount == 0) return ArraySize(ownerIds);

        var primaryIds = new BsonDocument("$map", new BsonDocument
        {
            { "input", new BsonDocument("$cond", new BsonArray { new BsonDocument("$isArray", ownerIds), ownerIds, new BsonArray() }) },
            { "in", new BsonDocument("$ifNull", new BsonArray
                {
                    new BsonDocument("$getField", new BsonDocument
                    {
                        { "input", LibraryGame.Literal(alternates) },
                        { "field", new BsonDocument("$cond", new BsonArray
                            { new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$$this"), "string" }), "$$this", "" }) }
                    }),
                    "$$this"
                }) }
        });
        return new BsonDocument("$size", new BsonDocument("$setUnion", new BsonArray { primaryIds, new BsonArray() }));
    }

    private static BsonDocument ArraySize(string field) => new("$cond", new BsonArray
    {
        new BsonDocument("$isArray", field), new BsonDocument("$size", field), 0
    });

    private BsonDocument CardFields(BsonDocument ownerCount, bool includeOwners)
    {
        var priced = new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { "$priceObservation.status", PriceObservation.Priced }),
            new BsonDocument("$eq", new BsonArray { "$priceObservation.country", region.Country }),
            new BsonDocument("$eq", new BsonArray { "$priceOverview.currency", region.Currency }),
            new BsonDocument("$gte", new BsonArray { "$priceOverview.final", 0 })
        });
        var free = new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { "$priceObservation.status", PriceObservation.Free }),
            new BsonDocument("$eq", new BsonArray { "$priceObservation.country", region.Country })
        });
        var discount = new BsonDocument("$cond", new BsonArray { priced, "$priceOverview.discountPercent", 0 });
        var fields = new BsonDocument
        {
            { "appid", 1 }, { "name", 1 }, { "shortDescription", 1 }, { "headerImage", GameFieldSync.HeaderUrl },
            { "platformName", 1 }, { "librarySource", 1 },
            { "mergedAppIds", "$variants.appid" }, { "editionCount", ArraySize("$variants") },
            { "matchedAppId", 1 }, { "priceExpiry", 1 }, { "priceStore", 1 }, { "priceOverview", 1 }, { "priceObservation", 1 }, { "isFree", 1 }, { "genres", 1 },
            { "partyPlay", 1 }, { "editRevision", 1 },
            { "ownerCount", ownerCount },
            { "priceMissing", new BsonDocument("$cond", new BsonArray
                { new BsonDocument("$or", new BsonArray { priced, free }), 0, 1 }) },
            { "comparablePrice", new BsonDocument("$cond", new BsonArray { priced, "$priceOverview.final", 0 }) },
            { "comparableDiscount", discount },
            { "featuredScore", new BsonDocument("$add", new BsonArray { ownerCount,
                new BsonDocument("$cond", new BsonArray { new BsonDocument("$gt", new BsonArray { discount, 0 }), 100, 0 }) }) },
            { "LastModifiedTime", 1 }
        };
        if (includeOwners)
        {
            fields.Add("manualOwnerNames", LibraryGame.IfMissing("manualOwnerNames", "$manualOwners.name"));
            fields.Add("ownedBy.steamId", 1);
            fields.Add("ownedBy.epicId", 1);
        }
        return fields;
    }
}
