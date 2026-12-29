using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class StoreSuggestionTests
{
    [Fact]
    public void ConflictingProductsOfTheLinkedGameStayReviewOnlyAndRespectEachExclusion()
    {
        var source = JsonSerializer.Deserialize<IgdbGame>("""
            {"id":42,"name":"Two editions","game_type":{"type":"Main Game"},"external_games":[
              {"game":42,"external_game_source":{"name":"Steam"},"uid":"100"},
              {"game":42,"external_game_source":{"name":"Steam"},"uid":"101"},
              {"game":42,"external_game_source":{"name":"Steam"},"uid":"102","countries":[250]},
              {"game":43,"external_game_source":{"name":"Steam"},"uid":"103"}
            ]}
            """, JsonSerializerOptions.Web)!;
        var map = new PlatformMap(PlatformSeed.Create());
        var edition = new GameDetails { IgdbId = source.Id };
        Assert.Empty(source.Listings(map));
        var review = IgdbClient.ReviewStores(edition, map, source, source.Name, []);
        Assert.Equal(["https://store.steampowered.com/app/100", "https://store.steampowered.com/app/101"],
            review.Candidates.Select(row => row.Url));
        Assert.All(review.Candidates, row => Assert.Equal("Multiple products", row.Reason));
        var discovery = source.Discover(map);
        Assert.Equal(["Steam"], StorePrices.NeedsReview(edition, map, discovery));
        edition.ExcludedStoreIds = ["steam"];
        Assert.Empty(IgdbClient.ReviewStores(edition, map, source, source.Name, []).Candidates);
        Assert.Empty(StorePrices.NeedsReview(edition, map, discovery));
        edition.ExcludedStoreIds = [];
        edition.Appid = 100;
        Assert.Empty(StorePrices.NeedsReview(edition, map, discovery));
        edition.Appid = null;
        edition.ManualFields = ["storefronts"];
        edition.Storefronts = [new("Steam", null, review.Candidates[0].Url, 0)];
        Assert.Empty(StorePrices.NeedsReview(edition, map, discovery));
    }

    [Fact]
    public async Task ReviewChecksRevisionThenUsesExplicitRelationshipsAndExactTitlesWithoutWriting()
    {
        using var api = new Provider();
        using var host = new EndpointHost(igdb: api);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails
        {
            EditRevision = 8, IgdbId = 42, Appid = 550, ExcludedStoreIds = ["epic"],
            Storefronts = [new("GOG", null, "https://www.gog.com/en/game/local", 2)],
            ManualFields = ["storefronts"]
        };
        EndpointHost.Find(host.Games, game);
        var url = $"/api/Games/by-id/{game.Id}/store-suggestions?expectedRevision=";
        Assert.Equal(HttpStatusCode.Conflict, (await admin.GetAsync(url + "7")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(url + "8&title=" + new string('x', 201))).StatusCode);
        Assert.Empty(api.Requests);

        using var response = await admin.GetAsync(url + "8");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<StoreReview>())!;
        Assert.Equal(2, api.Requests.Count);
        Assert.Contains("ports", api.Requests[0]);
        Assert.Contains("where id = (50)", api.Requests[1]);
        Assert.Contains("where version_parent = 42", api.Requests[1]);
        Assert.Contains("search \"Snow & Ice\"", api.Requests[1]);
        Assert.Equal(["Related port", "Related edition", "Title match only"], result.Candidates.Select(item => item.Reason));
        Assert.Equal(["nintendo", "playstation", "googleplay"], result.Candidates.Select(item => item.StoreId));
        Assert.Equal([50L, 51L, 52L], result.Candidates.Select(item => item.IgdbId));
        Assert.Equal(["Nintendo Switch"], result.Candidates[0].Platforms);
        Assert.DoesNotContain(result.Searches, link => link.StoreId is "steam" or "epic" or "gog");
        Assert.Contains(result.Searches, link => link.StoreId == "googleplay" && link.Url.Contains("Snow%20%26%20Ice"));
        Assert.All(host.Games.Invocations, call => Assert.DoesNotContain("Update", call.Method.Name));
        Assert.Equal(42, game.IgdbId);
        Assert.Equal("GOG", Assert.Single(game.Storefronts).Name);
    }

    [Fact]
    public async Task LinkedAddonsDoNotInheritTheBaseGameOrTitleMatch()
    {
        using var api = new Provider();
        using var host = new EndpointHost(igdb: api);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { IgdbId = 55 };
        EndpointHost.Find(host.Games, game);
        var review = await admin.GetFromJsonAsync<StoreReview>($"/api/Games/by-id/{game.Id}/store-suggestions");
        Assert.Empty(review!.Candidates);
        Assert.Single(api.Requests);
    }

    private sealed class Provider : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
            if (request.RequestUri?.Host == "id.twitch.tv")
                return Reply("""{"access_token":"test","expires_in":3600}""");
            var query = await request.Content!.ReadAsStringAsync(token);
            Requests.Add(query);
            if (query.Contains("where id = 55;"))
                return Reply("""[{"id":55,"name":"Snow & Ice","parent_game":42,"game_type":{"type":"DLC Addon"}}]""");
            if (request.RequestUri?.AbsolutePath == "/v4/games")
                return Reply("""[{"id":42,"name":"Snow & Ice","ports":[50],"game_type":{"type":"Main Game"}}]""");
            return Reply("""
                [
                  {"name":"title","result":[
                    {"id":52,"name":"Snow & Ice","game_type":{"type":"Main Game"},
                     "websites":[{"url":"https://play.google.com/store/apps/details?id=org.test.ice"}]},
                    {"id":53,"name":"Snow & Ice II","game_type":{"type":"Main Game"},
                     "websites":[{"url":"https://apps.apple.com/us/app/test/id1111111111"}]},
                    {"id":54,"name":"Snow & Ice","game_type":{"type":"DLC Addon"},"parent_game":42,
                     "websites":[{"url":"https://apps.apple.com/us/app/test/id2222222222"}]}
                  ]},
                  {"name":"linked","result":[
                    {"id":50,"name":"Snow & Ice for Switch","game_type":{"type":"Port"},
                     "platforms":[{"name":"Nintendo Switch"}],
                     "websites":[{"url":"https://www.nintendo.com/us/store/products/snow-switch/"},
                                 {"url":"https://www.gog.com/en/game/snow"},
                                 {"url":"https://store.epicgames.com/en-US/p/snow"},
                                 {"url":"https://store.steampowered.com/app/1111"},
                                 {"url":"https://apps.apple.com.unknown.test/us/app/test/id3333333333"}]}
                  ]},
                  {"name":"editions","result":[
                    {"id":51,"name":"Gold Edition","version_parent":42,"game_type":{"type":"Main Game"},
                     "websites":[{"url":"https://store.playstation.com/en-us/product/UP0001-CUSA12345_00-SNOWANDICE001234"}]}
                  ]}
                ]
                """);
        }
    }
}
