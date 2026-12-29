using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamBlacklistCoordinationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileAMatchCommitsBlacklistReadsWorkAndCancelledWritesNeverReachMongo(bool add)
    {
        using var host = new EndpointHost();
        using var worker = host.Services.CreateScope();
        using var admin = host.Services.CreateScope();
        var gate = worker.ServiceProvider.GetRequiredService<ManualGameBlacklist>().Mutations;
        var steam = admin.ServiceProvider.GetRequiredService<SteamService>();
        using var cancel = new CancellationTokenSource();
        await gate.WaitAsync();
        try
        {
            Assert.Empty(await steam.GetBlacklistAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
            Task write = add ? steam.BlacklistAppsAsync([42], cancel.Token) : steam.RemoveFromBlacklistAsync(42, cancel.Token);
            Assert.False(write.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            Assert.Equal(0, gate.CurrentCount);
            Assert.DoesNotContain(host.Blacklist.Invocations, call => call.Method.Name is "BulkWriteAsync" or "DeleteOneAsync");
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task BlacklistWritersHoldTheSharedGateThroughMongoAndReleaseItOnFailure()
    {
        using var host = new EndpointHost();
        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        var gate = first.ServiceProvider.GetRequiredService<ManualGameBlacklist>().Mutations;
        var save = new TaskCompletionSource<BulkWriteResult<BlacklistedAppId>>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Blacklist.Setup(db => db.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<BlacklistedAppId>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>())).Returns(save.Task);

        var add = first.ServiceProvider.GetRequiredService<SteamService>().BlacklistAppsAsync([42, 43], default);
        var remove = second.ServiceProvider.GetRequiredService<SteamService>().RemoveFromBlacklistAsync(42, default);
        Assert.Equal(0, gate.CurrentCount);
        Assert.False(remove.IsCompleted);
        Assert.DoesNotContain(host.Blacklist.Invocations, call => call.Method.Name == "DeleteOneAsync");
        save.SetException(new MongoException("Test database unavailable."));
        await Assert.ThrowsAsync<MongoException>(() => add);
        await remove.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(host.Blacklist.Invocations, call => call.Method.Name == "DeleteOneAsync");
        Assert.Equal(1, gate.CurrentCount);
    }
}
