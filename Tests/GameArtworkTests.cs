using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class GameArtworkTests
{
    private static readonly IgdbGame Match = JsonSerializer.Deserialize<IgdbGame>("""
        {"id":42,"name":"Sky","cover":{"image_id":"co123","width":600,"height":900},
        "artworks":[{"image_id":"small","width":300,"height":150},
        {"image_id":"logo","width":920,"height":430,"image_type":{"id":2,"name":"Logo"}},
        {"image_id":"animation","width":920,"height":430,"animated":true},
        {"image_id":"../path","width":920,"height":430},
        {"image_id":"cropped","width":1280,"height":720},
        {"image_id":"exact","width":460,"height":215},
        {"image_id":"large","width":920,"height":430}],
        "screenshots":[{"image_id":"ss","width":920,"height":430},{"image_id":"square","width":500,"height":500}]}
        """, JsonSerializerOptions.Web)!;

    [Fact]
    public void StillArtUsesTheClosestCropThenResolutionAndNeverANonImageIdentifier()
    {
        var images = GameArtwork.Candidates(Match);
        Assert.Equal(["large", "exact", "cropped", "ss"], images.Where(row => row.Suitable).Select(row => row.ImageId));
        Assert.DoesNotContain(images, image => image.ImageId is "animation" or "logo" or "../path");
        Assert.Equal("https://images.igdb.com/igdb/image/upload/t_720p/large.jpg", GameArtwork.Header(images)?.Url);
        var noArt = Match with { Artworks = [] };
        Assert.Equal("ss", GameArtwork.Header(GameArtwork.Candidates(noArt))?.ImageId);
        var fallback = noArt with { Screenshots = [] };
        Assert.Equal("co123", GameArtwork.Header(GameArtwork.Candidates(fallback))?.ImageId);
        Assert.Null(GameArtwork.Header(GameArtwork.Candidates(fallback with { Cover = null })));
    }

    [Fact]
    public void OnlyKnownLegacyCoversAndEmptySlotsAreAutomaticReplacementCandidates()
    {
        var game = new GameDetails { IgdbId = 42, HeaderImage = Match.CoverUrl("cover_big") };
        var preview = GameArtwork.Preview(game, Match);
        Assert.Equal("replace", preview.Status);
        Assert.Equal("large", preview.Proposed!.ImageId);
        Assert.Equal(Match.CoverUrl("cover_big"), game.HeaderImage);
        Assert.Null(GameArtwork.Preview(game, Match with { Id = 7 }).Proposed);
        game.HeaderImage = preview.Proposed.Url;
        Assert.Equal("unchanged", GameArtwork.Preview(game, Match).Status);
        game.HeaderImage = "https://cdn.akamai.steamstatic.com/steam/apps/42/header.jpg";
        Assert.Equal("steam", GameArtwork.Preview(game, Match).Status);
        game.HeaderImage = "https://steamstatic.com.example.org/header.jpg";
        Assert.Equal("unverified", GameArtwork.Preview(game, Match).Status);
        game.HeaderImage = null;
        game.ManualCover = [1];
        Assert.Equal("manual", GameArtwork.Preview(game, Match).Status);
        game.ManualCover = null;
        game.ManualFields = ["headerImage"];
        Assert.Null(GameArtwork.Preview(game, Match).Proposed);
    }

    [Fact]
    public async Task SelectedArtworkComparesOnlyTheRequestedEditionsAndRejectsAnIncompleteSample()
    {
        using var provider = new ArtProvider();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var first = new GameDetails { IgdbId = 42 };
        var second = new GameDetails { IgdbId = 72 };
        const string path = "/api/Games/metadata/artwork?";
        var sample = path + $"id={first.Id}&id={second.Id}";
        EndpointHost.Find(host.Games, first, second);
        var result = await admin.GetFromJsonAsync<JsonElement>(sample);
        Assert.Equal(2, result.GetProperty("items").GetArrayLength());
        Assert.Contains("where id = (42,72)", provider.Query);
        provider.Query = null;
        EndpointHost.Find(host.Games, first);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.GetAsync(sample)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(sample + "&id=invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(sample + "&id=" + second.Id)).StatusCode);
        var tooMany = string.Join("&", Enumerable.Range(0, 21).Select(_ => "id=" + MongoDB.Bson.ObjectId.GenerateNewId()));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path + tooMany)).StatusCode);
        Assert.Null(provider.Query);
    }

    [Fact]
    public async Task ExactAndBatchDryRunsUseTheLinkedIdsAndProviderFailureMakesNoWrites()
    {
        using var provider = new ArtProvider();
        using var host = new EndpointHost(igdb: provider);
        using var admin = await host.ClientAsync(Actor.Admin);
        var games = Enumerable.Range(0, 21).Select(i => new GameDetails
            { IgdbId = 42 + i, Name = "Game " + i, HeaderImage = Match.CoverUrl("cover_big") }).ToArray();
        EndpointHost.Find(host.Games, games);
        const string path = "/api/Games/metadata/artwork";
        var preview = await admin.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(20, preview.GetProperty("items").GetArrayLength());
        Assert.Equal(games[19].Id.ToString(), preview.GetProperty("next").GetString());
        Assert.Equal("replace", preview.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Contains("where id = (42,43", provider.Query);
        Assert.Contains("artworks.image_type.name", provider.Query);
        Assert.Contains("screenshots.height", provider.Query);
        Assert.DoesNotContain("62", provider.Query);
        EndpointHost.Find(host.Games, games[0]);
        var exact = path + "?id=" + games[0].Id;
        var result = await admin.GetFromJsonAsync<JsonElement>(exact);
        Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Contains("where id = 42; limit 1;", provider.Query);
        provider.Fail = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await admin.GetAsync(exact)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(exact + "&after=bad")).StatusCode);
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name.Contains("Update") || call.Method.Name.Contains("Write"));
    }

    private sealed class ArtProvider : HttpMessageHandler
    {
        internal string? Query;
        internal bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "stub", expires_in = 3600 }) };
            Query = await request.Content!.ReadAsStringAsync(cancellationToken);
            return Fail ? new(HttpStatusCode.ServiceUnavailable) : new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { Match }) };
        }
    }
}
