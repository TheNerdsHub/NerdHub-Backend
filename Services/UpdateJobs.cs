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
    CatalogChanges changes,
    TimeProvider clock,
    ILogger<UpdateJobs> logger) : BackgroundService
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly IMongoCollection<UpdateJob> _jobs =
        client.GetDatabase("NH-Games").GetCollection<UpdateJob>("updateJobs");

    public async Task<string> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        // Automatic imports target App IDs. Manual checks and retries use edition IDs.
        // Only an explicitly unscoped backfill may process the entire library.
        if (job.Kind == UpdateJobKind.SteamIgdb &&
            (job.AppIds is { Count: 0 } || job.GameIds is { Length: 0 } || job.AppIds != null && job.GameIds != null))
            throw new ArgumentException("Choose Steam App IDs or NerdHub edition IDs for a targeted match.", nameof(job));

        // Keep existing deduplication keys stable across upgrades. Limiting a run
        // to games without links must leave an all-games refresh independent.
        var payload = job.Kind switch
        {
            UpdateJobKind.Availability => JsonSerializer.SerializeToUtf8Bytes(new { job.Kind, job.MissingOnly, job.GameIds }),
            UpdateJobKind.SteamIgdb => JsonSerializer.SerializeToUtf8Bytes(new
            {
                job.Kind, AppIds = job.AppIds?.Distinct().Order(), GameIds = job.GameIds?.Distinct().Order(StringComparer.Ordinal)
            }),
            _ when job.GameIds is null => JsonSerializer.SerializeToUtf8Bytes(new
                { job.Kind, job.SteamIds, job.OverrideExisting, job.AppIds, job.BatchSize }),
            _ => JsonSerializer.SerializeToUtf8Bytes(new
                { job.Kind, job.SteamIds, job.OverrideExisting, job.AppIds, job.BatchSize, job.GameIds })
        };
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
                var now = clock.GetUtcNow().UtcDateTime;
                var job = await _jobs.FindOneAndUpdateAsync(
                    candidate => candidate.ExpiresAt == null &&
                        (candidate.LeaseUntil == null || candidate.LeaseUntil < now),
                    fields.Set(candidate => candidate.LeaseUntil, now + UpdateLease.Duration)
                        .Set(candidate => candidate.AttemptId, Guid.NewGuid().ToString("N"))
                        .Inc(candidate => candidate.Attempt, 1)
                        .Set(candidate => candidate.StartedAt, now)
                        .Set(candidate => candidate.Progress,
                            new ProgressInfo { Phase = "Starting", Message = "Starting update." }),
                    options, stoppingToken);

                if (job is null)
                    await Task.Delay(PollInterval, stoppingToken);
                else if (job.CancelRequestedAt != null)
                    await FinishCancellationAsync(job, stoppingToken);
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

    internal Task<List<UpdateJob>> RecentAsync(int limit, CancellationToken token) =>
        _jobs.Find(Builders<UpdateJob>.Filter.Empty).SortByDescending(job => job.QueuedAt).ThenByDescending(job => job.Id)
            .Project<UpdateJob>(Builders<UpdateJob>.Projection.Exclude(job => job.ResultJson)
                .Exclude(job => job.SteamIds).Exclude(job => job.AppIds).Exclude(job => job.GameIds)).Limit(Math.Clamp(limit, 1, 100)).ToListAsync(token);

    internal async Task<bool> CancelAsync(UpdateJob job, CancellationToken token)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var update = await _jobs.UpdateOneAsync(item => item.Id == job.Id && item.ExpiresAt == null,
            Builders<UpdateJob>.Update.Set(item => item.CancelRequestedAt, now), cancellationToken: token);
        if (update.MatchedCount == 0) return false;
        if (job.LeaseUntil is null || job.LeaseUntil <= now) await FinishCancellationAsync(job, token, true);
        return true;
    }

    // An expired or unclaimed cancellation can be completed without running any
    // provider work. A live worker must drain its request before releasing ActiveKey.
    private Task FinishCancellationAsync(UpdateJob job, CancellationToken token, bool onlyExpired = false)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return _jobs.UpdateOneAsync(item => item.Id == job.Id && item.AttemptId == job.AttemptId &&
            item.ExpiresAt == null && item.CancelRequestedAt != null &&
            (!onlyExpired || item.LeaseUntil == null || item.LeaseUntil <= now),
            Terminal(new ProgressInfo { Progress = 100, Phase = "Cancelled", Message = "Stopped. Completed changes were kept." },
                """{"cancelled":true}""", now), cancellationToken: token);
    }

    private static UpdateDefinition<UpdateJob> Terminal(ProgressInfo final, string json, DateTime now) =>
        Builders<UpdateJob>.Update.Set(job => job.Progress, final)
            .Set(job => job.ResultJson, json).Set(job => job.CompletedAt, now)
            .Set(job => job.ExpiresAt, now + Retention).Set(job => job.LeaseUntil, null)
            .Unset(job => job.ActiveKey);

    private async Task ProcessAsync(UpdateJob job, CancellationToken stoppingToken)
    {
        using var lease = new UpdateLease(job, _jobs, clock, logger, stoppingToken);
        if (lease.Token.IsCancellationRequested) return;

        async Task FinishAsync(ProgressInfo final, string json)
        {
            if (!await lease.WriteAsync(Terminal(final, json, clock.GetUtcNow().UtcDateTime)) &&
                !stoppingToken.IsCancellationRequested)
                await FinishCancellationAsync(job, stoppingToken);
        }

        await using var scope = scopes.CreateAsyncScope();
        // Credentials may have been removed since the schedule was saved.
        if (UpdateJobRequest.IgdbRequirement(job.Kind) is { } reason &&
            !scope.ServiceProvider.GetRequiredService<IgdbClient>().Enabled)
        {
            var unavailable = new ProgressInfo { Progress = 100, Phase = "Failed", Message = reason };
            await FinishAsync(unavailable, JsonSerializer.Serialize(new { error = unavailable.Message }));
            return;
        }

        progress.SetProgress(job.Id, 0, "Starting", "Starting update.");
        async Task<object> Execute()
        {
            try { return await RunAsync(scope.ServiceProvider, job, lease.Token); }
            finally { changes.Publish(); } // A cancelled or failed batch can still have committed rows.
        }
        var work = Execute();
        while (!work.IsCompleted && !lease.Token.IsCancellationRequested)
        {
            if (await Task.WhenAny(work, Task.Delay(PollInterval, lease.Token)) == work) break;
            progress.TryGetProgress(job.Id, out var current);
            if (!await lease.CheckpointAsync(current)) break;
        }

        if (lease.Token.IsCancellationRequested)
        {
            try { await work; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { logger.LogWarning(exception, "Update {JobId} stopped.", job.Id); }
            if (!stoppingToken.IsCancellationRequested) await FinishCancellationAsync(job, stoppingToken);
            return;
        }

        ProgressInfo completion;
        string resultJson;
        try
        {
            var result = await work;
            resultJson = JsonSerializer.Serialize(result, JsonDefaults.CreateResponseOptions());
            completion = Completion(result);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Update {JobId} failed.", job.Id);
            completion = new ProgressInfo { Progress = 100, Phase = "Failed", Message = "Update failed." };
            resultJson = """{"error":"The update failed. Check the app logs."}""";
        }

        await FinishAsync(completion, resultJson);
    }

    internal static ProgressInfo Completion(object result)
    {
        var phase = result switch
        {
            UpdateOwnedGamesResult owned when owned.FailedGamesCount + owned.FailedLibraries.Count + owned.PartialLibraries.Count + owned.InaccessibleLibraries.Count > 0 =>
                owned.UpdatedGamesCount + owned.SkippedGamesCount + owned.EmptyLibraries.Count > 0 ? "Partial" : "Failed",
            UpdateGamePricesResult prices when prices.FailedGamesCount > 0 =>
                prices.FailedGamesCount < prices.TotalGamesCount ? "Partial" : "Failed",
            UpdateGamePricesResult { StoreBatchFailures: > 0 } or UpdateGamePricesResult { ConflictedAppIds.Count: > 0 }
                or UpdateGamePricesResult { StoreConflicts: > 0 } or UpdateGamePricesResult { FailedWriteBatches: > 0 } => "Partial",
            WishlistSyncResult wishlists when wishlists.Unavailable + wishlists.Failed > 0 =>
                wishlists.Synced > 0 ? "Partial" : "Failed",
            ItadBackfillResult { Failed: > 0 } backfill => backfill.Failed == backfill.Checked ? "Failed" : "Partial",
            AvailabilityResult { Failed: > 0 } refresh => refresh.Failed >= refresh.Checked ? "Failed" : "Partial",
            SteamIgdbResult { Failed: > 0 } matches => matches.Failed >= matches.Checked ? "Failed" : "Partial",
            SteamMatchReviewResult review when review.Failed > 0 =>
                review.Failed == review.Checked ? "Failed" : "Partial",
            _ => "Completed"
        };
        var message = result switch
        {
            AvailabilityResult availability =>
                $"{availability.Checked} checked · {availability.Updated} updated · {availability.NewStores} new store " +
                $"{(availability.NewStores == 1 ? "link" : "links")} · {availability.Unmatched} unmatched · " +
                $"{availability.Ambiguous} ambiguous · {availability.Failed} failed",
            SteamIgdbResult matches =>
                $"{matches.Checked} checked · {matches.Linked} linked · {matches.Ambiguous} ambiguous · " +
                $"{matches.Duplicates} {(matches.Duplicates == 1 ? "duplicate" : "duplicates")} · " +
                $"{matches.Unmatched} unmatched · {matches.Failed} failed",
            _ when phase == "Failed" => "The update could not refresh any of the affected records.",
            _ when phase == "Partial" => "Update completed with some failed or inaccessible records.",
            _ => "Update completed."
        };
        return new ProgressInfo { Progress = 100, Phase = phase, Message = message };
    }

    private static async Task<object> RunAsync(IServiceProvider services, UpdateJob job, CancellationToken token)
    {
        if (job.Kind == UpdateJobKind.Wishlists)
            return await services.GetRequiredService<SteamSocialService>().SyncWishlistsAsync(job.Id, token, job.SteamIds?.Split(','));
        if (job.Kind == UpdateJobKind.SteamMatchReview)
            return await services.GetRequiredService<SteamMatchReview>().Scan(job.Id, token, job.GameIds);

        var steam = services.GetRequiredService<SteamService>();
        if (job.Kind == UpdateJobKind.SteamIgdb)
            return await services.GetRequiredService<SteamIgdbMatcher>().Run(job, await steam.GetBlacklistAsync(token),
                services.GetRequiredService<IProgressTracker>(), token);
        if (job.Kind == UpdateJobKind.Availability)
            return await services.GetRequiredService<StorePrices>().RefreshAvailability(job, await steam.GetBlacklistAsync(token),
                services.GetRequiredService<IProgressTracker>(), token);
        if (job.Kind == UpdateJobKind.ItadBackfill)
            return await services.GetRequiredService<StorePrices>().Backfill(job.Id, await steam.GetBlacklistAsync(token),
                services.GetRequiredService<IProgressTracker>(), token, job.GameIds);
        if (job.Kind == UpdateJobKind.Prices)
        {
            return await services.GetRequiredService<SteamPriceRefresh>().Run(job, token);
        }
        return job.Kind switch
        {
            UpdateJobKind.Libraries => await services.GetRequiredService<SteamLibrarySync>().UpdateOwnedGamesAsync(
                job.SteamIds!, job.OverrideExisting, job.AppIds, job.Id, token),
            UpdateJobKind.Metadata when job.AppIds is { Count: > 0 } => await steam.UpdateGameInfoBatchAsync(job.Id, job.AppIds, false, token),
            UpdateJobKind.Metadata => await steam.UpdateAllGameInfoAsync(job.Id, null, token),
            UpdateJobKind.PendingMetadata => await steam.UpdatePendingGameInfoAsync(job.Id, job.AppIds ?? [], token),
            _ => throw new InvalidOperationException("Unknown update job type.")
        };
    }
}
