using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed class ScheduledTasks(
    IMongoClient client,
    UpdateJobs jobs,
    TimeProvider time,
    ILogger<ScheduledTasks> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DispatchLease = TimeSpan.FromMinutes(2);
    private static readonly UpdateDefinitionBuilder<ScheduledTask> Fields = Builders<ScheduledTask>.Update;
    private readonly IMongoCollection<ScheduledTask> _tasks =
        client.GetDatabase("NH-Games").GetCollection<ScheduledTask>("scheduledTasks");

    public Task<List<ScheduledTask>> ListAsync(CancellationToken token) =>
        _tasks.Find(Builders<ScheduledTask>.Filter.Empty).SortBy(task => task.NextRunAt).ThenBy(task => task.Id)
            .ToListAsync(token);

    public Task<ScheduledTask?> GetAsync(string id, CancellationToken token) =>
        _tasks.Find(task => task.Id == id).FirstOrDefaultAsync(token)!;

    public Task CreateAsync(ScheduledTask task, CancellationToken token) =>
        _tasks.InsertOneAsync(task, cancellationToken: token);

    public Task<ScheduledTask?> EditAsync(string id, ScheduledTask task, CancellationToken token)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return _tasks.FindOneAndUpdateAsync(
            existing => existing.Id == id &&
                (existing.DispatchLeaseUntil == null || existing.DispatchLeaseUntil <= now),
            Fields.Set(existing => existing.Task, task.Task)
                .Set(existing => existing.Frequency, task.Frequency)
                .Set(existing => existing.IntervalHours, task.IntervalHours)
                .Set(existing => existing.TimeZoneId, task.TimeZoneId)
                .Set(existing => existing.LocalRunAt, task.LocalRunAt)
                .Set(existing => existing.NextRunAt, task.NextRunAt)
                .Set(existing => existing.DispatchLeaseUntil, null),
            new FindOneAndUpdateOptions<ScheduledTask> { ReturnDocument = ReturnDocument.After }, token)!;
    }

    public Task<ScheduledTask?> SetEnabledAsync(string id, bool enabled, CancellationToken token) =>
        _tasks.FindOneAndUpdateAsync(task => task.Id == id, Fields.Set(task => task.Enabled, enabled),
            new FindOneAndUpdateOptions<ScheduledTask> { ReturnDocument = ReturnDocument.After }, token)!;

    public async Task<bool> DeleteAsync(string id, CancellationToken token) =>
        (await _tasks.DeleteOneAsync(task => task.Id == id, token)).DeletedCount > 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, time);
        do
        {
            try
            {
                await RecordCompletionsAsync(stoppingToken);
                await DispatchDueAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not process NerdHub scheduled tasks.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task DispatchDueAsync(CancellationToken token)
    {
        var options = new FindOneAndUpdateOptions<ScheduledTask>
        {
            ReturnDocument = ReturnDocument.After,
            Sort = Builders<ScheduledTask>.Sort.Ascending(task => task.NextRunAt)
        };

        for (var dispatched = 0; dispatched < 20; dispatched++)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var leaseUntil = now + DispatchLease;
            var task = await _tasks.FindOneAndUpdateAsync(
                candidate => candidate.Enabled && candidate.NextRunAt != null && candidate.NextRunAt <= now &&
                    (candidate.DispatchLeaseUntil == null || candidate.DispatchLeaseUntil <= now),
                Fields.Set(candidate => candidate.DispatchLeaseUntil, leaseUntil), options, token);
            if (task is null) return;

            try
            {
                var due = task.NextRunAt!.Value;
                // Retry the same operation ID if the host stops between enqueueing and saving the schedule.
                var job = UpdateJobRequest.CreateJob(task.Task, $"{task.Id}-{due.Ticks}");
                var operationId = await jobs.EnqueueAsync(job, token);
                var queuedAt = time.GetUtcNow().UtcDateTime;
                await _tasks.UpdateOneAsync(
                    candidate => candidate.Id == task.Id && candidate.DispatchLeaseUntil == leaseUntil,
                    Fields.Set(candidate => candidate.DispatchLeaseUntil, null)
                        .Set(candidate => candidate.NextRunAt, ScheduleTiming.NextOccurrence(task, queuedAt))
                        .Set(candidate => candidate.LastOperationId, operationId)
                        .Set(candidate => candidate.LastQueuedAt, queuedAt)
                        .Set(candidate => candidate.LastProgress, job.Progress),
                    cancellationToken: token);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not dispatch scheduled task {TaskId}.", task.Id);
            }
        }
    }

    private async Task RecordCompletionsAsync(CancellationToken token)
    {
        var pending = await _tasks.Find(task => task.LastOperationId != null && task.LastProgress!.Progress < 100)
            .ToListAsync(token);
        if (pending.Count == 0) return;
        var updates = await jobs.GetManyAsync(pending.Select(task => task.LastOperationId!), token);
        foreach (var task in pending)
        {
            var job = updates.GetValueOrDefault(task.LastOperationId!);
            var completion = job is null
                ? new ProgressInfo { Progress = 100, Phase = "Expired", Message = "The update record has expired." }
                : job.Progress;
            if (completion.Progress < 100) continue;
            await _tasks.UpdateOneAsync(
                candidate => candidate.Id == task.Id && candidate.LastOperationId == task.LastOperationId,
                Fields.Set(candidate => candidate.LastProgress, completion), cancellationToken: token);
        }
    }
}
