using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Controllers;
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
    [InlineData("unreserved", false)]
    [InlineData("discord", false)]
    [InlineData("none", false)]
    public async Task ACurrentSteamApprovalAddsThePrimaryAndOtherMembersUseANamedOwner(string state, bool linked)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        LinkAccount(host, state);
        var preview = await member.GetFromJsonAsync<JsonElement>(Path);
        Assert.Equal(linked, preview.GetProperty("linked").GetBoolean());
        var displayed = preview.GetProperty("owner").GetString();
        if (linked) Assert.Equal("Ace", displayed);
        else Assert.Matches("^NerdHub member [0-9a-f]{12}$", displayed);
        using var form = Form();
        using var response = await member.PostAsync(Path, form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        if (linked)
        {
            Assert.Null(game.ManualOwners);
            Assert.Equal(Primary, Assert.Single(game.OwnedBy!.SteamId!));
            Assert.Equal(new OwnerLink(Primary, "Arcade"), Assert.Single(game.OwnerLinks!));
            Assert.Empty(GameOwnershipMerge.LibraryLinks(game));
        }
        else
        {
            Assert.Null(game.OwnedBy?.SteamId);
            Assert.Equal(displayed, Assert.Single(game.ManualOwners!).Name);
        }
    }

    private static void LinkAccount(EndpointHost host, string state)
    {
        EndpointHost.Find(host.Mappings,
            new UserMapping { Username = "Player", Nickname = "Ace", SteamId = Primary, DiscordId = "42" },
            new UserMapping { Username = "Alternate", SteamId = Alternate, PrimarySteamId = Primary });
        if (state == "none") return;
        var now = DateTime.UtcNow;
        var link = new ProviderLink(state == "discord" ? "discord" : "steam", state == "discord" ? "42" : Alternate,
            now, false, null, null, state == "pending" ? null : now,
            state == "changed" ? ["steam:" + Alternate] : ["steam:" + Primary, "steam:" + Alternate, "discord:42"]);
        EndpointHost.Find(host.Connections, new MemberConnections("member", "private login", 1, [link], [],
            state == "unreserved" ? null : link.Group));
    }

    [Fact]
    public void MissingAndEmailLoginsUseStableDistinctPseudonyms()
    {
        var one = ManualGamesController.SubmissionLabel("private@example.test", "first-subject");
        Assert.Matches("^NerdHub member [0-9a-f]{12}$", one);
        Assert.Equal(one, ManualGamesController.SubmissionLabel(null, "first-subject"));
        Assert.NotEqual(one, ManualGamesController.SubmissionLabel("private@example.test", "second-subject"));
        Assert.Equal("Arcade", ManualGamesController.SubmissionLabel(" Arcade ", "first-subject"));
    }

    [Theory]
    [InlineData("verified", "pending", false)]
    [InlineData("verified", "changed", true)]
    [InlineData("pending", "verified", false)]
    public async Task AChangedOwnerRequiresASecondConfirmationBeforeSaving(string before, string after, bool admin)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(admin ? Actor.Admin : Actor.Member);
        LinkAccount(host, before);
        var preview = await member.GetFromJsonAsync<JsonElement>(Path);
        var stamp = preview.GetProperty("ownerRevision").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", stamp);
        LinkAccount(host, after);
        var route = admin ? "/api/Games/manual" : Path;
        using var stale = Form();
        stale.Add(new StringContent("true"), "AddMe");
        stale.Add(new StringContent(stamp), "ExpectedOwner");
        using var conflict = await member.PostAsync(route, stale);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync");

        var fresh = await member.GetFromJsonAsync<JsonElement>(Path);
        using var confirmed = Form();
        confirmed.Add(new StringContent("true"), "AddMe");
        confirmed.Add(new StringContent(fresh.GetProperty("ownerRevision").GetString()!), "ExpectedOwner");
        using var response = await member.PostAsync(route, confirmed);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        if (after == "verified") Assert.Equal(Primary, Assert.Single(saved.OwnerLinks!).SteamId);
        else Assert.Equal(fresh.GetProperty("owner").GetString(), Assert.Single(saved.ManualOwners!).Name);
    }

    [Fact]
    public async Task AnExplicitAdminOwnerRetainsPlaytimeAndDoesNotReceiveADuplicateSelfLink()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        EndpointHost.Find(host.Mappings, new UserMapping { Username = "Player", SteamId = Primary });
        var now = DateTime.UtcNow;
        var link = new ProviderLink("steam", Primary, now, false, null, null, now, ["steam:" + Primary]);
        EndpointHost.Find(host.Connections, new MemberConnections("admin", "login", 1, [link], [], link.Group));
        using var form = Form();
        form.Add(new StringContent("true"), "AddMe");
        form.Add(new StringContent(Primary), "Owners[0].SteamId");
        form.Add(new StringContent("95"), "Owners[0].PlaytimeMinutes");
        using var response = await admin.PostAsync("/api/Games/manual", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = (GameDetails)Assert.Single(host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Equal(Primary, Assert.Single(game.OwnedBy!.SteamId!));
        Assert.Equal(95, game.PlaytimeByUser![Primary].PlaytimeForever);
        Assert.Null(game.OwnerLinks);
        Assert.Null(game.ManualOwners);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteamSubmissionCanOnlyInsertAndCannotOverrideProviderMetadata(bool linked)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        if (linked) LinkAccount(host, "verified");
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
        var stages = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(render).AsBsonArray;
        Assert.Contains("Offline Racer", stages.ToString());
        if (linked)
        {
            var fields = stages.Last()["$set"];
            var owner = Assert.Single(fields["ownerLinks"]["$literal"].AsBsonArray);
            Assert.Equal(Primary, owner["steamId"].AsString);
            Assert.Equal("Steam", owner["platform"].AsString);
            var index = fields["ownedBy"]["$mergeObjects"].AsBsonArray.Last();
            Assert.Contains(Primary, index["steamId"].ToString());
            Assert.DoesNotContain(Primary, index["libraryOwners"].ToString());
        }
        else Assert.Contains("NerdHub member", stages.ToString());
    }
}
