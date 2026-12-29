using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

[Collection("mongo-mapping")]
public sealed class OwnerPrivacyTests
{
    private const string Id = "76561198000000001";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuestAndMemberFacetsNeverSharePrivateFields(bool guestFirst)
    {
        using var host = new EndpointHost();
        host.Games.Setup(collection => collection.DistinctAsync(It.IsAny<FieldDefinition<GameDetails, BsonValue>>(),
            It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<DistinctOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => EndpointHost.Cursor<BsonValue>(["label"]));
        using var guest = await host.ClientAsync(Actor.Anonymous);
        using var member = await host.ClientAsync(Actor.Member);
        foreach (var publicRead in new[] { guestFirst, !guestFirst, guestFirst })
        {
            var facets = await (publicRead ? guest : member).GetFromJsonAsync<JsonElement>("/api/catalog/filters");
            Assert.Equal(!publicRead, facets.TryGetProperty("owners", out _));
            Assert.Equal("label", facets.GetProperty("genres")[0].GetString());
        }
        foreach (var key in new[] { "owner", "owners", "Owners", "owners[0]" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync($"/api/catalog?{key}={Id}")).StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetailsExposeCountsAndOnlyReturnIdentitiesToAuthorizedBrowsers(bool oidc)
    {
        using var host = new EndpointHost(oidc);
        var game = new GameDetails
        {
            Appid = 42, OwnedBy = new() { SteamId = [Id] }, ManualOwners = [new("Secret", 5)],
            OwnerLinks = [new(Id, "Steam")], PlaytimeByUser = new() { [Id] = new() { PlaytimeForever = 75 } }
        };
        EndpointHost.Find(host.Games, game);
        foreach (var actor in oidc ? new[] { Actor.Member, Actor.Anonymous, Actor.Admin } : [Actor.Anonymous])
        {
            using var client = await host.ClientAsync(actor);
            var allowed = !oidc || actor != Actor.Anonymous;
            foreach (var path in new[] { "/api/Games/42", $"/api/Games/by-id/{game.Id}" })
            {
                var response = await client.GetAsync(path);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var detail = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(2, detail.GetProperty("ownerCount").GetInt32());
                Assert.Equal(allowed, detail.GetRawText().Contains(Id));
                Assert.Equal(allowed, detail.GetRawText().Contains("Secret"));
                if (!allowed)
                    foreach (var key in new[] { "ownedBy", "manualOwners", "ownerLinks", "ownerPlatforms",
                                 "editableManualOwners", "playtimeByUser", "lastPlayedDate", "totalPlaytimeMinutes" })
                        Assert.False(detail.TryGetProperty(key, out _), key);
            }
        }
    }
}
