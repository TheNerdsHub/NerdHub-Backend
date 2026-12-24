using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public sealed class UpdateLeaseTests
{
    public UpdateLeaseTests() => MongoMapping.Register();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task LosingWorkerStopsImmediatelyAndCannotWriteTerminalState()
    {
        using var host = new EndpointHost();
        var now = new Clock();
        var first = new UpdateJob { AttemptId = "first", LeaseUntil = now.Now.UtcDateTime.AddMinutes(1) };
        var second = new UpdateJob { Id = first.Id, AttemptId = "second", LeaseUntil = first.LeaseUntil };
        using var stale = new UpdateLease(first, host.Jobs.Object, now, NullLogger.Instance, default);
        using var winner = new UpdateLease(second, host.Jobs.Object, now, NullLogger.Instance, default);
        var requests = 0;
        host.Jobs.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<UpdateJob>>(),
            It.IsAny<UpdateDefinition<UpdateJob>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<UpdateJob> filter, UpdateDefinition<UpdateJob> _, UpdateOptions _, CancellationToken _) =>
            {
                var rule = filter.Render(EndpointHost.RenderArgs(host.Jobs));
                Assert.True(rule["cancelRequestedAt"].IsBsonNull && rule["expiresAt"].IsBsonNull);
                Assert.True(rule["leaseUntil"].AsBsonDocument.Contains("$gt"));
                requests++;
                return (UpdateResult)new UpdateResult.Acknowledged(rule["attemptId"].AsString == second.AttemptId ? 1 : 0, 1, null);
            });
        var inflight = Task.Delay(Timeout.InfiniteTimeSpan, stale.Token);
        Assert.False(await stale.CheckpointAsync(null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inflight);
        Assert.False(await stale.WriteAsync(Builders<UpdateJob>.Update.Unset(job => job.ActiveKey)));
        Assert.True(await winner.CheckpointAsync(new ProgressInfo { Progress = 50 }));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task MissingReplyIsRetriableButRepeatedFailureStopsWorkBeforeExpiry()
    {
        using var host = new EndpointHost();
        var now = new Clock();
        var job = new UpdateJob { AttemptId = "first", LeaseUntil = now.Now.UtcDateTime.AddMinutes(1) };
        var initial = job.LeaseUntil;
        using var lease = new UpdateLease(job, host.Jobs.Object, now, NullLogger.Instance, default);
        var calls = 0;
        host.Jobs.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<UpdateJob>>(),
            It.IsAny<UpdateDefinition<UpdateJob>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++calls == 2 ? (UpdateResult)new UpdateResult.Acknowledged(1, 1, null) :
                throw new TimeoutException("Reply lost"));
        now.Now = now.Now.AddSeconds(3);
        Assert.True(await lease.CheckpointAsync(null));
        Assert.Equal(initial, job.LeaseUntil);
        Assert.True(await lease.CheckpointAsync(null));
        Assert.True(job.LeaseUntil > initial);
        Assert.True(await lease.CheckpointAsync(null));
        Assert.True(await lease.CheckpointAsync(null));
        Assert.False(await lease.CheckpointAsync(null));
        Assert.True(lease.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ExpiredLeaseCannotBeRevived()
    {
        using var host = new EndpointHost();
        var now = new Clock();
        var job = new UpdateJob { AttemptId = "expired", LeaseUntil = now.Now.UtcDateTime.AddMinutes(1) };
        using var lease = new UpdateLease(job, host.Jobs.Object, now, NullLogger.Instance, default);
        now.Now = now.Now.AddMinutes(1);
        Assert.False(await lease.CheckpointAsync(null));
        Assert.True(lease.Token.IsCancellationRequested);
        Assert.Empty(host.Jobs.Invocations);
    }
}
