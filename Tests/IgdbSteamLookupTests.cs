using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using NerdHub.Services;

namespace NerdHub.Tests;

public sealed class IgdbSteamLookupTests
{
    [Fact]
    public async Task OnlyTheRequestedSteamUidsCanIdentifyGames()
    {
        using var provider = new Provider(_ => Reply("""
            [
              {"id":1, "uid":"42", "external_game_source":{"name":"Steam"}, "game":121},
              {"id":2, "uid":"42", "external_game_source":{"name":"steam"}, "game":121},
              {"id":3, "uid":"42", "external_game_source":{"name":"GOG"}, "game":122},
              {"id":4, "uid":"42", "external_game_source":{"name":"Steam Workshop"}, "game":123},
              {"id":5, "uid":"42", "category":1, "game":124},
              {"id":6, "uid":"0042", "external_game_source":{"name":"Steam"}, "game":125},
              {"id":7, "uid":"42 ", "external_game_source":{"name":"Steam"}, "game":126},
              {"id":8, "uid":"43", "external_game_source":{"name":"Steam"}, "game":127},
              {"id":9, "uid":"2147483647", "external_game_source":{"name":"Steam"}, "game":4294967296}
            ]
            """));
        var client = provider.Client();
        Assert.Empty(await client.SteamGameIds([0, -1], default));
        Assert.Empty(provider.Queries);
        var matches = await client.SteamGameIds([42, 42, 0, -1, 44, int.MaxValue], default);
        Assert.Equal(2, matches.Count);
        Assert.Equal([121L], matches[42]);
        Assert.Equal([4294967296L], matches[int.MaxValue]);
        var query = Assert.Single(provider.Queries);
        Assert.Contains("""where external_game_source.name ~ "Steam" & (uid = "42" | uid = "44" | uid = "2147483647")""", query);
        Assert.Contains("sort id asc; limit 500; offset 0;", query);
        Assert.DoesNotContain("category", query);
        Assert.DoesNotContain("search", query);
    }

    [Fact]
    public async Task LargeLibrariesUseBoundedBatchesAndKeepResponsesInTheirOwnBatch()
    {
        using var provider = new Provider(page => Reply(page == 0
            ? """[{"id":1,"uid":"101","game":5,"external_game_source":{"name":"Steam"}}]"""
            : """[{"id":2,"uid":"101","game":6,"external_game_source":{"name":"Steam"}}]"""));
        var matches = await provider.Client().SteamGameIds(Enumerable.Range(1, 101).Append(3), default);
        Assert.Equal([6L], Assert.Single(matches).Value);
        Assert.Equal(2, provider.Queries.Count);
        Assert.Contains("uid = \"100\"", provider.Queries[0]);
        Assert.DoesNotContain("uid = \"101\"", provider.Queries[0]);
        Assert.Contains("(uid = \"101\")", provider.Queries[1]);
    }

