using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class GameArtworkLookupTests
{
    [Fact]
    public async Task BotLookupsReceiveTheSelectedImagesAndCreditsWithoutTheBinaryUploads()
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Bot);
        var game = new GameDetails { Name = "Polar", Appid = 101 };
        var cover = $"/api/Games/by-id/{game.Id}/cover?slot=";
        game.HeaderImage = cover + "header";
        game.PortraitImage = cover + "portrait";
        game.HeaderArt = new("SteamGridDB", "1", 920, 430) { Author = "Sky" };
        game.PortraitArt = new("SteamGridDB", "2", 600, 900) { Author = "Water" };
        game.ManualCover = [1];
        game.ManualPortrait = [2];
        EndpointHost.Find(host.Games, game);
        EndpointHost.Aggregate(host.Games, game);
        foreach (var suffix in new[] { "?name=Polar", "?appId=101", "/random" })
        {
            var body = await client.GetFromJsonAsync<JsonElement>("/api/game-lookup" + suffix);
            var result = body.GetProperty("game");
            Assert.Equal(game.HeaderImage, result.GetProperty("headerImage").GetString());
            Assert.Equal(game.PortraitImage, result.GetProperty("portraitImage").GetString());
            Assert.Equal("Sky", result.GetProperty("headerCredit").GetProperty("author").GetString());
            Assert.Equal("Water", result.GetProperty("portraitCredit").GetProperty("author").GetString());
            Assert.False(result.TryGetProperty("manualCover", out _) || result.TryGetProperty("manualPortrait", out _));
        }

        var query = Assert.Single(host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
        var pipeline = ((PipelineDefinition<GameDetails, GameDetails>)query.Arguments[0])
            .Render(EndpointHost.RenderArgs(host.Games)).Documents;
        var fields = pipeline.Single(stage => stage.Contains("$project"))["$project"].AsBsonDocument;
        foreach (var name in new[] { "headerImage", "portraitImage", "headerArt", "portraitArt" })
            Assert.True(fields.Contains(name));
        Assert.False(fields.Contains("manualCover") || fields.Contains("manualPortrait"));
    }
}
