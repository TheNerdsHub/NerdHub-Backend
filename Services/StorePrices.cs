using System.Text.Json;
using MongoDB.Driver;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

internal sealed class StorePrices(IMongoClient mongo, IgdbClient igdb, IConfiguration config,
    IHttpClientFactory clients, TimeProvider clock, ILogger<StorePrices> logger, PlatformRegistry platforms)
{
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly string? _key = config["Itad:ApiKey"];

    internal Task<ItadBackfillResult> Backfill(string operationId, HashSet<int> blocked, IProgressTracker progress,
        CancellationToken token, string[]? gameIds = null) =>
        Run(operationId, blocked, null, progress, token, gameIds);

    internal Task Refresh(UpdateJob job, UpdateGamePricesResult result, HashSet<int> blocked,
        IProgressTracker progress, CancellationToken token) =>
        Run(job.Id, blocked, result, progress, token, job.GameIds, job.AppIds);

    private async Task<ItadBackfillResult> Run(string operationId, HashSet<int> blocked, UpdateGamePricesResult? prices,
        IProgressTracker progress, CancellationToken token, string[]? gameIds, List<int>? appIds = null)
    {
        var map = platforms.Current;
        var filters = Builders<GameDetails>.Filter;
        var candidates = prices is null ? filters.Eq(g => g.ItadId, null) : filters.Empty;
        if (gameIds != null)
        {
            var selected = filters.In(g => g.Id, gameIds.Select(ObjectId.Parse));
            if (appIds?.Count > 0) selected |= filters.In(g => g.Appid, appIds.Select(id => (int?)id));
            candidates &= selected;
        }
        var projection = Builders<GameDetails>.Projection.Include(g => g.Appid).Include(g => g.IgdbId)
            .Include(g => g.Storefronts).Include(g => g.StorefrontsCheckedAt).Include(g => g.ItadId)
            .Include(g => g.ManualFields).Include("providerDefaults.storefronts");
        if (prices is not null) projection = projection.Include("usPrices.checkedAt").Include("usPrices.stale");
        var total = checked((int)await _games.CountDocumentsAsync(candidates, cancellationToken: token));
        var games = _games.Find(candidates).SortBy(g => g.Id).Project<GameDetails>(projection);
        var discoveryCutoff = clock.GetUtcNow().UtcDateTime.AddDays(-7);
        using var client = clients.CreateClient("itad");
        var getPrices = prices is not null && !string.IsNullOrWhiteSpace(_key);
        if (getPrices) client.DefaultRequestHeaders.Add("ITAD-API-Key", _key);
        Shop[]? shops = null;
        var stopped = false;
        var matched = 0;
        var failed = 0;
        var skipped = 0;
        var done = 0;
        var failures = new HashSet<string>();
        void Report(string provider)
        {
            var scale = prices == null ? 99 : 34;
            progress.SetProgress(operationId, (prices == null ? 0 : 65) + Math.Min(scale, scale * done / Math.Max(1, total)),
                prices == null ? "Matching store IDs" : "Storefronts and prices",
                $"Checked {done} of {total} games.", done, total, provider);
        }

        Report("IsThereAnyDeal");
        await foreach (var rows in games.Read(200, token))
        {
            var batch = rows.Where(g => !blocked.Contains(g.Appid ?? 0)).ToArray();
            skipped += rows.Length - batch.Length;
            done += rows.Length - batch.Length;
            if (batch.Length == 0) continue;
            var writes = new List<WriteModel<GameDetails>>();
            var updates = Builders<GameDetails>.Update;
            var discovered = new HashSet<GameDetails>();
            // Human-entered links never supply product IDs to automated price lookups.
            foreach (var game in batch.Where(g => g.ManualFields?.Contains("storefronts") == true))
                game.Storefronts = game.ProviderDefaults?.GetValue("storefronts", BsonNull.Value) is BsonArray stores
                    ? stores.Select(value => MongoDB.Bson.Serialization.BsonSerializer.Deserialize<Storefront>(
                        value.AsBsonDocument)).ToArray() : null;
            var discoveryFailed = false;
            var ids = batch.Where(g => g.IgdbId > 0 && (prices is null ? g.Appid is not > 0 :
                g.StorefrontsCheckedAt == null || g.StorefrontsCheckedAt < discoveryCutoff))
                .Select(g => g.IgdbId!.Value).Distinct().ToArray();
            if (igdb.Enabled && ids.Length > 0)
            {
                try
                {
                    Report("IGDB");
                    var matches = (await igdb.Stores(ids, token)).ToDictionary(match => match.Id);
                    foreach (var game in batch)
                    {
                        if (!matches.TryGetValue(game.IgdbId ?? 0, out var match)) continue;
                        game.Storefronts = match.Listings(map);
                        // Backfill existing editions during the normal batched IGDB lookup.
                        game.IgdbType = match.GameType?.Type;
                        game.IgdbParentId = match.ParentId;
                        discovered.Add(game);
                    }
                }
                catch (IgdbUnavailableException error)
                {
                    logger.LogWarning("Store discovery failed. {Message}", error.Message);
                    discoveryFailed = true;
                    if (prices is not null) prices.StoreBatchFailures++;
                }
            }

            Report("IsThereAnyDeal");
            var pending = batch.Where(g => g.ItadId is null && (g.Appid > 0 ||
                g.Storefronts?.Any(s => map.ById(s.Resolved(map).StoreId)?.PriceLookup == true && s.ProductId != null) == true)).ToArray();
            var resolved = new Dictionary<GameDetails, Guid>();
            foreach (var game in batch)
                if (Guid.TryParse(game.ItadId, out var id)) resolved[game] = id;
            var lookupFailed = stopped;
            Dictionary<GameDetails, StoreOffer[]>? offers = null;
            if (!stopped)
            {
                try
                {
                    if (pending.Length > 0)
                    {
                        lookupFailed = true;
                        shops ??= await client.GetFromJsonAsync<Shop[]>("service/shops/v1?country=US", token);
                        if (shops is not { Length: > 0 }) throw new JsonException();
                        foreach (var pair in await Resolve(client, pending, shops, blocked, map, token))
                            resolved.Add(pair.Key, pair.Value);
                        lookupFailed = false;
                    }
                    if (getPrices) offers = await Fetch(client, resolved, map, token);
                }
                catch (Exception error) when (error is HttpRequestException or JsonException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    stopped = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests
                        or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden };
                    logger.LogWarning("IsThereAnyDeal request failed. {Reason}", error.Message);
                }
            }
            if (prices is not null && ((lookupFailed && pending.Length > 0) ||
                (getPrices && offers is null && resolved.Count > 0))) prices.StoreBatchFailures++;
            var marker = Guid.NewGuid().ToString("N");
            var targets = new List<ObjectId>();
            foreach (var game in batch)
            {
                var changes = new List<UpdateDefinition<GameDetails>>();
                if (game.ItadId is null && resolved.TryGetValue(game, out var id))
                    changes.Add(updates.Set(g => g.ItadId, id.ToString()));
                else if ((lookupFailed && pending.Contains(game)) || (discoveryFailed && ids.Contains(game.IgdbId ?? 0)))
                    failed++;
                if ((lookupFailed && pending.Contains(game)) || (discoveryFailed && ids.Contains(game.IgdbId ?? 0)) ||
                    (getPrices && offers is null && resolved.ContainsKey(game))) failures.Add(game.Id.ToString());

                if (prices is not null)
                {
                    if (discovered.Contains(game))
                    {
                        var field = game.ManualFields?.Contains("storefronts") == true
                            ? "providerDefaults.storefronts" : "storefronts";
                        changes.Add(updates.Set(field, game.Storefronts).Set("fieldSources.storefronts", "IGDB")
                            .Set(g => g.StorefrontsCheckedAt, clock.GetUtcNow().UtcDateTime));
                        changes.Add(game.IgdbType is { Length: > 0 } type
                            ? updates.Set(g => g.IgdbType, type) : updates.Unset(g => g.IgdbType));
                        changes.Add(game.IgdbParentId.HasValue
                            ? updates.Set(g => g.IgdbParentId, game.IgdbParentId) : updates.Unset(g => g.IgdbParentId));
                    }
                    if (offers is not null && offers.TryGetValue(game, out var current))
                        changes.Add(updates.Set(g => g.UsPrices, new UsPrices(clock.GetUtcNow().UtcDateTime, false, current)));
                    else if (game.UsPrices is { Stale: false })
                        changes.Add(updates.Set("usPrices.stale", true));
                }
                if (changes.Count == 0) continue;
                var identity = Identity(game);
                if (prices != null)
                {
                    identity &= filters.Eq("usPrices.checkedAt", game.UsPrices?.CheckedAt);
                    if (discovered.Contains(game))
                    {
                        var manual = filters.AnyEq(g => g.ManualFields, "storefronts");
                        identity &= game.ManualFields?.Contains("storefronts") == true ? manual : !manual;
                    }
                    changes.Add(updates.Set("storeWriteId", marker));
                }
                writes.Add(new UpdateOneModel<GameDetails>(identity, updates.Combine(changes)));
                targets.Add(game.Id);
            }
            if (writes.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (prices is not null) prices.StoreAttemptedWrites += writes.Count;
                try
                {
                    var saved = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                    if (prices is null)
                    {
                        matched += (int)saved.MatchedCount;
                        skipped += writes.Count - (int)saved.MatchedCount;
                    }
                    else
                    {
                        prices.StoreConfirmedWrites += (int)saved.MatchedCount;
                        prices.StoreConflicts += writes.Count - (int)saved.MatchedCount;
                        if (saved.MatchedCount != writes.Count)
                        {
                            var missing = await _games.Find(filters.In(g => g.Id, targets) & filters.Ne("storeWriteId", marker))
                                .Project(g => g.Id).ToListAsync(token);
                            failures.UnionWith(missing.Select(id => id.ToString()));
                        }
                    }
                }
                catch (MongoException error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Could not confirm the storefront batch");
                    failures.UnionWith(targets.Select(id => id.ToString()));
                    if (prices != null) prices.StoreBatchFailures++;
                    else failed += writes.Count;
                }
            }
            done += batch.Length;
            Report("IsThereAnyDeal");
        }
        if (prices is not null)
        {
            prices.StoreGamesChecked = done;
            prices.FailedGameIds = [.. failures];
        }
        return new(done, matched, Math.Max(0, done - matched - failed - skipped), skipped, failed,
            failures.Count > 0 ? [.. failures] : null);
    }

    private static FilterDefinition<GameDetails> Identity(GameDetails game) =>
        Builders<GameDetails>.Filter.Where(g => g.Id == game.Id && g.Appid == game.Appid &&
            g.IgdbId == game.IgdbId && g.ItadId == game.ItadId);

    internal sealed record Shop(int Id, string Title);
    internal sealed record Money(int? AmountInt, string Currency);
    internal sealed record Label(string Name);
    internal sealed record Deal(Label? Shop, Money? Price, Money? Regular, int Cut, Label[]? Platforms,
        DateTimeOffset? Expiry, string? Url);
    private sealed record Quotes(Guid Id, Deal[]? Deals);

    private static async Task<T> Post<T>(HttpClient client, string path, IEnumerable<string> ids, CancellationToken token)
        where T : class
    {
        using var response = await client.PostAsJsonAsync(path, ids, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(token) ?? throw new JsonException();
    }

    internal static async Task<Dictionary<GameDetails, Guid>> Resolve(HttpClient client, GameDetails[] games,
        Shop[] shops, HashSet<int> blocked, PlatformMap map, CancellationToken token)
    {
        var resolved = new Dictionary<GameDetails, Guid>();
        var conflicts = new HashSet<GameDetails>();
        foreach (var shop in shops.Select(s => (s.Id, Store: map.Resolve(s.Title, "store")))
                     .Where(s => s.Store is { PriceLookup: true, Retired: false }).OrderBy(s => s.Store!.Order))
        {
            var products = new Dictionary<GameDetails, string>();
            foreach (var game in games)
            {
                var store = shop.Store!.Id;
                var ids = game.Storefronts?.Where(s => s.Resolved(map).StoreId == store && s.ProductId != null)
                    .Select(s => s.ProductId!).Distinct().ToArray();
                var product = ids is { Length: 1 } ? ids[0] : null;
                if (game.Appid > 0)
                {
                    if (store != "steam") continue;
                    product = game.Appid.ToString();
                }
                if (product is null) continue;
                if (store == "steam")
                {
                    if (!int.TryParse(product, out var app) || app <= 0 || blocked.Contains(app)) continue;
                    product = $"app/{app}";
                }
                products[game] = product;
            }
            if (products.Count == 0) continue;
            var idsByProduct = await Post<Dictionary<string, Guid?>>(client, $"lookup/id/shop/{shop.Id}/v1", products.Values.Distinct(), token);
            foreach (var (game, product) in products)
            {
                if (idsByProduct.GetValueOrDefault(product) is not Guid id || id == Guid.Empty) continue;
                if (resolved.TryGetValue(game, out var previous) && previous != id) conflicts.Add(game);
                resolved[game] = id;
            }
        }
        foreach (var game in conflicts) resolved.Remove(game);
        return resolved;
    }

    internal async Task<Dictionary<GameDetails, StoreOffer[]>> Fetch(HttpClient client,
        Dictionary<GameDetails, Guid> resolved, PlatformMap map, CancellationToken token)
    {
        var quotes = resolved.Count == 0 ? [] : await Post<Quotes[]>(client,
            "games/prices/v3?country=US&vouchers=false", resolved.Values.Distinct().Select(id => id.ToString()), token);
        var offers = quotes.ToDictionary(q => q.Id, q => Parse(q.Deals ?? throw new JsonException(), clock.GetUtcNow(), map));
        return resolved.ToDictionary(pair => pair.Key, pair => offers.GetValueOrDefault(pair.Value) ?? []);
    }

    internal static StoreOffer[] Parse(Deal[] deals, DateTimeOffset now, PlatformMap map)
    {
        var offers = new List<StoreOffer>();
        foreach (var deal in deals)
        {
            if (deal.Expiry <= now || deal.Price is not { Currency: "USD", AmountInt: >= 0 } price ||
                deal.Regular is not { Currency: "USD", AmountInt: >= 0 } regular || deal.Cut is < 0 or > 100 ||
                deal.Platforms?.Select(p => map.PricePlatform(p.Name)).FirstOrDefault(p => p != null) is not { } supported) continue;
            var store = Storefront.Create(map, deal.Shop?.Name, supported.Name, null, deal.Url, true);
            if (store is null) continue;
            offers.Add(new(store, new PriceOverview
            {
                Currency = "USD", Initial = regular.AmountInt.Value, Final = price.AmountInt.Value, DiscountPercent = deal.Cut,
                InitialFormatted = PriceConversion.FormatUsd(regular.AmountInt.Value), FinalFormatted = PriceConversion.FormatUsd(price.AmountInt.Value)
            }, deal.Expiry?.UtcDateTime));
        }
        return offers.OrderBy(o => o.Price.Final).ThenBy(o => o.Store.Priority).ThenBy(o => o.Store.Name)
            .DistinctBy(o => o.Store.StoreId ?? o.Store.Name).ToArray();
    }
}

internal sealed record ItadBackfillResult(int Checked, int Matched, int Unmatched, int Skipped, int Failed, string[]? FailedGameIds = null);
