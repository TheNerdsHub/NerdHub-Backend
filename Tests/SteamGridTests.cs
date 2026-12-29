using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NerdHub.Services;

namespace NerdHub.Tests;

public class SteamGridTests
{
    private sealed record Grid(int id, int width, int height, string mime, string[]? tags, object author,
        string url, string thumb, bool nsfw = false, bool humor = false, bool epilepsy = false,
        bool animated = false, string? type = null);
    private static readonly Grid Header = new(1, 920, 430, "image/jpeg", [], new { name = "Artist" },
        "https://unverified.example/art.jpg", "https://unverified.example/thumb.jpg");

    [Fact]
    public async Task ExactSteamLookupFiltersBothTheRequestAndTheReturnedMetadata()
    {
        object[] data =
        [
            Header with { id = 2, width = 460, height = 215 }, Header, Header, Header with { id = 0 },
            Header with { id = 3, tags = ["nsfw"] }, Header with { id = 4, tags = ["humor"] },
            Header with { id = 5, tags = ["epilepsy"] }, Header with { id = 6, mime = "image/gif" },
            Header with { id = 7, width = 600, height = 900 }, Header with { id = 8, height = 90 },
            Header with { id = 9, author = new { name = " " } }, Header with { id = 10, tags = null },
            Header with { id = 11, tags = ["unreviewed"] }, Header with { id = 12, animated = true },
            Header with { id = 13, type = "animated" }, Header with { id = 14, nsfw = true },
            Header with { id = 15, humor = true }, Header with { id = 16, epilepsy = true }
        ];
        var transport = new Stub(data);
        using var client = new HttpClient(transport);
        var results = await new SteamGrid(client, "fixture").ForSteam(550, SteamGrid.Slot.Header, default);
        Assert.Equal([1, 2], results.Select(image => image.Id));
        Assert.Equal("Artist", results[0].Author);
        Assert.DoesNotContain("unverified.example", JsonSerializer.Serialize(results));
        var path = Assert.Single(transport.Paths);
        Assert.StartsWith("/api/v2/grids/steam/550?dimensions=920x430,460x215", path);
        Assert.Contains("&types=static&nsfw=false&humor=false&epilepsy=false", path);
        Assert.Contains("mimes=image%2Fjpeg,image%2Fpng,image%2Fwebp", path);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task DocumentedGridWithoutDimensionsOrMimeCannotBeSelectedFromItsUrl()
    {
        // The published 2.10.0 Grid schema allows this response. Request filters
        // and a filename alone cannot verify the returned image's size or type.
        var transport = new Stub([new
        {
            id = 20, score = 3, style = "alternate", tags = Array.Empty<string>(),
            url = "https://unverified.example/920x430.png", thumb = Header.thumb,
            author = new { name = "Artist" }
        }]);
        using var client = new HttpClient(transport);
        var results = await new SteamGrid(client, "fixture").ForSteam(550, SteamGrid.Slot.Header, default);
        Assert.Empty(results);
        Assert.Single(transport.Paths);
    }

    [Fact]
    public async Task TitleMatchesNeedConfirmationAndASeparatePortraitQuery()
    {
        var transport = new Stub([new { id = 123, name = "Title", verified = true, release_date = 123456 }]);
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        var matches = await api.Search(" Game/Edition ?# ", default);
        Assert.Equal(123456L, Assert.Single(matches).ReleaseDate);
        Assert.Empty(await api.ForTitle(matches, 999, SteamGrid.Slot.Cover, default));
        Assert.Equal("/api/v2/search/autocomplete/Game%2FEdition%20%3F%23", Assert.Single(transport.Paths));
        transport.Data = [Header, Header with { id = 3, width = 600, height = 900, mime = "image/png" }];
        var image = Assert.Single(await api.ForTitle(matches, 123, SteamGrid.Slot.Cover, default));
        Assert.Equal(3, image.Id);
        Assert.StartsWith("/api/v2/grids/game/123?dimensions=660x930,600x900,342x482", transport.Paths[1]);
    }

    [Fact]
    public async Task InvalidInputAndMissingKeyMakeNoRequest()
    {
        var transport = new Stub([]);
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, null);
        Assert.Empty(await api.Search("..", default));
        Assert.Empty(await api.Search(" ", default));
        Assert.Empty(await api.ForSteam(0, SteamGrid.Slot.Header, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ForSteam(1, SteamGrid.Slot.Cover, default));
        Assert.Empty(transport.Paths);
    }

    [Fact]
    public async Task ProviderErrorsAndOversizeResponsesAreDistinctFromEmptyChoices()
    {
        var transport = new Stub([]) { Status = HttpStatusCode.TooManyRequests };
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.ForSteam(550, SteamGrid.Slot.Header, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Single(transport.Paths);
        transport.Status = HttpStatusCode.OK;
        transport.Success = false;
        await Assert.ThrowsAsync<JsonException>(() => api.Search("Example", default));
        transport.Success = true;
        Assert.Empty(await api.Search("Example", default));
        transport.Data = [new { id = 1, name = new string('X', 512 * 1024) }];
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => api.Search("Example", default));
    }

    private sealed class Stub(object[] data) : HttpMessageHandler
    {
        internal readonly List<string> Paths = [];
        internal object[] Data = data;
        internal bool Success = true;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://www.steamgriddb.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
            Assert.DoesNotContain("fixture", request.RequestUri.AbsoluteUri);
            Paths.Add(request.RequestUri.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(Status)
                { Content = JsonContent.Create(new { success = Success, data = Data }) });
        }
    }
}
