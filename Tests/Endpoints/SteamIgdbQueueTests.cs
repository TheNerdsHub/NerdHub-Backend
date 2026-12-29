using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamIgdbQueueTests
{
    private const string Owner = "76561198000000001";

    private static IEnumerable<UpdateJob> Queued(EndpointHost host) => host.Jobs.Invocations
        .Where(call => call.Method.Name == "InsertOneAsync").Select(call => (UpdateJob)call.Arguments[0]);

    [Fact]
    public void SteamMetadataCannotReplaceTheMatcherDecision()
    {
        var fields = SteamService.MetadataFields(new GameDetails
        {
            Appid = 42, Name = "Offline Racer", SteamIgdbStatus = "ambiguous",
            SteamIgdbCandidates = [61, 62], SteamIgdbCheckedAt = DateTime.UtcNow
        });
        Assert.True(fields.Contains("name"));
        Assert.False(fields.Contains("steamIgdbStatus"));
        Assert.False(fields.Contains("steamIgdbCandidates"));
        Assert.False(fields.Contains("steamIgdbCheckedAt"));
    }

    [Fact]
    public async Task DisabledIgdbSkipsEvenTheEligibilityQuery()
    {
        using var host = new EndpointHost();
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SteamIgdbQueue>().AfterCommit([42], default);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        Assert.Empty(Queued(host));
    }

    [Fact]
    public async Task ChecksOnlyCommittedIdsInBatchesAndQueuesOnlyDueGames()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<SteamIgdbQueue>();
        var last = SteamIgdbQueue.BatchSize + 1;
        host.Games.SetupSequence(collection => collection.FindAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<FindOptions<GameDetails, int?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EndpointHost.Cursor<int?>([42, 7, 7]))
            .ReturnsAsync(EndpointHost.Cursor<int?>([last]))
            .ReturnsAsync(EndpointHost.Cursor<int?>([]));
        await queue.AfterCommit([0, -1, 42, .. Enumerable.Range(1, last).Reverse()], default, [8]);
        await queue.AfterCommit([9], default);
        Assert.Collection(Queued(host),
            job => { Assert.Equal(UpdateJobKind.SteamIgdb, job.Kind); Assert.Equal([7, 42], job.AppIds); },
            job => Assert.Equal([last], job.AppIds));
        var queries = host.Games.Invocations.Where(call => call.Method.Name == "FindAsync")
            .Select(call => ((FilterDefinition<GameDetails>)call.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games)))
            .ToList();
        Assert.Equal(3, queries.Count);
        Assert.Equal(Enumerable.Range(1, last - 1), queries[0]["appid"]["$in"].AsBsonArray.Select(id => id.AsInt32));
        Assert.Equal(8, Assert.Single(queries[0]["appid"]["$nin"].AsBsonArray).AsInt32);
        Assert.True(queries[0]["igdbId"].IsBsonNull);
        Assert.Contains("steamIgdbCheckedAt", queries[0].ToString());
        Assert.Equal(last, Assert.Single(queries[1]["appid"]["$in"].AsBsonArray).AsInt32);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.AfterCommit([42], new CancellationToken(true)));
    }

    [Theory]
    [InlineData("library")]
    [InlineData("playnite")]
    [InlineData("metadata")]
    [InlineData("single")]
    [InlineData("admin")]
    [InlineData("member")]
    public async Task ImportedSteamIdsReachTheQueueAfterSavingOutsideTheMutationGate(string route)
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var gate = services.GetRequiredService<ManualGameBlacklist>().Mutations;
        var outsideGate = false;
        var saved = false;
        host.Jobs.Setup(collection => collection.InsertOneAsync(It.IsAny<UpdateJob>(), It.IsAny<InsertOneOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                outsideGate = gate.CurrentCount == 1;
                saved = host.Games.Invocations.Any(call => call.Method.Name is "BulkWriteAsync" or "UpdateOneAsync" or "FindOneAndUpdateAsync");
            }).Returns(Task.CompletedTask);
        EndpointHost.Find<GameDetails, int?>(host.Games, 42);
        EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, 43);
        EndpointHost.Find(host.Mappings, new UserMapping { Username = "Player", SteamId = Owner });
        host.Games.Setup(games => games.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
                It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, 1, 0, 0, 1, [], []));
        host.Games.Setup(games => games.FindOneAndUpdateAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(new GameDetails { Appid = 42, Name = "Offline Racer" });
        host.SteamResponse = uri => new(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.AbsolutePath.EndsWith("/appdetails", StringComparison.Ordinal)
                ? """{"42":{"success":true,"data":{"type":"game","name":"Offline Racer","steam_appid":42}}}"""
                : """{"response":{"game_count":2,"games":[{"appid":42},{"appid":43}]}}""")
        };

        switch (route)
        {
            case "library":
                await services.GetRequiredService<SteamLibrarySync>().UpdateOwnedGamesAsync(Owner, false, null, "test");
                break;
            case "metadata":
                await services.GetRequiredService<SteamService>().UpdateGameInfoBatchAsync("test", [42, 43], false, default);
                break;
            case "single":
                await services.GetRequiredService<SteamService>().UpdateGameInfoAsync(42);
                break;
            default:
            {
                using var client = await host.ClientAsync(route == "member" ? Actor.Member : Actor.Admin);
                using var form = new MultipartFormDataContent();
                if (route == "playnite")
                {
                    form.Add(new StringContent(Owner), "steamId");
                    form.Add(new StringContent("Name,Sources,Game Id\nOffline Racer,Steam,42\nBlocked,Steam,43\n"), "file", "games.csv");
                }
                else
                {
                    form.Add(new StringContent("42"), "AppId");
                    form.Add(new StringContent("false"), "AddMe");
                }
                var path = route switch { "member" => "submissions", "admin" => "manual", _ => "playnite" };
                using var response = await client.PostAsync("/api/Games/" + path, form);
                response.EnsureSuccessStatusCode();
                break;
            }
        }
        var queued = Assert.Single(Queued(host));
        Assert.True(outsideGate);
        Assert.True(saved);
        Assert.Equal(UpdateJobKind.SteamIgdb, queued.Kind);
        Assert.Equal([42], queued.AppIds);
        var eligibility = Assert.Single(host.Games.Invocations,
            call => call.Method.Name == "FindAsync" && call.Arguments[1] is FindOptions<GameDetails, int?>);
        var filter = ((FilterDefinition<GameDetails>)eligibility.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(42, Assert.Single(filter["appid"]["$in"].AsBsonArray).AsInt32);
    }

    [Fact]
    public async Task UnchangedLibrariesCheckOnlySuccessfulExistingAppsWithoutWritingGameDocuments()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        EndpointHost.Find(host.Games,
            new GameDetails { Appid = 42, OwnedBy = new() { SteamId = [Owner] } },
            new GameDetails { Appid = 43, OwnedBy = new() { SteamId = [Owner] } },
            new GameDetails { Appid = 44, OwnedBy = new() { SteamId = [Owner] }, NeedsSteamMetadata = true });
        EndpointHost.Find<GameDetails, int?>(host.Games, 42);
        EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, 43);
        host.SteamResponse = uri => new(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.AbsolutePath.EndsWith("/appdetails", StringComparison.Ordinal)
                ? """{"44":{"success":false}}"""
                : """{"response":{"game_count":3,"games":[{"appid":42},{"appid":43},{"appid":44}]}}""")
        };
        var result = await scope.ServiceProvider.GetRequiredService<SteamLibrarySync>()
            .UpdateOwnedGamesAsync(Owner, false, null, "test");
        Assert.Equal(0, result.UpdatedGamesCount);
        Assert.Equal([43], result.SkippedDueToBlacklist);
        Assert.Equal([44], result.FailedToFetchGameDetails);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var eligibility = Assert.Single(host.Games.Invocations,
            call => call.Method.Name == "FindAsync" && call.Arguments[1] is FindOptions<GameDetails, int?>);
        var filter = ((FilterDefinition<GameDetails>)eligibility.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(42, Assert.Single(filter["appid"]["$in"].AsBsonArray).AsInt32);
        Assert.Contains("steamIgdbCheckedAt", filter.ToString());
        Assert.Equal([42], Assert.Single(Queued(host)).AppIds);
    }

    [Fact]
    public async Task FailedLibraryWritesNeverQueueAnUncommittedApp()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        host.SteamResponse = uri => new(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.AbsolutePath.EndsWith("/appdetails", StringComparison.Ordinal)
                ? """{"42":{"success":true,"data":{"type":"game","name":"Offline Racer","steam_appid":42}}}"""
                : """{"response":{"game_count":1,"games":[{"appid":42}]}}""")
        };
        host.Games.Setup(games => games.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>())).ThrowsAsync(new MongoException("fixture"));
        await Assert.ThrowsAsync<MongoException>(() => scope.ServiceProvider.GetRequiredService<SteamLibrarySync>()
            .UpdateOwnedGamesAsync(Owner, false, null, "test"));
        Assert.DoesNotContain(host.Games.Invocations,
            call => call.Method.Name == "FindAsync" && call.Arguments[1] is FindOptions<GameDetails, int?>);
        Assert.Empty(Queued(host));
    }

    [Fact]
    public async Task AFailedSteamWriteNeverStartsAnIgdbLookup()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"42":{"success":true,"data":{"name":"Offline Racer","steam_appid":42}}}""")
        };
        host.Games.Setup(games => games.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MongoException("fixture"));
        var result = await scope.ServiceProvider.GetRequiredService<SteamService>()
            .UpdateGameInfoBatchAsync("test", [42], false, default);
        Assert.Equal([42], result.FailedAppIds);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        Assert.Empty(Queued(host));
    }

    [Fact]
    public async Task QueueFailureCannotTurnASuccessfulSteamRefreshIntoAFailedSave()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"42":{"success":true,"data":{"name":"Offline Racer","steam_appid":42}}}""")
        };
        EndpointHost.Find<GameDetails, int?>(host.Games, 42);
        host.Jobs.Setup(collection => collection.InsertOneAsync(It.IsAny<UpdateJob>(), It.IsAny<InsertOneOptions>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new MongoException("fixture"));
        var game = await scope.ServiceProvider.GetRequiredService<SteamService>().UpdateGameInfoAsync(42);
        Assert.Equal(42, game?.Appid);
        Assert.Single(Queued(host));
    }
}
