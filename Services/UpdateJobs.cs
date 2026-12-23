using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

public sealed class UpdateJobs(
    IMongoClient client,
    IServiceScopeFactory scopes,
    IProgressTracker progress,
    ILogger<UpdateJobs> logger) : BackgroundService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(6);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly IMongoCollection<UpdateJob> _jobs =
        client.GetDatabase("NH-Games").GetCollection<UpdateJob>("updateJobs");

    public async Task<string> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            job.Kind, job.SteamIds, job.OverrideExisting, job.AppIds, job.BatchSize
        });
        job.ActiveKey = Convert.ToHexString(SHA256.HashData(payload));
        try
        {
            await _jobs.InsertOneAsync(job, cancellationToken: cancellationToken);
            return job.Id;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await GetAsync(job.Id, cancellationToken);
            if (existing is not null) return existing.Id;
            var active = await _jobs.Find(entry => entry.ActiveKey == job.ActiveKey).FirstOrDefaultAsync(cancellationToken);
            if (active is not null) return active.Id;
            await _jobs.InsertOneAsync(job, cancellationToken: cancellationToken);
            return job.Id;
        }
    }

    public Task<UpdateJob?> GetAsync(string id, CancellationToken cancellationToken) =>
        _jobs.Find(job => job.Id == id).FirstOrDefaultAsync(cancellationToken)!;

    internal async Task<Dictionary<string, UpdateJob>> GetManyAsync(IEnumerable<string> ids, CancellationToken token) =>
        (await _jobs.Find(Builders<UpdateJob>.Filter.In(job => job.Id, ids)).ToListAsync(token))
            .ToDictionary(job => job.Id);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var fields = Builders<UpdateJob>.Update;
        var options = new FindOneAndUpdateOptions<UpdateJob>
        {
            ReturnDocument = ReturnDocument.After,
            Sort = Builders<UpdateJob>.Sort.Ascending(job => job.QueuedAt)
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var job = await _jobs.FindOneAndUpdateAsync(
                    candidate => candidate.ExpiresAt == null &&
                        (candidate.LeaseUntil == null || candidate.LeaseUntil < now),
                    fields.Set(candidate => candidate.LeaseUntil, now + LeaseDuration)
                        .Set(candidate => candidate.Progress,
                            new ProgressInfo { Phase = "Starting", Message = "Starting update." }),
                    options, stoppingToken);

                if (job is null)
                    await Task.Delay(PollInterval, stoppingToken);
                else
                    await ProcessAsync(job, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not process NerdHub update jobs.");
                await Task.Delay(PollInterval, stoppingToken);
            }
        }
    }

    private async Task ProcessAsync(UpdateJob job, CancellationToken stoppingToken)
    {
        var fields = Builders<UpdateJob>.Update;
        progress.SetProgress(job.Id, 0, "Starting", "Starting update.");
        await using var scope = scopes.CreateAsyncScope();
        var work = RunAsync(scope.ServiceProvider, job, stoppingToken);
        var lease = job.LeaseUntil;

        async Task SaveAsync(UpdateDefinition<UpdateJob> update)
        {
            await _jobs.UpdateOneAsync(candidate => candidate.Id == job.Id && candidate.LeaseUntil == lease,
                update, cancellationToken: stoppingToken);
        }

        // Keep a restart-safe progress snapshot and extend the worker's lease while the
        // existing Steam services work. Only the final write exposes terminal status.
        while (!work.IsCompleted && !stoppingToken.IsCancellationRequested)
        {
            if (await Task.WhenAny(work, Task.Delay(PollInterval, stoppingToken)) == work)
                break;
            if (stoppingToken.IsCancellationRequested) break;

            var nextLease = DateTime.UtcNow + LeaseDuration;
            var update = fields.Set(candidate => candidate.LeaseUntil, nextLease);
            if (progress.TryGetProgress(job.Id, out var current) && current!.Progress < 100)
                update = update.Set(candidate => candidate.Progress, current);
            try
            {
                await SaveAsync(update);
                lease = nextLease;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not checkpoint update {JobId}.", job.Id);
            }
        }

        if (stoppingToken.IsCancellationRequested)
        {
            // Retain the DI scope until in-flight work completes or the host exits.
            try { await work; }
            catch (Exception exception) { logger.LogWarning(exception, "Update {JobId} stopped.", job.Id); }
            return;
        }

        ProgressInfo completion;
        string resultJson;
        try
        {
            var result = await work;
            resultJson = JsonSerializer.Serialize(result, JsonDefaults.CreateResponseOptions());
            var phase = CompletionPhase(result);
            completion = new ProgressInfo { Progress = 100, Phase = phase, Message = phase switch
            {
                "Failed" => "The update could not refresh any of the affected records.",
                "Partial" => "Update completed with some failed or inaccessible records.",
                _ => "Update completed."
            } };
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Update {JobId} failed.", job.Id);
            completion = new ProgressInfo { Progress = 100, Phase = "Failed", Message = "Update failed." };
            resultJson = """{"error":"The update failed. Check the app logs."}""";
        }

        await SaveAsync(fields.Set(candidate => candidate.Progress, completion)
            .Set(candidate => candidate.ResultJson, resultJson)
            .Set(candidate => candidate.ExpiresAt, DateTime.UtcNow + Retention)
            .Set(candidate => candidate.LeaseUntil, null)
            .Unset(candidate => candidate.ActiveKey));
    }

    private static string CompletionPhase(object result)
    {
        return result switch
        {
            UpdateOwnedGamesResult owned when owned.FailedGamesCount + owned.FailedLibraries.Count + owned.InaccessibleLibraries.Count > 0 =>
                owned.UpdatedGamesCount + owned.SkippedGamesCount + owned.EmptyLibraries.Count > 0 ? "Partial" : "Failed",
            UpdateGamePricesResult prices when prices.FailedGamesCount > 0 =>
                prices.FailedGamesCount < prices.TotalGamesCount ? "Partial" : "Failed",
            UpdateGamePricesResult { StoreBatchFailures: > 0 } => "Partial",
            WishlistSyncResult wishlists when wishlists.Unavailable + wishlists.Failed > 0 =>
                wishlists.Synced > 0 ? "Partial" : "Failed",
            ItadBackfillResult { Failed: > 0 } backfill => backfill.Failed == backfill.Checked ? "Failed" : "Partial",
            SteamMatchReviewResult review when review.Failed > 0 =>
                review.Failed == review.Checked ? "Failed" : "Partial",
            _ => "Completed"
        };
    }

    private static async Task<object> RunAsync(IServiceProvider services, UpdateJob job, CancellationToken token)
    {
        if (job.Kind == UpdateJobKind.Wishlists)
            return await services.GetRequiredService<SteamSocialService>().SyncWishlistsAsync(job.Id, token);
        if (job.Kind == UpdateJobKind.SteamMatchReview)
            return await services.GetRequiredService<SteamMatchReview>().Scan(job.Id, token);

        var steam = services.GetRequiredService<SteamService>();
        if (job.Kind == UpdateJobKind.ItadBackfill)
            return await services.GetRequiredService<StorePrices>().Backfill(job.Id, await steam.GetBlacklistAsync(token),
                services.GetRequiredService<IProgressTracker>(), token);
        if (job.Kind == UpdateJobKind.Prices)
        {
            var result = await steam.UpdateAllGamePricesAsync(job.Id, job.BatchSize, token);
            await services.GetRequiredService<StorePrices>().Refresh(result, token);
            return result;
        }
        return job.Kind switch
        {
            UpdateJobKind.Libraries => await steam.UpdateOwnedGamesAsync(
                job.SteamIds!, job.OverrideExisting, job.AppIds, job.Id, token),
            UpdateJobKind.Metadata => await steam.UpdateAllGameInfoAsync(job.Id, job.AppIds?.SingleOrDefault(), token),
            UpdateJobKind.PendingMetadata => await steam.UpdatePendingGameInfoAsync(job.Id, job.AppIds ?? [], token),
            _ => throw new InvalidOperationException("Unknown update job type.")
        };
    }
}
