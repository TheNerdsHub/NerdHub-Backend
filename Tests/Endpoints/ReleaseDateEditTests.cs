using System.Net;
using System.Net.Http.Json;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class ReleaseDateEditTests
{
    [Theory]
    [InlineData("Nov 16, 2004", false)]
    [InlineData(" Winter 2027 ", true)]
    public async Task ComingSoonCanToggleWithoutReformattingTheSavedProviderDate(string original, bool current)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Appid = 42, EditRevision = 5, ReleaseDate = new() { Date = original, ComingSoon = current } };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(games => games.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        using var response = await admin.PostAsJsonAsync($"/api/Games/by-id/{game.Id}/details",
            new { expectedRevision = 5, releaseDate = new { date = original.Trim(), comingSoon = !current } });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var render = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(render);
        Assert.Equal(game.Id, filter["_id"].AsObjectId);
        Assert.Equal(5, filter["editRevision"].ToInt64());
        Assert.Equal(original, filter["releaseDate.date"].AsString);
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(render).AsBsonArray[0]["$set"];
        var date = fields["releaseDate"]["$literal"];
        Assert.Equal(original, date["date"].AsString);
        Assert.Equal(!current, date["comingSoon"].AsBoolean);
        Assert.Contains("$releaseDate", fields["providerDefaults.releaseDate"].ToString());
    }

    [Theory]
    [InlineData("Nov 17, 2004", true, 5, HttpStatusCode.BadRequest)]
    [InlineData("2026-02-30", true, 5, HttpStatusCode.BadRequest)]
    [InlineData("Nov 16, 2004", false, 5, HttpStatusCode.BadRequest)]
    [InlineData("Nov 16, 2004", true, 4, HttpStatusCode.Conflict)]
    public async Task CannotIntroduceOrReuseNonIsoDatesAsANewDate(string date, bool comingSoon, int expectedRevision,
        HttpStatusCode status)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { EditRevision = 5, ReleaseDate = new() { Date = "Nov 16, 2004" } };
        EndpointHost.Find(host.Games, game);
        using var response = await admin.PostAsJsonAsync($"/api/Games/by-id/{game.Id}/details",
            new { expectedRevision, name = "No partial write", releaseDate = new { date, comingSoon } });
        Assert.Equal(status, response.StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
    }
}
