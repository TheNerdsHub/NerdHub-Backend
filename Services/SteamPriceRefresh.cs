using System.Text.Json;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

internal sealed class SteamPriceRefresh(IMongoClient mongo, SteamService steam, SteamHttp http, StorePrices stores,
    IProgressTracker progress, IHttpClientFactory clients, SteamStoreRegion region, TimeProvider clock,
    ILogger<SteamPriceRefresh> logger)
{
    private static readonly FilterDefinitionBuilder<GameDetails> Filter = Builders<GameDetails>.Filter;
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    internal async Task<UpdateGamePricesResult> Run(UpdateJob job, CancellationToken token)
    {
        var result = new UpdateGamePricesResult();
        var blocked = await steam.GetBlacklistAsync(token);
        var filter = Filter.Gt(game => game.Appid, 0);
        if (job.AppIds != null) filter &= Filter.In(game => game.Appid, job.AppIds.Select(id => (int?)id));
        var total = checked((int)await _games.CountDocumentsAsync(filter, cancellationToken: token));
        var query = _games.Find(filter).SortBy(game => game.Appid)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                .Include(game => game.IsFree).Include(game => game.PriceOverview).Include(game => game.PriceObservation));
        using var client = clients.CreateClient("steam");
        Report();
        await foreach (var rows in query.Read(job.BatchSize, token))
        {
            var batch = rows.Where(game => !blocked.Contains(game.Appid!.Value)).ToArray();
            foreach (var app in rows.Select(game => game.Appid!.Value).Where(blocked.Contains))
            {
                result.SkippedDueToBlacklist.Add(app);
                result.SkippedAppIds.Add(app);
            }
            if (batch.Length > 0)
            {
                result.SteamBatches++;
                using var data = await Fetch(client, batch, job.Id, token);
                if (data?.RootElement.ValueKind != JsonValueKind.Object) result.FailedBatchCount++;
                await SaveBatch(batch, data, result, token);
            }
            result.TotalGamesCount += rows.Length;
            Report();
        }
        result.UpdatedGamesCount = result.UpdatedAppIds.Count;
        result.SkippedGamesCount = result.SkippedAppIds.Count + result.ConflictedAppIds.Count;
        result.FailedGamesCount = result.FailedAppIds.Count;
        await stores.Refresh(job, result, blocked, progress, token);
        return result;

        void Report()
        {
            var processed = result.TotalGamesCount;
            progress.SetProgress(job.Id, Math.Min(65, 65 * processed / Math.Max(1, total)), "Steam prices",
                $"Processed {processed} of {total} games.", processed, total, "Steam");
        }
    }

    private async Task<JsonDocument?> Fetch(HttpClient client, GameDetails[] batch, string operation, CancellationToken token)
    {
        var ids = string.Join(",", batch.Select(game => game.Appid));
        var url = $"https://store.steampowered.com/api/appdetails?appids={ids}&filters=price_overview&cc={region.Country}";
        try { return JsonDocument.Parse(await http.GetAsync(client, url, operation, token)); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not retrieve a Steam price batch of {Count} games.", batch.Length);
            return null;
        }
    }

    private sealed record Outcome(int AppId, string Status, bool Failed, bool LookupFailed, bool Changed);

    internal async Task SaveBatch(GameDetails[] batch, JsonDocument? data, UpdateGamePricesResult result, CancellationToken token)
    {
        var writes = new List<WriteModel<GameDetails>>();
        var outcomes = new List<Outcome>();
        var marker = Guid.NewGuid().ToString("N");
        foreach (var existing in batch)
        {
            var id = existing.Appid!.Value;
            var (price, status) = data is null ? (null, PriceObservation.Failed) :
                SteamPrices.Read(data.RootElement, id, existing.IsFree == true, region.Currency);
            var failed = status == PriceObservation.Failed;
            var lookupFailed = failed && data != null && SteamPrices.StoreLookupFailed(data.RootElement, id);
            if (failed && existing.PriceOverview != null) status = PriceObservation.Stale;
            var checkedAt = clock.GetUtcNow().UtcDateTime;
            var observation = new PriceObservation(status, failed ? existing.PriceObservation?.Country : region.Country,
                checkedAt, failed ? existing.PriceObservation?.ObservedAt : checkedAt);
            // A validated price (even at 100% off) supersedes a previous free-to-play
            // flag. Otherwise a later empty reply would resurrect the old free status.
            var markPaid = status == PriceObservation.Priced && existing.IsFree != false;
            var changed = markPaid || existing.PriceObservation?.Status != status || existing.PriceObservation?.Country != observation.Country
                || (!failed && !SamePrice(existing.PriceOverview, price));
            var update = Builders<GameDetails>.Update.Set(game => game.PriceObservation, observation)
                .Set("priceWriteId", marker);
            if (!failed) update = update.Set(game => game.PriceOverview, price);
            if (markPaid) update = update.Set(game => game.IsFree, false);
            if (changed) update = update.Set(game => game.LastModifiedTime, checkedAt.ToString("o"));
            var match = Filter.Eq(game => game.Id, existing.Id) & Filter.Eq(game => game.Appid, id) &
                (existing.PriceObservation == null ? Filter.Eq(game => game.PriceObservation, null)
                    : Filter.Eq("priceObservation.checkedAt", existing.PriceObservation.CheckedAt));
            writes.Add(new UpdateOneModel<GameDetails>(match, update));
            outcomes.Add(new(id, status, failed, lookupFailed, changed));
        }

        result.AttemptedWrites += writes.Count;
        var allSaved = false;
        var batchError = false;
        token.ThrowIfCancellationRequested();
        try
        {
            var saved = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
            allSaved = saved.MatchedCount == writes.Count;
        }
        catch (MongoException error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Reconciling an incomplete price batch");
            result.FailedWriteBatches++;
            batchError = true;
        }
        // BulkWrite only returns aggregate match counts. Re-read the batch marker
        // on conflicts or lost acknowledgements to identify exactly which IDs won.
        HashSet<int>? confirmed = null;
        if (!allSaved)
        {
            var read = Filter.In(game => game.Id, batch.Select(row => row.Id)) & Filter.Eq("priceWriteId", marker);
            confirmed = (await _games.Find(read).Project(game => game.Appid).ToListAsync(token)).OfType<int>().ToHashSet();
        }
        foreach (var item in outcomes)
        {
            if (confirmed != null && !confirmed.Contains(item.AppId))
            {
                (batchError ? result.FailedAppIds : result.ConflictedAppIds).Add(item.AppId);
                continue;
            }
            result.ConfirmedWrites++;
            if (item.Failed)
            {
                result.FailedAppIds.Add(item.AppId);
                if (item.LookupFailed) result.StoreLookupFailures.Add(item.AppId);
                continue;
            }
            if (item.Status == PriceObservation.Free) result.FreeGamesCount++;
            if (item.Status == PriceObservation.Unavailable) result.UnavailableGamesCount++;
            (item.Changed ? result.UpdatedAppIds : result.SkippedAppIds).Add(item.AppId);
        }
    }

    private static bool SamePrice(PriceOverview? first, PriceOverview? second) =>
        first is null ? second is null : second is not null && first.Currency == second.Currency &&
        first.Initial == second.Initial && first.Final == second.Final &&
        first.DiscountPercent == second.DiscountPercent &&
        first.InitialFormatted == second.InitialFormatted && first.FinalFormatted == second.FinalFormatted;
}