    [Fact]
    public async Task AdditionalPagesCanChangeAUniqueMatchIntoAConflict()
    {
        using var provider = new Provider(page => page == 0 ? FullPage(0) : Reply("""
            [
              {"id":501,"uid":"42","game":15,"external_game_source":{"name":"Steam"}},
              {"id":502,"uid":"42","game":16,"external_game_source":{"name":"Steam"}}
            ]
            """));
        var matches = await provider.Client().SteamGameIds([42], default);
        Assert.Equal([15L, 16L, 121L], matches[42]);
        Assert.Equal(2, provider.Queries.Count);
        Assert.EndsWith("offset 500;", provider.Queries[1]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{")]
    [InlineData("""[{"id":500,"uid":"42","game":121,"external_game_source":{"name":"Steam"}}]""")]
    [InlineData("""[{"id":501,"uid":"42","game":0,"external_game_source":{"name":"Steam"}}]""")]
    [InlineData("""[{"id":501,"uid":"42","external_game_source":{"name":"Steam"}}]""")]
    public async Task APartialOrOverlappingResultCannotBeTreatedAsUnique(string second)
    {
        using var provider = new Provider(page => page == 0 ? FullPage(0) : Reply(second));
        await Assert.ThrowsAsync<IgdbUnavailableException>(() => provider.Client().SteamGameIds([42], default));
        Assert.Equal(2, provider.Queries.Count);
    }

    [Fact]
    public async Task AnEndlessResultFailsAtThePageLimit()
    {
        using var provider = new Provider(FullPage);
        await Assert.ThrowsAsync<IgdbUnavailableException>(() => provider.Client().SteamGameIds([42], default));
        Assert.Equal(10, provider.Queries.Count);
    }

    [Fact]
    public async Task RateLimitsRemainRetryableAndCallerCancellationStopsFurtherRequests()
    {
        using var provider = new Provider(page => page == 0 ? FullPage(0) : new(HttpStatusCode.TooManyRequests));
        var client = provider.Client();
        var error = await Assert.ThrowsAsync<IgdbUnavailableException>(() => client.SteamGameIds([42], default));
        Assert.Contains("rate limiting", error.Message);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SteamGameIds([42], cancelled.Token));
        Assert.Equal(2, provider.Queries.Count);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"id":121,"involved_companies":[null]}]""")]
    [InlineData("""[{"id":121,"genres":[null]}]""")]
    [InlineData("""[{"id":121,"external_games":[null]}]""")]
    [InlineData("""[{"id":121,"artworks":[null]}]""")]
    [InlineData("""[{"id":121},{"id":121}]""")]
    [InlineData("""[{"id":123}]""")]
    [InlineData("""[{"id":0}]""")]
    public async Task CorruptGameIdsFailTheBatchBeforeReplacingAnyStoresOrArtwork(string response)
    {
        using var provider = new Provider(_ => Reply(response), "games");
        var client = provider.Client();
        await Assert.ThrowsAsync<IgdbUnavailableException>(() => client.Stores([121], default));
        await Assert.ThrowsAsync<IgdbUnavailableException>(() => client.ArtBatch([121], default));
    }

    [Fact]
    public async Task BadSearchRowsBecomeProviderErrorsInsteadOfIncompleteSuggestions()
    {
        using var provider = new Provider(_ => Reply("""[{"name":"main","result":[null]}]"""), "multiquery");
        await Assert.ThrowsAsync<IgdbUnavailableException>(() => provider.Client().Search("Example", default));
    }

    [Fact]
    public async Task PartialBatchesRemainScopedAndNeverSilentlyTruncateTheRequestedList()
    {
        using var provider = new Provider(page => Reply(page == 0 ? "[]" : """[{"id":21}]"""), "games");
        var client = provider.Client();
        Assert.Empty(await client.ArtBatch([0, -1], default));
        var matches = await client.ArtBatch(Enumerable.Range(1, 21).Select(id => (long)id), default);
        Assert.Equal(21, Assert.Single(matches).Id);
        Assert.Equal(2, provider.Queries.Count);
        Assert.Contains("where id = (21); limit 20;", provider.Queries[1]);
    }

    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage FullPage(int page) => Reply(JsonSerializer.Serialize(
        Enumerable.Range(500 * page + 1, 500).Select(id => new { id, uid = "42", game = 121, external_game_source = new { name = "Steam" } })));

    private sealed class Provider(Func<int, HttpResponseMessage> response, string endpoint = "external_games") : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Queries { get; } = [];
        public IgdbClient Client() => new(this, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Igdb:ClientId"] = "fixture", ["Igdb:ClientSecret"] = "fixture" }).Build(),
            new Clock());

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "id.twitch.tv") return Reply("""{"access_token":"fixture","expires_in":300}""");
            Assert.Equal("https://api.igdb.com/v4/" + endpoint, request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
            Queries.Add(await request.Content!.ReadAsStringAsync(token));
            return response(Queries.Count - 1);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private int _seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(++_seconds);
    }
}
