using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamIgdbPreviewTests
{
    private const string Queue = "/api/Games/metadata/unlinked?queue=steam-igdb";
    private static string Link(GameDetails game) => $"/api/Games/metadata/by-id/{game.Id}/igdb";

    private static GameDetails Seed(EndpointHost host)
    {
        var game = new GameDetails
        {
            Name = "PEAK", Type = "game", Appid = 101, EditRevision = 4,
            ManualFields = ["storefronts", "name"], ExcludedStoreIds = ["googleplay"],
            SteamIgdbStatus = "ambiguous", SteamIgdbCandidates = [12, 13]
        };
        EndpointHost.Find(host.Games, game);
        EndpointHost.Find<GameDetails, ObjectId?>(host.Games);
        EndpointHost.Aggregate(host.Games, game);
        return game;
    }

    private static void SaveResult(EndpointHost host, int count) =>
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(count, count, null));

    private static async Task<JsonElement> Preview(HttpClient client, GameDetails game)
    {
        using var preview = await client.PostAsJsonAsync(Link(game) + "-preview",
            new { igdbId = 12, expectedRevision = game.EditRevision, expectedRootId = game.Id.ToString() });
        preview.EnsureSuccessStatusCode();
        return await preview.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> Confirm(HttpClient client, GameDetails game, JsonElement preview) =>
        client.PostAsJsonAsync(Link(game), new { igdbId = 12, previewToken = preview.GetProperty("previewToken").GetString() });

    [Theory]
    [InlineData(null)]
    [InlineData(33L)]
    public async Task ConfirmedSteamMatchOnlyWritesSupplementalEvidence(long? previous)
    {
        using var provider = new Provider();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = Seed(host);
        game.IgdbId = previous;
        SaveResult(host, 1);
        var changes = host.Services.GetRequiredService<CatalogChanges>();
        var before = changes.Revision;
        using var direct = await admin.PostAsJsonAsync(Link(game), new { igdbId = 12 });
        Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);
        var preview = await Preview(admin, game);
        Assert.Equal(101, preview.GetProperty("steamAppId").GetInt32());
        Assert.Equal("exact", preview.GetProperty("steamEvidence").GetString());
        Assert.Equal("Nintendo", Assert.Single(preview.GetProperty("stores").EnumerateArray()).GetString());
        Assert.DoesNotContain("cover_big", preview.GetRawText());
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        using var saved = await Confirm(admin, game, preview);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.NotEqual(before, changes.Revision);
        using var replay = await Confirm(admin, game, preview);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal(1, provider.Requests);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var guard = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(args);
        Assert.Equal(game.Id, guard["_id"].AsObjectId);
        Assert.Equal(game.Appid, guard["appid"].ToInt32());
        Assert.Equal(game.EditRevision, guard["editRevision"].ToInt64());
        Assert.Equal(previous, guard["igdbId"].IsBsonNull ? null : guard["igdbId"].ToInt64());
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(args).AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal(12, fields["igdbId"].ToInt64());
        Assert.Equal("manual", fields["steamIgdbStatus"].AsString);
        Assert.Equal("$$REMOVE", fields["steamIgdbCandidates"].AsString);
        Assert.True(fields["steamIgdbCheckedAt"].IsBsonDateTime);
        Assert.Equal("Nintendo Switch", fields["igdbPlatforms"]["$literal"][0].AsString);
        Assert.Contains("Nintendo", fields["storefronts"].ToString());
        Assert.Contains("manualFields", fields["providerDefaults.storefronts"].ToString());
        Assert.True(fields.Contains("editRevision"));
        foreach (var key in new[] { "appid", "name", "shortDescription", "genres", "developers", "publishers",
                     "releaseDate", "headerImage", "portraitImage", "platforms", "platformName", "librarySource",
                     "manualFields", "excludedStoreIds", "ownedBy", "partyPlay", "priceOverview", "usPrices", "itadId" })
            Assert.False(fields.Contains(key), key);
    }

    [Fact]
    public async Task AdminMayExplicitlyChooseAProductWithNoSteamMappingAndSeeTheOtherEdition()
    {
        using var provider = new Provider(null);
        using var host = new EndpointHost(oidc: false, igdb: provider);
        using var client = host.CreateClient();
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", session.GetProperty("csrfToken").GetString());
        var game = Seed(host);
        var other = ObjectId.GenerateNewId();
        EndpointHost.Find<GameDetails, ObjectId?>(host.Games, other);
        SaveResult(host, 1);
        var preview = await Preview(client, game);
        Assert.Equal("unverified", preview.GetProperty("steamEvidence").GetString());
        Assert.Equal(other.ToString(), preview.GetProperty("duplicateGameId").GetString());
        var lookup = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync" &&
            call.Arguments[1] is FindOptions<GameDetails, ObjectId?>);
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(args);
        Assert.Equal(game.Id, filter["_id"]["$ne"].AsObjectId);
        Assert.Equal(12, filter["igdbId"].ToInt64());
        var options = (FindOptions<GameDetails, ObjectId?>)lookup.Arguments[1];
        Assert.Contains("_id", options.Projection.Render(args).Document!.ToString());
        using var response = await Confirm(client, game, preview);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
    }

    [Theory]
    [InlineData("app")]
    [InlineData("blocked")]
    [InlineData("type")]
    public async Task ConflictingAppsNonGamesAndBlacklistedProductsNeverGenerateAPreview(string reason)
    {
        using var provider = new Provider("999");
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = Seed(host);
        if (reason == "blocked") EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, 101);
        if (reason == "type") game.Type = "dlc";
        using var response = await admin.PostAsJsonAsync(Link(game) + "-preview",
            new { igdbId = 12, expectedRevision = game.EditRevision, expectedRootId = game.Id.ToString() });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(reason == "app" ? 1 : 0, provider.Requests);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("duplicate")]
    [InlineData("registry")]
    [InlineData("root")]
    [InlineData("issuer")]
    [InlineData("admin")]
    [InlineData("edition")]
    public async Task SteamPreviewIsBoundToTheActorAndCurrentCatalog(string change)
    {
        using var provider = new Provider();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = Seed(host);
        var preview = await Preview(admin, game);
        if (change == "blocked") EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, 101);
        if (change == "duplicate") EndpointHost.Find<GameDetails, ObjectId?>(host.Games, ObjectId.GenerateNewId());
        if (change == "registry") host.Services.GetRequiredService<PlatformRegistry>()
            .Publish(new PlatformDocument("registry", 99, PlatformSeed.Create()));
        if (change == "root")
        {
            var merges = host.Services.GetRequiredService<IMongoClient>().GetDatabase("NH-Games")
                .GetCollection<GameMergeState>("gameMerges");
            var state = new GameMergeState();
            state.Parents.Add(game.Id.ToString(), ObjectId.GenerateNewId());
            EndpointHost.Find(Mock.Get(merges), state);
        }
        if (change == "edition") SaveResult(host, 0); // A concurrent worker linked this edition first.
        using var actor = change switch
        {
            "admin" => await host.ClientAsync(Actor.Member, group: "nerdhub-admins"),
            "issuer" => await host.ClientAsync(Actor.Admin, issuer: "https://elsewhere.invalid"),
            _ => null
        };
        using var response = await Confirm(actor ?? admin, game, preview);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        if (change != "edition") Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
    }

    [Fact]
    public async Task ReviewQueueAndEditorAreAdminOnlyAndShowCandidatesForMergedChildren()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = Seed(host);
        var root = ObjectId.GenerateNewId();
        var state = new GameMergeState();
        state.Parents.Add(game.Id.ToString(), root);
        var merges = host.Services.GetRequiredService<IMongoClient>().GetDatabase("NH-Games")
            .GetCollection<GameMergeState>("gameMerges");
        EndpointHost.Find(Mock.Get(merges), state);
        EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, 321);
        host.Games.Setup(collection => collection.CountDocumentsAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(21);
        var page = await admin.GetFromJsonAsync<JsonElement>(Queue + "&page=3");
        Assert.Equal(2, page.GetProperty("page").GetInt32());
        Assert.Equal(21, page.GetProperty("total").GetInt32());
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.False(row.GetProperty("canBlacklist").GetBoolean());
        Assert.Equal("ambiguous", row.GetProperty("steamIgdbStatus").GetString());
        Assert.Equal(game.SteamIgdbCandidates, row.GetProperty("steamIgdbCandidates").Deserialize<long[]>());
        var read = Assert.Single(host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
        var steps = ((PipelineDefinition<GameDetails, GameDetails>)read.Arguments[0])
            .Render(EndpointHost.RenderArgs(host.Games)).Documents;
        var match = steps[0]["$match"];
        Assert.Contains("321", match.ToString());
        Assert.DoesNotContain(game.Id.ToString(), match.ToString());
        Assert.Contains("ambiguous", steps.Single(stage => stage.Contains("$set")).ToString());
        Assert.Equal(-1, steps.Single(stage => stage.Contains("$sort"))["$sort"]["needsReview"].ToInt32());
        Assert.Equal(20, steps[^2]["$skip"].ToInt32());
        Assert.Equal(20, steps[^1]["$limit"].ToInt32());
        var path = $"/api/Games/by-id/{game.Id}";
        var editor = await admin.GetFromJsonAsync<JsonElement>(path + "/editor");
        Assert.Equal(root.ToString(), editor.GetProperty("rootId").GetString());
        Assert.Equal(game.SteamIgdbCandidates, editor.GetProperty("steamIgdbCandidates").Deserialize<long[]>());
        Assert.False(editor.GetProperty("edition").TryGetProperty("steamIgdbCandidates", out _));
        using var member = await host.ClientAsync(Actor.Member);
        using var forbidden = await member.GetAsync(Queue);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.DoesNotContain("steamIgdb", await member.GetStringAsync(path));
    }

    private sealed class Provider(string? appId = "101") : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.Host == "id.twitch.tv")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new { access_token = "fixture", expires_in = 3600 }) });
            Requests++;
            var products = new List<object>();
            if (appId != null)
                products.Add(new { game = 12, uid = appId, external_game_source = new { id = 1, name = "Steam" } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new
                {
                    id = 12, name = "PEAK on IGDB", game_type = new { type = "Main Game" },
                    summary = "Provider text", platforms = new[] { new { name = "Nintendo Switch" } },
                    cover = new { image_id = "co123", width = 600, height = 900 }, external_games = products,
                    websites = new[] { new { url = "https://www.nintendo.com/us/store/products/example-switch/" } }
                } })
            });
        }
    }
}
