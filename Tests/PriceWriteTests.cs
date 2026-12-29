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
    public async Task ValidRegionalPricesClearOldFreeFlagsIncludingDuringFullDiscounts()
    {
        using var host = new EndpointHost();
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SteamPriceRefresh>();
        host.Games.Setup(collection => collection.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(4, 4, 0, 0, 4, [], []));
        var result = new UpdateGamePricesResult();
        using var page = JsonDocument.Parse("""
            {
              "101":{"success":true,"data":{"price_overview":{"currency":"USD","initial":999,"final":999}}},
              "102":{"success":true,"data":{"price_overview":{"currency":"USD","initial":999,"final":0,"discount_percent":100}}},
              "103":{"success":true,"data":{"price_overview":{"currency":"EUR","initial":999,"final":999}}},
              "104":{"success":true,"data":[]}
            }
            """);
        await service.SaveBatch([
            new() { Appid = 101, IsFree = true, PriceObservation = new(PriceObservation.Priced, "us", DateTime.UnixEpoch),
                PriceOverview = new() { Currency = "USD", Initial = 999, Final = 999 } },
            new() { Appid = 102, IsFree = true }, new() { Appid = 103, IsFree = true }, new() { Appid = 104, IsFree = true }
        ], page, result, default);

        var bulk = Assert.Single(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var writes = ((IEnumerable<WriteModel<GameDetails>>)bulk.Arguments[0]).Cast<UpdateOneModel<GameDetails>>()
            .Select(write => write.Update.Render(EndpointHost.RenderArgs(host.Games)).AsBsonDocument["$set"].AsBsonDocument)
            .ToArray();
        Assert.False(writes[0]["isFree"].AsBoolean);
        Assert.True(writes[0].Contains("LastModifiedTime"));
        Assert.False(writes[1]["isFree"].AsBoolean);
        Assert.Equal(PriceObservation.Priced, writes[1]["priceObservation"]["status"].AsString);
        Assert.Equal(100, writes[1]["priceOverview"]["discountPercent"].AsInt32);
        Assert.False(writes[2].Contains("isFree"));
        Assert.False(writes[2].Contains("priceOverview"));
        Assert.False(writes[3].Contains("isFree"));
        Assert.Equal(PriceObservation.Free, writes[3]["priceObservation"]["status"].AsString);
        Assert.Equal([101, 102, 104], result.UpdatedAppIds);
        Assert.Equal([103], result.FailedAppIds);
        Assert.Equal(1, result.FreeGamesCount);
    }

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
