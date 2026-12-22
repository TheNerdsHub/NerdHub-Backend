using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class GameMetadataTests
{
    [Fact]
    public async Task AnAdminCanReviewAndLinkMetadataForAnExistingPlayniteGame()
    {
        using var igdb = new FixtureIgdb();
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", LibrarySource = "GOG", IsPlayniteImport = true };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(collection => collection.CountDocumentsAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var queue = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/unlinked");
        Assert.True(queue.GetProperty("igdbEnabled").GetBoolean());
        Assert.Equal(game.Id.ToString(), queue.GetProperty("items")[0].GetProperty("id").GetString());
        var list = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var unlinked = ((FilterDefinition<GameDetails>)list.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.True(unlinked["igdbId"].IsBsonNull);
        Assert.Contains("needsSteamMetadata", unlinked.ToString());

        var matches = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/igdb?title=Offline%20Racer");
        Assert.Equal(42, matches[0].GetProperty("id").GetInt64());
        Assert.Equal("PC", matches[0].GetProperty("platforms")[0].GetString());
        Assert.Equal(2000, matches[0].GetProperty("year").GetInt32());

        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        using var response = await admin.PostAsJsonAsync($"/api/Games/metadata/by-id/{game.Id}/igdb", new { igdbId = 42 });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1, igdb.TokenRequests);
        Assert.Equal(2, igdb.GameRequests.Count);
        Assert.Contains("search \"Offline Racer\";", igdb.GameRequests[0]);
        Assert.Contains("where id = 42;", igdb.GameRequests[1]);

        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(game.Id, filter["_id"].AsObjectId);
        Assert.True(filter["igdbId"].IsBsonNull);
        var update = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games));
        var fields = update.AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal(42, fields["igdbId"].ToInt64());
        Assert.Equal("$shortDescription", fields["shortDescription"]["$cond"][2].AsString);
        Assert.Equal("$headerImage", fields["headerImage"]["$cond"][2].AsString);
        Assert.Equal("2000-01-01", fields["releaseDate"]["$ifNull"][1]["$literal"]["date"].AsString);
        Assert.False(fields.Contains("name"));
        Assert.False(fields.Contains("ownedBy"));
    }

    private sealed class FixtureIgdb : HttpMessageHandler
    {
        public int TokenRequests { get; private set; }
        public List<string> GameRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (request.RequestUri?.Host == "id.twitch.tv")
            {
                TokenRequests++;
                var credentials = await request.Content!.ReadAsStringAsync(token);
                Assert.Contains("grant_type=client_credentials", credentials);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"fixture","expires_in":3600}""") };
            }

            Assert.Equal("https://api.igdb.com/v4/games", request.RequestUri?.AbsoluteUri);
            Assert.Equal("fixture-igdb", Assert.Single(request.Headers.GetValues("Client-ID")));
            Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
            GameRequests.Add(await request.Content!.ReadAsStringAsync(token));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    [{"id":42,"name":"Offline Racer","slug":"offline-racer","summary":"A racing game.",
                      "first_release_date":946684800,"cover":{"image_id":"co123"},
                      "genres":[{"id":10,"name":"Racing"}],"platforms":[{"id":6,"name":"PC"}]}]
                    """)
            };
        }
    }
}
