using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamAccountPartyTests : IDisposable
{
    private const string Primary = "76561198000000001";
    private const string Alt = "76561198000000002";
    private const string Friend = "76561198000000003";
    private const string Discord = "100000000000000001";
    private const string FriendDiscord = "100000000000000003";
    private readonly EndpointHost _host = new();

    public SteamAccountPartyTests()
    {
        EndpointHost.Find(_host.Mappings,
            new UserMapping { SteamId = Primary, Username = "Main account", Nickname = "Main player", DiscordId = Discord },
            new UserMapping { SteamId = Alt, Username = "Alt account", PrimarySteamId = Primary },
            new UserMapping { SteamId = Friend, Username = "Friend", DiscordId = FriendDiscord });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedUnverifiedGamesCountCopiesByPerson(bool discordIds)
    {
        EndpointHost.Find(_host.Games,
            new GameDetails { Appid = 401, OwnedBy = new() { SteamId = [Alt, Friend] } },
            new GameDetails { Appid = 402, OwnedBy = new() { SteamId = [Primary, Alt] } });
        string[] participants = discordIds ? [Discord, FriendDiscord] : ["Main account", "Alt account", Friend];
        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared", new
        {
            participants, discordIds, includeUnverified = true
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, result.GetProperty("partySize").GetInt32());
        Assert.Empty(result.GetProperty("unresolved").EnumerateArray());
        Assert.Equal(new[] { Primary, Friend }, result.GetProperty("users").EnumerateArray()
            .Select(user => user.GetProperty("steamId").GetString()));
        var game = Assert.Single(result.GetProperty("games").EnumerateArray());
        Assert.Equal(401, game.GetProperty("appid").GetInt32());
        Assert.Equal(new[] { Primary, Friend }, game.GetProperty("ownerSteamIds").EnumerateArray().Select(id => id.GetString()));

        var lookup = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Contains(Alt, filter.ToString());
    }

    [Theory]
    [InlineData("both", "include", 26, 2)]
    [InlineData("confirmed", "include", 1, 1)]
    [InlineData("unverified", "include", 25, 1)]
    [InlineData("unverified", "off", 1, 1)]
    public async Task GameNightAppliesStatusBeforePagingAndSharing(string status, string mods, int total, int onPage)
    {
        var games = Enumerable.Range(1, 27).Select(i => new GameDetails
        {
            Name = $"Game {i}", Appid = i, OwnedBy = new() { SteamId = [Primary, Friend] },
            Platforms = new() { Windows = true },
            PartyPlay = i == 1 ? new(2, 4, false) : i == 2 ? new(null, null, false) { Solo = true } : null
        }).ToArray();
        EndpointHost.Find(_host.Games, games);
        var plan = new { players = new[] { Primary, Friend }, size = 2, status, mods,
            checkPicks = new[] { games[0].Id.ToString(), games[1].Id.ToString() } };
        using var client = await _host.ClientAsync(Actor.Member);
        using var response = await client.PostAsJsonAsync("/api/party/plan?page=2", plan);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(total, result.GetProperty("total").GetInt32());
        Assert.Equal(total == 25 ? 0 : 1, result.GetProperty("checkedPicks").GetArrayLength());
        Assert.Equal(onPage, result.GetProperty("items").GetArrayLength());
        using var first = await client.PostAsJsonAsync("/api/party/plan", plan);
        var items = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items");
        Assert.Equal(status == "unverified" && mods == "include", items[0].GetProperty("mode").GetProperty("unverified").GetBoolean());
        Assert.DoesNotContain(items.EnumerateArray(), item => item.GetProperty("name").GetString() == "Game 2");
        var excluded = total == 1 ? games[2] : status == "both" ? games[1] : games[0];
        using var share = await client.PostAsJsonAsync("/api/party/shortlists", new { plan, games = new[] { excluded.Id.ToString() } });
        Assert.Equal(HttpStatusCode.Conflict, share.StatusCode);
    }

    [Fact]
    public async Task GameNightResolvesAltCopyAndRejectsSelectingBothAccounts()
    {
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Name = "Host from an alt", Appid = 401, PartyPlay = new(2, 4, true), OwnedBy = new() { SteamId = [Alt] }
        });
        using var client = await _host.ClientAsync(Actor.Member);
        using var duplicate = await client.PostAsJsonAsync("/api/party/plan", new { players = new[] { Primary, Alt }, size = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        using var response = await client.PostAsJsonAsync("/api/party/plan", new { players = new[] { Primary, Friend }, size = 2 });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var game = Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Equal("Main player", game.GetProperty("host").GetString());
        Assert.Equal("Main player", Assert.Single(game.GetProperty("owners").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task BotGameLookupReportsOneOwnerWithCombinedPlaytime()
    {
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 401, OwnedBy = new() { SteamId = [Primary, Alt] }, PlaytimeByUser = new()
            {
                [Primary] = new() { PlaytimeForever = 10 },
                [Alt] = new() { PlaytimeForever = 25 }
            }
        });
        using var client = await _host.ClientAsync(Actor.Bot);
        var result = await client.GetFromJsonAsync<JsonElement>("/api/game-lookup?appId=401");
        var label = Assert.Single(result.GetProperty("ownerLabels").EnumerateObject());
        Assert.Equal(Primary, label.Name);
        Assert.Equal("Main player", label.Value.GetString());
        var game = result.GetProperty("game");
        Assert.Equal(Primary, Assert.Single(game.GetProperty("ownedBy").GetProperty("steamId").EnumerateArray()).GetString());
        var playtime = Assert.Single(game.GetProperty("playtimeByUser").EnumerateObject());
        Assert.Equal(Primary, playtime.Name);
        Assert.Equal(35, playtime.Value.GetProperty("playtime_forever").GetInt32());
    }

    public void Dispose() => _host.Dispose();
}
