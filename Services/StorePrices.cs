using System.Text.Json;
using MongoDB.Driver;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

internal sealed partial class StorePrices(IMongoClient mongo, IgdbClient igdb, IConfiguration config,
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
            .Include(g => g.SteamIgdbStatus).Include(g => g.SteamIgdbConflictAt).Include(g => g.ItadProducts)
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
            var discovered = new Dictionary<GameDetails, (IgdbGame Match, IgdbDiscovery? Discovery)>();
            var products = new Dictionary<GameDetails, PriceProductState>();
            bool Replaced(GameDetails game) => products.GetValueOrDefault(game)?.Replaced == true;
            // Human-entered links never supply product IDs to automated price lookups.
            foreach (var game in batch) game.Storefronts = Storefront.ProviderLinks(game);
            var discoveryFailed = false;
            // Editions can share an IGDB ID but have independent refresh times.
            // Deduplicate the request without widening which editions it updates.
            var due = batch.Where(g => g.IgdbId > 0 && (prices is null ? g.Appid is not > 0 :
                (g.StorefrontsCheckedAt == null || g.StorefrontsCheckedAt < discoveryCutoff) &&
                (g.SteamIgdbConflictAt == null || g.SteamIgdbConflictAt < discoveryCutoff))).ToHashSet();
            if (igdb.Enabled && due.Count > 0)
            {
                try
                {
                    Report("IGDB");
                    var ids = due.Select(g => g.IgdbId!.Value).Distinct();
                    var matches = (await igdb.Stores(ids, token)).ToDictionary(match => match.Id);
                    foreach (var game in due)
                    {
                        if (!matches.TryGetValue(game.IgdbId ?? 0, out var match)) continue;
                        var discovery = Discover(game, match, map);
                        discovered.Add(game, (match, discovery));
                        if (discovery == null) continue;
                        if (game.Appid is not > 0) products[game] = PriceProductState.Compare(game, discovery.Listings, map);
                        game.Storefronts = discovery.Listings;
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
            var pending = batch.Where(g => (g.ItadId is null || Replaced(g)) && (g.Appid > 0 ||
                g.Storefronts?.Any(s => map.ById(s.Resolved(map).StoreId)?.PriceLookup == true && s.ProductId != null) == true)).ToArray();
            var resolved = new Dictionary<GameDetails, Guid>();
            foreach (var game in batch)
                if (!Replaced(game) && Guid.TryParse(game.ItadId, out var id)) resolved[game] = id;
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
                        if (shops is not { Length: > 0 } || shops.Any(shop => shop is null)) throw new JsonException();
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
                var matchedId = resolved.TryGetValue(game, out var id);
                var changedId = Replaced(game) &&
                    (!matchedId || !Guid.TryParse(game.ItadId, out var previous) || previous != id);
                if ((game.ItadId is null || changedId) && matchedId)
                    changes.Add(updates.Set(g => g.ItadId, id.ToString()));
                else if (changedId)
                    changes.Add(updates.Unset(g => g.ItadId).Unset(g => g.ItadProducts));
                else if ((lookupFailed && pending.Contains(game)) || (discoveryFailed && due.Contains(game)))
                    failed++;
                if (matchedId && game.Appid is not > 0 && (game.ItadId == null || products.ContainsKey(game)))
                {
                    var evidence = products.GetValueOrDefault(game) ?? PriceProductState.Compare(game, game.Storefronts ?? [], map);
                    if (evidence.Products.Count > 0) changes.Add(updates.Set(g => g.ItadProducts, evidence.Products));
                }
                if ((lookupFailed && pending.Contains(game)) || (discoveryFailed && due.Contains(game)) ||
                    (getPrices && offers is null && resolved.ContainsKey(game))) failures.Add(game.Id.ToString());

                if (prices is not null)
                {
                    if (discovered.TryGetValue(game, out var refresh))
                        changes.Add(DiscoveryUpdate(game, refresh.Match, refresh.Discovery, clock.GetUtcNow().UtcDateTime));
                    if (offers is not null && offers.TryGetValue(game, out var current))
                        changes.Add(updates.Set(g => g.UsPrices, new UsPrices(clock.GetUtcNow().UtcDateTime, false, current)));
                    else if (changedId)
                        changes.Add(updates.Unset(g => g.UsPrices));
                    else if (game.UsPrices is { Stale: false })
                        changes.Add(updates.Set("usPrices.stale", true));
                }
                if (changes.Count == 0) continue;
                var identity = Identity(game);
                if (discovered.ContainsKey(game) || game.Appid is not > 0 && game.ItadId is null)
                    identity &= DiscoveryGuard(game);
                if (prices != null)
                {
                    identity &= filters.Eq("usPrices.checkedAt", game.UsPrices?.CheckedAt);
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
        if (resolved.Count == 0) return [];
        var requested = resolved.Values.ToHashSet();
        var quotes = await Post<Quotes[]>(client, "games/prices/v3?country=US&vouchers=false",
            requested.Select(id => id.ToString()), token);
        var offers = new Dictionary<Guid, StoreOffer[]>();
        var now = clock.GetUtcNow();
        foreach (var quote in quotes)
        {
            if (quote?.Deals is null || quote.Id == Guid.Empty || !requested.Remove(quote.Id))
                throw new JsonException("Invalid or duplicate ITAD price result.");
            offers.Add(quote.Id, Parse(quote.Deals, now, map));
        }
        // Only an explicit deals array confirms a fresh observation. An omitted
        // ID leaves its previous prices stale without invalidating other games.
        return resolved.Where(pair => offers.ContainsKey(pair.Value))
            .ToDictionary(pair => pair.Key, pair => offers[pair.Value]);
    }

    internal static StoreOffer[] Parse(Deal[] deals, DateTimeOffset now, PlatformMap map)
    {
        var offers = new List<StoreOffer>();
        foreach (var deal in deals)
        {
            if (deal is not { Shop.Name.Length: > 0, Price.AmountInt: not null, Regular.AmountInt: not null,
                    Platforms: not null } || deal.Platforms.Any(platform => platform is null))
                throw new JsonException("Incomplete ITAD deal.");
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
