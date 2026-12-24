using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;
using System.Text.Json;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public class PriceWriteTests
{
    [Fact]
    public async Task OnlyConfirmedWritesAreCountedWhenAnotherUpdateBeatsTheBatch()
    {
        using var host = new EndpointHost();
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SteamPriceRefresh>();
        host.Games.Setup(collection => collection.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(2, 1, 0, 0, 1, [], []));
        EndpointHost.Find<GameDetails, int?>(host.Games, 101);
        var result = new UpdateGamePricesResult();
        using var page = JsonDocument.Parse("""{"101":{"success":true,"data":[]},"102":{"success":false}}""");
        await service.SaveBatch([new() { Appid = 101, IsFree = true }, new() { Appid = 102 }], page, result, default);
        Assert.Equal(2, result.AttemptedWrites);
        Assert.Equal(1, result.ConfirmedWrites);
        Assert.Equal([101], result.UpdatedAppIds);
        Assert.Equal([102], result.ConflictedAppIds);
        Assert.Equal(1, result.FreeGamesCount);
        Assert.Empty(result.FailedAppIds);
        Assert.Empty(result.StoreLookupFailures);
    }

    [Fact]
    public void RecoveryScopesFailuresAndPreservesTheOriginalLibraryRestrictions()
    {
        var prior = new UpdateJob
        {
            Kind = UpdateJobKind.Libraries, SteamIds = "one,two", AppIds = [1, 2], OverrideExisting = true,
            Progress = new() { Phase = "Partial", Progress = 100 },
            ResultJson = """{"failedLibraries":["two"],"failedToFetchGameDetails":[2]}"""
        };
        var plan = UpdateRecovery.Plan(prior);
        Assert.Equal(2, plan.Count);
        Assert.Equal("two", plan[0].SteamIds);
        Assert.Equal([1, 2], plan[0].AppIds);
        Assert.Equal("one", plan[1].SteamIds);
        Assert.Equal([2], plan[1].AppIds);
        Assert.All(plan, job => { Assert.True(job.OverrideExisting); Assert.Equal(prior.Id, job.RetryOf); });
    }

    [Fact]
    public void RetryingOnlyStoreFailuresDoesNotRepeatEverySteamLookup()
    {
        var job = new UpdateJob
        {
            Kind = UpdateJobKind.Prices, BatchSize = 10, Progress = new() { Phase = "Partial", Progress = 100 },
            ResultJson = """{"failedGameIds":["65ea9c16f8aeb86f19211b95"]}"""
        };
        var retry = Assert.Single(UpdateRecovery.Plan(job));
        Assert.Empty(retry.AppIds!);
        Assert.Single(retry.GameIds!);
        Assert.Equal(job.BatchSize, retry.BatchSize);
    }
}
