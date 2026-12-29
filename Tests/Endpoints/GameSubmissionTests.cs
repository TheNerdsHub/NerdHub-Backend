using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class GameSubmissionTests
{
    private const string Path = "/api/Games/submissions";
    private const string Primary = "76561198000000001";
    private const string Alternate = "76561198000000002";

    private static MultipartFormDataContent Form() => new()
    {
        { new StringContent("Arcade Racer"), "Name" },
        { new StringContent("Arcade"), "Platform" }
    };

    [Fact]
    public void SuggestionsCombineEditionsAndAliasesAndKeepDistinctTitles()
    {
        var map = new PlatformMap(PlatformSeed.Create());
        var main = new GameDetails { Name = "Hidden Racer" };
        var edition = new GameDetails
        {
            Name = "Hidden Rácer™ Deluxe", PlatformName = "Windows", Appid = 42, IgdbId = 123,
            SearchAliases = ["HRD", "Hidden Racer"],
        };
        var other = new GameDetails { Name = "Hidden Racer 2", SearchAliases = ["HRD"] };
        var state = new GameMergeState { Parents = { [edition.Id.ToString()] = main.Id } };
        var catalog = new GameSubmissionCatalog([main, edition, other], state);
        Assert.Equal(2, catalog.Find("hrd", null, null, null, map).Length);
        Assert.Equal(2, catalog.Find("Hidden racer", null, null, null, map).Length);
        var same = Assert.Single(catalog.Find("Hidden Racer Deluxe", "windows", null, null, map));
        Assert.Equal(main.Id.ToString(), same.Id);
        Assert.Equal(edition.Name, same.MatchedAs);
        Assert.True(same.Duplicate);
        Assert.False(Assert.Single(catalog.Find("Hidden Racer Deluxe", "Arcade", null, null, map)).Duplicate);
        Assert.Equal("Similar spelling", Assert.Single(catalog.Find("Hidden Rcaer Deluxe", null, null, null, map)).Reason);
        Assert.Empty(catalog.Find("Hidden racer 3", null, null, null, map));
        Assert.True(Assert.Single(catalog.Find(null, null, 42, null, map)).Duplicate);
        Assert.True(Assert.Single(catalog.Find(null, null, null, 123, map)).Duplicate);
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("changed", false)]
    [InlineData("pending", false)]
    [InlineData("discord", false)]
    [InlineData("none", false)]
    public async Task ACurrentSteamApprovalAddsThePrimaryAndOtherMembersUseANamedOwner(string state, bool linked)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        EndpointHost.Find(host.Mappings,
            new UserMapping { Username = "Player", Nickname = "Ace", SteamId = Primary, DiscordId = "42" },
            new UserMapping { Username = "Alternate", SteamId = Alternate, PrimarySteamId = Primary });
        if (state != "none")
        {
            var now = DateTime.UtcNow;
            var link = new ProviderLink(state == "discord" ? "discord" : "steam", state == "discord" ? "42" : Alternate,
                now, false, null, null, state == "pending" ? null : now,
                state == "changed" ? ["steam:" + Alternate] : ["steam:" + Primary, "steam:" + Alternate, "discord:42"]);
            EndpointHost.Find(host.Connections, new MemberConnections("member", "private login", 1, [link], []));
        }
        var preview = await member.GetFromJsonAsync<JsonElement>(Path);
        Assert.Equal(linked, preview.GetProperty("linked").GetBoolean());
        Assert.Equal(linked ? "Ace" : "NerdHub member", preview.GetProperty("owner").GetString());
        using var form = Form();
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        if (linked)
        {
            Assert.Null(game.ManualOwners);
            Assert.Equal(Primary, Assert.Single(game.OwnedBy!.SteamId!));
        }
        else
        {
            Assert.Null(game.OwnedBy?.SteamId);
            Assert.Equal("NerdHub member", Assert.Single(game.ManualOwners!).Name);
        }
    }

    [Theory]
    [InlineData("ExistingGameId")]
    [InlineData("LibrarySource")]
    [InlineData("LibraryGameId")]
    [InlineData("Owners[0].SteamId")]
    [InlineData("Owners[7].Name")]
    [InlineData("OwnerLinks[0].Platform")]
    [InlineData("SearchAliases")]
    public async Task MemberSubmissionsRejectPrivilegedFields(string key)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        using var form = Form();
        form.Add(new StringContent(Primary), key);
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name is "InsertOneAsync" or "FindOneAndUpdateAsync");
    }

    [Fact]
    public async Task AnUnpublishedImportBlocksManualCreationEvenWithACachedEmptySuggestionList()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        var suggestions = Path + "/suggestions?title=Arcade+Racer&platform=Arcade";
        Assert.Empty((await member.GetFromJsonAsync<JsonElement[]>(suggestions))!);
        EndpointHost.Find(host.Games, new GameDetails { Name = "Arcade-Rácer™", LibrarySource = "arcade" });
        using var form = Form();
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name is "InsertOneAsync" or "FindOneAndUpdateAsync");
    }

    [Fact]
    public async Task DuplicateNamesAreRecheckedAfterAnEarlierSuggestionAndProviderMatchesSkipExternalCalls()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        using var form = Form();
        form.Add(new StringContent("false"), "AddMe");
        Assert.Empty((await member.GetFromJsonAsync<JsonElement[]>(Path + "/suggestions?title=arcade"))!);
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Null(game.OwnedBy?.SteamId);
        Assert.Null(game.ManualOwners);
        EndpointHost.Find(host.Games, game);
        using var duplicate = await member.PostAsync(Path, Form());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        EndpointHost.Find<GameDetails, BsonDocument>(host.Games, new BsonDocument("_id", game.Id));
        foreach (var provider in new[] { "AppId", "IgdbId" })
        {
            using var providerForm = new MultipartFormDataContent { { new StringContent("42"), provider } };
            using var result = await member.PostAsync(Path, providerForm);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        }
        Assert.Empty(host.SteamRequests);
        Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync");
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
    }

    [Fact]
    public async Task SteamSubmissionCanOnlyInsertAndCannotOverrideProviderMetadata()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"42":{"success":true,"data":{"type":"game","name":"Offline Racer"}}}""")
        };
        host.Games.Setup(collection => collection.FindOneAndUpdateAsync(
                It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<UpdateDefinition<GameDetails>>(),
                It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GameDetails { Name = "Offline Racer" });
        using var invalid = Form();
        invalid.Add(new StringContent("42"), "AppId");
        Assert.Equal(HttpStatusCode.BadRequest, (await member.PostAsync(Path, invalid)).StatusCode);
        using var form = new MultipartFormDataContent { { new StringContent("42"), "AppId" } };
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
        var render = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(render);
        Assert.False(filter["_id"]["$exists"].AsBoolean);
        var stages = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(render).ToString();
        Assert.Contains("Offline Racer", stages);
        Assert.Contains("NerdHub member", stages);
    }
}
