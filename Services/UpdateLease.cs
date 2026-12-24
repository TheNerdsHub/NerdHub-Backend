using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

// The attempt ID remains stable across heartbeats. A lost reply can therefore
// be retried without comparing a timestamp that may already have advanced.
internal sealed class UpdateLease : IDisposable
{
    internal static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(10);
    private readonly UpdateJob _job;
    private readonly IMongoCollection<UpdateJob> _jobs;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop;
    private readonly ILogger _logger;
    private int _failures;

    internal UpdateLease(UpdateJob job, IMongoCollection<UpdateJob> jobs, TimeProvider clock, ILogger logger,
        CancellationToken token)
    {
        if (job.AttemptId == null || job.LeaseUntil == null) throw new ArgumentException("A claimed job is required.");
        (_job, _jobs, _clock, _logger) = (job, jobs, clock, logger);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Arm(job.LeaseUntil.Value);
    }

    internal CancellationToken Token => _stop.Token;

    private void Arm(DateTime expires)
    {
        var remaining = expires - _clock.GetUtcNow().UtcDateTime - Margin;
        if (remaining <= TimeSpan.Zero) _stop.Cancel();
        else _stop.CancelAfter(remaining);
    }

    internal async Task<bool> CheckpointAsync(ProgressInfo? snapshot)
    {
        if (Token.IsCancellationRequested) return false;
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_job.LeaseUntil <= now + Margin)
        {
            _stop.Cancel();
            return false;
        }
        var next = now + Duration;
        var update = Builders<UpdateJob>.Update.Set(job => job.LeaseUntil, next);
        if (snapshot is { Progress: < 100 }) update = update.Set(job => job.Progress, snapshot);
        try
        {
            if (!await WriteAsync(update)) return false;
            _job.LeaseUntil = next;
            _failures = 0;
            Arm(next);
        }
        catch (Exception error) when (!Token.IsCancellationRequested &&
            error is MongoException or TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning(error, "Could not checkpoint {JobId}, attempt {AttemptId}.", _job.Id, _job.AttemptId);
            if (++_failures >= 3) _stop.Cancel();
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            _logger.LogError(error, "Stopped attempt {AttemptId} after a checkpoint error.", _job.AttemptId);
            _stop.Cancel();
        }
        return !Token.IsCancellationRequested;
    }

    internal async Task<bool> WriteAsync(UpdateDefinition<UpdateJob> update)
    {
        if (Token.IsCancellationRequested) return false;
        var now = _clock.GetUtcNow().UtcDateTime;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
        request.CancelAfter(TimeSpan.FromSeconds(5));
        var saved = await _jobs.UpdateOneAsync(job => job.Id == _job.Id && job.AttemptId == _job.AttemptId &&
            job.ExpiresAt == null && job.CancelRequestedAt == null && job.LeaseUntil > now,
            update, cancellationToken: request.Token);
        if (saved.MatchedCount == 1) return true;
        _stop.Cancel();
        return false;
    }

    public void Dispose() => _stop.Dispose();
}
