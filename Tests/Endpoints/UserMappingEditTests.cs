using System.Net;
using System.Net.Http.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public class UserMappingEditTests
{
    private const string Path = "/api/Games/add-or-update-user-mapping";
    private const string Steam = "76561198000000001";
    private const string Alt = "76561198000000002";
    private const string Discord = "1000000000000000001";
    private static readonly UserMappingSnapshot Original = new(Steam, "Player", null, Discord, null);

    private static void NoMatch(EndpointHost host) =>
        host.Mappings.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<UserMapping>>(),
                It.IsAny<UpdateDefinition<UserMapping>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, null));

    private static BsonDocument WriteFilter(EndpointHost host)
    {
        var write = Assert.Single(host.Mappings.Invocations, call => call.Method.Name == "UpdateOneAsync");
        Assert.False((write.Arguments[2] as UpdateOptions)?.IsUpsert == true);
        return ((FilterDefinition<UserMapping>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Mappings));
    }

    [Theory]
    [InlineData(null, Discord)]
    [InlineData(Discord, null)]
    [InlineData(Discord, "1000000000000000002")]
    public async Task StaleEditsCompareOriginalIdsAndNamesInTheWrite(string? original, string? next)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        NoMatch(host);
        var edit = new UserMappingEdit("Updated", Steam, "Changed", next, Original with { DiscordId = original });
        using var response = await admin.PostAsJsonAsync(Path, edit);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var filter = WriteFilter(host);
        Assert.Equal(Steam, filter["steamId"].AsString);
        Assert.Equal(original, filter["discordId"].IsBsonNull ? null : filter["discordId"].AsString);
        Assert.Equal(Original.Username, filter["username"].AsString);
        Assert.True(filter["nickname"].IsBsonNull);
        Assert.Equal(new BsonArray { BsonNull.Value, Steam }, filter["primarySteamId"]["$in"]);
    }

    [Fact]
    public async Task AttachingSteamOnlyMatchesTheReviewedDiscordOnlyRecord()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var edit = new UserMappingEdit("Updated", Steam, null, Discord, Original with { SteamId = null });
        using var response = await admin.PostAsJsonAsync(Path, edit);
        response.EnsureSuccessStatusCode();
        var filter = WriteFilter(host);
        Assert.True(filter["steamId"].IsBsonNull);
        Assert.Equal(Discord, filter["discordId"].AsString);
        Assert.False(filter.Contains("$or"));
    }

    [Fact]
    public async Task TheOriginalIdentityCannotBeReplacedOrAnExistingAltAssignedADiscordId()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var edit = new UserMappingEdit("Updated", Steam, null, Discord, Original);
        foreach (var invalid in new[] {
            edit with { SteamId = Alt },
            edit with { Expected = Original with { SteamId = null }, DiscordId = "2" },
            edit with { Expected = Original with { PrimarySteamId = Alt, DiscordId = null } },
            edit with { Expected = Original with { PrimarySteamId = Alt }, DiscordId = null }
        })
        {
            using var response = await admin.PostAsJsonAsync(Path, invalid);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        using var partial = await admin.PostAsJsonAsync(Path, new { edit.Username, SteamId = Steam, expected = new { SteamId = Steam } });
        Assert.Equal(HttpStatusCode.BadRequest, partial.StatusCode);
        Assert.DoesNotContain(host.Mappings.Invocations, call => call.Method.Name is "UpdateOneAsync" or "InsertOneAsync");
    }

    [Fact]
    public async Task CreatingAnAccountUsesInsertAndLegacyClientsCanStillUpsert()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var edit = new UserMappingEdit("New", Steam, CreateOnly: true);
        using var added = await admin.PostAsJsonAsync(Path, edit);
        added.EnsureSuccessStatusCode();
        Assert.Single(host.Mappings.Invocations, call => call.Method.Name == "InsertOneAsync");
        using var legacy = await admin.PostAsJsonAsync(Path, new { SteamId = Steam, Username = "Updated" });
        legacy.EnsureSuccessStatusCode();
        var write = Assert.Single(host.Mappings.Invocations, call => call.Method.Name == "UpdateOneAsync");
        Assert.True(((UpdateOptions)write.Arguments[2]).IsUpsert);
    }

    [Fact]
    public async Task SteamOnlyPrimaryReservesItselfAndOnlyAcceptsAnUnlinkedAlt()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = Alt, Username = "Player" });
        host.Mappings.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<UserMapping>>(),
                It.IsAny<UpdateDefinition<UserMapping>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        using var response = await admin.PutAsJsonAsync($"/api/Games/accounts/{Alt}/primary", new { primarySteamId = Steam });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var filters = host.Mappings.Invocations.Where(call => call.Method.Name == "UpdateOneAsync")
            .Select(call => ((FilterDefinition<UserMapping>)call.Arguments[0]).Render(EndpointHost.RenderArgs(host.Mappings)))
            .ToArray();
        Assert.Equal(2, filters.Length);
        Assert.Equal(Steam, filters[0]["steamId"].AsString);
        Assert.False(filters[0].Contains("discordId"));
        Assert.Equal(new BsonArray { BsonNull.Value, Steam }, filters[0]["primarySteamId"]["$in"]);
        Assert.Equal(Alt, filters[1]["steamId"].AsString);
        Assert.Equal(new BsonArray { BsonNull.Value, "" }, filters[1]["discordId"]["$in"]);
    }

    [Fact]
    public async Task AChangedPrimaryCannotReceiveAnAlternateFromAnOutdatedDialog()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = Alt, Username = "Player" });
        NoMatch(host);
        using var response = await admin.PutAsJsonAsync($"/api/Games/accounts/{Alt}/primary", new
        {
            primarySteamId = Steam, expected = Original with { SteamId = Alt, DiscordId = null }, expectedPrimary = Original
        });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var filter = WriteFilter(host).ToJson();
        Assert.Contains(Discord, filter);
        Assert.Contains(Steam, filter);
        Assert.Contains(Original.Username, filter);
    }
}
