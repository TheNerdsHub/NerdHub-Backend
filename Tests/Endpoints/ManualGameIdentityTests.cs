using System.Net;
using System.Net.Http.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class ManualGameIdentityTests
{
    private const string Path = "/api/Games/manual";

    [Fact]
    public void ReimportingPlayniteHonorsTheIgdbTitleAndRestoreValueWithoutBlockingOtherCsvFields()
    {
        using var host = new EndpointHost();
        var game = new PlayniteImportController.PlayniteGame(LibraryGame.From("GOG", "123"),
            "Old title", "PC", 1, 120);
        var write = PlayniteImportController.CreateWrite(game, "76561198000000001", "fixture");
        var fields = write.Update.Render(EndpointHost.RenderArgs(host.Games)).AsBsonArray[0]["$set"];
        foreach (var key in new[] { "name", "providerDefaults.name", "fieldSources.name" })
        {
            var eligibility = fields[key]["$cond"][0].ToString();
            Assert.Contains("$fieldSources.name", eligibility);
            Assert.Contains("IGDB", eligibility);
            Assert.Contains("$isPlayniteImport", eligibility);
            Assert.Equal("$" + key, fields[key]["$cond"][2].AsString);
        }
        foreach (var key in new[] { "platformName", "PlaytimeByUser", "ownedBy" })
            Assert.DoesNotContain("$fieldSources.name", fields[key].ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddByIgdbNeverOverwritesSteamOrChoosesAmongSeveralEditions(bool steam)
    {
        using var provider = new FixtureIgdb();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        if (steam) EndpointHost.Find(host.Games, new GameDetails { Appid = 42, IgdbId = 61 });
        else EndpointHost.Find(host.Games, new GameDetails { IgdbId = 61 }, new GameDetails { IgdbId = 61 });
        using var form = new MultipartFormDataContent { { new StringContent("61"), "IgdbId" } };
        using var response = await admin.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(steam ? "Steam" : "Several editions", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name is "FindOneAndUpdateAsync" or "InsertOneAsync");
    }

    [Fact]
    public async Task AddByIgdbTargetsOnlyAnUnchangedNonSteamEditionAndDoesNotUpsertOnAConflict()
    {
        using var provider = new FixtureIgdb();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var existing = new GameDetails { IgdbId = 61, EditRevision = 2 };
        EndpointHost.Find(host.Games, existing);
        host.Games.Setup(games => games.FindOneAndUpdateAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(),
                It.IsAny<CancellationToken>())).ReturnsAsync((GameDetails)null!);
        using var form = new MultipartFormDataContent { { new StringContent("61"), "IgdbId" } };
        using var response = await admin.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(existing.Id, filter["_id"].AsObjectId);
        Assert.Equal(61, filter["igdbId"].ToInt64());
        Assert.Equal(2, filter["editRevision"].ToInt64());
        Assert.True(filter.Contains("appid"));
        Assert.False(((FindOneAndUpdateOptions<GameDetails, GameDetails>)write.Arguments[2]).IsUpsert);
    }

    [Fact]
    public async Task AttachingSteamClearsPriorPricesOnlyWhenTheAppIdIsNewAndQueuesEnrichment()
    {
        using var provider = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", Appid = 42 };
        EndpointHost.Find(host.Games, new GameDetails { Id = game.Id, Name = game.Name });
        EndpointHost.Find<GameDetails, int?>(host.Games, 42);
        host.Games.Setup(games => games.FindOneAndUpdateAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(game);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(game.Id.ToString()), "ExistingGameId" },
            { new StringContent("Steam"), "LibrarySource" },
            { new StringContent("42"), "LibraryGameId" },
            { new StringContent("Offline Racer"), "Name" },
            { new StringContent("PC"), "Platform" }
        };
        using var response = await admin.PostAsync(Path, form);
        response.EnsureSuccessStatusCode();
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
        var stages = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games)).AsBsonArray;
        var set = Assert.Single(stages, stage => stage["$set"].AsBsonDocument.Contains("appid"))["$set"];
        foreach (var field in new[] { "itadId", "usPrices" })
        {
            var condition = set[field]["$cond"].AsBsonArray;
            Assert.Equal(set["needsSteamMetadata"]["$cond"][0], condition[0]);
            Assert.Equal("$appid", condition[0]["$eq"][0]["$ifNull"][0].AsString);
            Assert.Equal("$$REMOVE", condition[1].AsString);
            Assert.Equal("$" + field, condition[2].AsString);
        }
        var job = (UpdateJob)Assert.Single(host.Jobs.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Equal([42], job.AppIds);
    }

    [Theory]
    [InlineData("123", false)]
    [InlineData("456", true)]
    public async Task AdminRefreshByIgdbIdReconcilesStoredPricesAndGuardsBothObservations(string previous, bool replaced)
    {
        using var provider = new FixtureIgdb();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var product = new Storefront("GOG", previous, null, 10) { StoreId = "gog", ProviderSource = "GOG" };
        var game = new GameDetails
        {
            IgdbId = 61, ItadId = "previous-itad-id", EditRevision = 3, ManualFields = ["storefronts"],
            ProviderDefaults = new BsonDocument("storefronts", new BsonArray { product.ToBsonDocument() }),
            StorefrontsCheckedAt = DateTime.UnixEpoch, UsPrices = new(DateTime.UnixEpoch, false, [])
        };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(games => games.FindOneAndUpdateAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(game);
        using var form = new MultipartFormDataContent { { new StringContent("61"), "IgdbId" } };
        using var response = await admin.PostAsync(Path, form);
        response.EnsureSuccessStatusCode();
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(args);
        Assert.Equal(game.ItadId, filter["itadId"].AsString);
        Assert.Equal(DateTime.UnixEpoch, filter["storefrontsCheckedAt"].ToUniversalTime());
        Assert.Equal(DateTime.UnixEpoch, filter["usPrices.checkedAt"].ToUniversalTime());
        var stages = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(args).AsBsonArray;
        var fields = stages.Last()["$set"].AsBsonDocument;
        Assert.Equal(replaced, fields.Contains("itadId"));
        Assert.Equal(replaced, fields.Contains("usPrices"));
    }

    [Fact]
    public async Task BothSteamAssignmentRoutesRejectAContradictoryVerifiedProductEvenBehindACorrection()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var product = new Storefront("Steam", "43", null, 0) { StoreId = "steam", ProviderSource = "Steam" };
        var original = new GameDetails
        {
            IgdbId = 61, Name = "Offline Racer", ManualFields = ["storefronts"],
            ProviderDefaults = new BsonDocument("storefronts", new BsonArray { product.ToBsonDocument() })
        };
        EndpointHost.Find(host.Games, original);
        Assert.False(SteamIgdbMatcher.ConflictingProduct(original, 43));
        using var direct = await admin.PostAsJsonAsync($"/api/Games/metadata/by-id/{original.Id}/steam", new { appId = 42 });
        Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(original.Id.ToString()), "ExistingGameId" },
            { new StringContent("Steam"), "LibrarySource" }, { new StringContent("42"), "LibraryGameId" },
            { new StringContent("Offline Racer"), "Name" }, { new StringContent("PC"), "Platform" }
        };
        using var attached = await admin.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Conflict, attached.StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name is "FindOneAndUpdateAsync" or "UpdateOneAsync");
    }

    [Fact]
    public async Task StandaloneManualGamePreservesOnlyExplicitOwnerMinutesIncludingZero()
    {
        const string zero = "76561198000000001", played = "76561198000000002", unknown = "76561198000000003";
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        EndpointHost.Find(host.Mappings, new UserMapping { Username = "First", SteamId = zero },
            new UserMapping { Username = "Second", SteamId = played }, new UserMapping { Username = "Third", SteamId = unknown });
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Offline Racer"), "Name" },
            { new StringContent("PC"), "Platform" },
            { new StringContent(zero), "Owners[0].SteamId" },
            { new StringContent("0"), "Owners[0].PlaytimeMinutes" },
            { new StringContent(played), "Owners[1].SteamId" },
            { new StringContent("95"), "Owners[1].PlaytimeMinutes" },
            { new StringContent(unknown), "Owners[2].SteamId" }
        };
        using var response = await admin.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Equal(0, saved.ManualPlaytimeMinutes![zero]);
        Assert.Equal(95, saved.ManualPlaytimeMinutes[played]);
        Assert.False(saved.ManualPlaytimeMinutes.ContainsKey(unknown));
    }

    private sealed class FixtureIgdb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.Host == "id.twitch.tv"
                    ? """{"access_token":"fixture","expires_in":3600}""" :
                    """[{"id":61,"name":"Offline Racer","external_games":[{"external_game_source":{"name":"GOG"},"uid":"123"}]}]""")
            });
    }
}
