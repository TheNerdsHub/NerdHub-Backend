using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using NerdHub.Services;
using SkiaSharp;

namespace NerdHub.Tests;

public class SteamGridTests
{
    private const string Cdn = "https://cdn2.steamgriddb.com/grid/00000000000000000000000000000001.png";
    private const string HeroCdn = "https://cdn2.steamgriddb.com/hero/00000000000000000000000000000001.png";
    private sealed record Grid(int id, int width, int height, string mime, string[]? tags, object author,
        string url, string thumb, bool nsfw = false, bool humor = false, bool epilepsy = false,
        bool animated = false, string? type = null);
    private static readonly Grid Header = new(1, 920, 430, "image/jpeg", [], new { name = "Artist" },
        "https://cdn2.steamgriddb.com/grid/00000000000000000000000000000001.jpg", "https://unverified.example/thumb.jpg");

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
        Assert.Equal([1, 2], results.Items.Select(image => image.Id));
        Assert.Equal("Artist", results.Items[0].Author);
        Assert.False(results.HasMore);
        Assert.DoesNotContain("https:", JsonSerializer.Serialize(results));
        var path = Assert.Single(transport.Paths);
        Assert.StartsWith("/api/v2/grids/steam/550?dimensions=920x430,460x215", path);
        Assert.Contains("&types=static&nsfw=false&humor=false&epilepsy=false", path);
        Assert.Contains("mimes=image%2Fjpeg,image%2Fpng,image%2Fwebp", path);
        Assert.EndsWith("&limit=50&page=0", path);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task PeakHeroesUseTheHeroesEndpointAndCannotBeSubstitutedForPortraitsOrGrids()
    {
        var hero = Header with { url = HeroCdn, type = "hero", width = 1920, height = 620, mime = "image/png" };
        using var transport = new Stub([hero, hero with { id = 2, url = Cdn }, hero with { id = 3, type = "grid" },
            hero with { id = 4, tags = ["nsfw"] }, hero with { id = 5, animated = true }])
            { Width = 1920, Height = 620 };
        using var client = new HttpClient(transport, false);
        var api = new SteamGrid(client, "fixture");
        var result = await api.ForTitle([new(5492144, "PEAK", true, null)], 5492144, SteamGrid.Slot.Hero, default);
        Assert.StartsWith("/api/v2/heroes/game/5492144?dimensions=1920x620,3840x1240,1600x650", Assert.Single(transport.Paths));
        var image = Assert.Single(result.Items);
        Assert.Equal(1, image.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Download(image, SteamGrid.Slot.Header, default));
        Assert.Equal(0, transport.Downloads);

        using var service = new SteamGridArtwork(transport, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SteamGridDb:ApiKey"] = "fixture" }).Build());
        var editor = new SteamGridArtwork.Context("editor", ObjectId.GenerateNewId(), 8, 3527290);
        var option = Assert.Single((await service.Options(editor, SteamGrid.Slot.Hero, null, default)).Items);
        Assert.StartsWith("/api/v2/heroes/steam/3527290?", transport.Paths[1]);
        var preview = await service.Load(editor.Subject, editor.Edition, option.PreviewToken, default);
        Assert.NotNull(preview);
        Assert.Equal("hero", preview.Credit.SteamGridType);
        Assert.Equal((1280, 413), (preview.Cover.Width, preview.Cover.Height));
        Assert.Throws<InvalidDataException>(() => service.Select(editor.Subject, editor.Edition, 8, SteamGrid.Slot.Cover, option.PreviewToken));
        Assert.Same(preview, service.Select(editor.Subject, editor.Edition, 8, SteamGrid.Slot.Header, option.PreviewToken).Result);
    }

    [Theory]
    [InlineData(3840, 1240, 413)]
    [InlineData(1600, 650, 520)]
    public async Task HeroSizeIsCheckedBeforeResizing(int width, int height, int scaledHeight)
    {
        using var transport = new Stub([]) { Width = width, Height = height };
        using var http = new HttpClient(transport);
        var api = new SteamGrid(http, "fixture");
        var image = new SteamGrid.Image(1, "Artist", null, null, null, HeroCdn);
        var result = await api.Download(image, SteamGrid.Slot.Hero, default);
        Assert.Equal((1280, scaledHeight), (result.Width, result.Height));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Download(image with { Width = 1920, Height = 620 },
            SteamGrid.Slot.Hero, default));
    }

    [Fact]
    public async Task MissingGameReturnsNoMatchesAndMissingImageIsAnError()
    {
        using var transport = new Stub([]) { Status = HttpStatusCode.NotFound };
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        Assert.Empty(await api.Search("Unlisted", default));
        var results = await api.ForSteam(123, SteamGrid.Slot.Header, default);
        Assert.Empty(results.Items);
        Assert.False(results.HasMore);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.Download(
            new(1, "Artist", null, null, null, Cdn), SteamGrid.Slot.Header, default));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public async Task AnEntireFilteredPageDoesNotHideLaterImages()
    {
        using var transport = new Stub([Header with { tags = ["nsfw"] }]) { Page = 0, Limit = 1, Total = 2 };
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        var first = await api.ForSteam(123, SteamGrid.Slot.Header, default);
        Assert.Empty(first.Items);
        Assert.Equal("1 (content tags)", first.FilterInfo);
        Assert.True(first.HasMore);
        transport.Data = [Header];
        transport.Page = 1;
        var last = await api.ForSteam(123, SteamGrid.Slot.Header, default, 1);
        Assert.Equal("Artist", Assert.Single(last.Items).Author);
        Assert.False(last.HasMore);
        Assert.EndsWith("&limit=50&page=1", transport.Paths[1]);
        transport.Total = null;
        Assert.True((await api.ForSteam(123, SteamGrid.Slot.Header, default, 1)).HasMore);
        Assert.False((await api.ForSteam(123, SteamGrid.Slot.Header, default, 2)).HasMore);
    }

    [Fact]
    public async Task DocumentedGridWithoutDimensionsOrMimeCannotBeSelectedFromItsUrl()
    {
        // A filename alone cannot verify the source or image.
        var transport = new Stub([new
        {
            id = 20, score = 3, style = "alternate", tags = Array.Empty<string>(),
            url = "https://unverified.example/920x430.png", thumb = Header.thumb,
            author = new { name = "Artist" }
        }]);
        using var client = new HttpClient(transport);
        var results = await new SteamGrid(client, "fixture").ForSteam(550, SteamGrid.Slot.Header, default);
        Assert.Empty(results.Items);
        Assert.Single(transport.Paths);
    }

    [Theory]
    [InlineData("https://cdn2.steamgriddb.com.evil.test/grid/00000000000000000000000000000001.png")]
    [InlineData("https://cdn2.steamgriddb.com@evil.test/grid/00000000000000000000000000000001.png")]
    [InlineData("https://cdn2.steamgriddb.com:9000/grid/00000000000000000000000000000001.png")]
    [InlineData("http://cdn2.steamgriddb.com/grid/00000000000000000000000000000001.png")]
    [InlineData("https://cdn2.steamgriddb.com/grid/../../foo.png")]
    [InlineData(Cdn + "?abc")]
    [InlineData(Cdn + "#fragment")]
    public async Task OnlyDedicatedStaticCdnPathsCanBePreviewed(string url)
    {
        var transport = new Stub([Header with { url = url }]);
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        Assert.Empty((await api.ForSteam(550, SteamGrid.Slot.Header, default)).Items);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Download(new(1, "Artist", null, null, null, url),
            SteamGrid.Slot.Header, default));
        Assert.Single(transport.Paths);
    }

    [Fact]
    public async Task PreviewDecodesUnspecifiedDimensionsAndPinsOnlyTheReviewedBytesToThisEditor()
    {
        using var transport = new Stub([new { id = 32, name = "Title", verified = true }]);
        using var service = new SteamGridArtwork(transport, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SteamGridDb:ApiKey"] = "fixture" }).Build());
        var editor = new SteamGridArtwork.Context("member", ObjectId.GenerateNewId(), 8, null);
        var match = Assert.Single(await service.Search(editor, "Title", default));
        transport.Data = [new { id = 9, tags = Array.Empty<string>(), url = Cdn, author = new { name = "Artist" } }];
        const SteamGrid.Slot slot = SteamGrid.Slot.Header;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.Options(editor, slot, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.Options(editor with { Revision = 9 }, slot, match.MatchToken, default));
        var option = Assert.Single((await service.Options(editor, slot, match.MatchToken, default)).Items);
        var key = option.PreviewToken;
        Assert.DoesNotContain("https:", JsonSerializer.Serialize(option));
        SteamGridArtwork.Preview Select(SteamGridArtwork.Context context, SteamGrid.Slot selected = slot) =>
            service.Select(context.Subject, context.Edition, context.Revision, selected, key).Result;
        Assert.Throws<InvalidDataException>(() => Select(editor));
        Assert.Null(await service.Load("someone else", editor.Edition, key, default));
        var preview = await service.Load(editor.Subject, editor.Edition, key, default);
        Assert.NotNull(preview);
        Assert.Equal("Artist", preview.Credit.Author);
        Assert.Equal("9", preview.Credit.ImageId);
        Assert.Equal("SteamGridDB", preview.Credit.Source);
        Assert.Equal(920, preview.Cover.Width);
        Assert.Equal(430, preview.Cover.Height);
        Assert.Equal("WEBP"u8.ToArray(), preview.Cover.Bytes[8..12]);
        Assert.Throws<InvalidDataException>(() => Select(editor, SteamGrid.Slot.Cover));
        Assert.Throws<InvalidDataException>(() => Select(editor with { Subject = "other" }));
        Assert.Throws<InvalidDataException>(() => Select(editor with { Edition = ObjectId.GenerateNewId() }));
        Assert.Throws<InvalidDataException>(() => Select(editor with { Revision = 7 }));
        Assert.Same(preview, await service.Load(editor.Subject, editor.Edition, key, default));
        Assert.Same(preview, Select(editor));
        Assert.Equal(1, transport.Downloads);
    }

    [Theory]
    [InlineData(600, 900, "image/png")]
    [InlineData(920, 430, "image/webp")]
    [InlineData(920, 430, "text/html")]
    [InlineData(600, 200, "image/png")]
    public async Task DeclaredContentAndDecodedDimensionsMustMatchTheSlot(int width, int height, string mime)
    {
        using var transport = new Stub([]) { Width = width, Height = height, MediaType = mime };
        using var http = new HttpClient(transport);
        await Assert.ThrowsAsync<InvalidDataException>(() => new SteamGrid(http, "fixture")
            .Download(new(8, "Artist", null, null, null, Cdn), SteamGrid.Slot.Header, default));
    }

    [Fact]
    public async Task TitleMatchesNeedConfirmationAndASeparatePortraitQuery()
    {
        var transport = new Stub([new { id = 123, name = "Title", verified = true, release_date = 123456 }]);
        using var client = new HttpClient(transport);
        var api = new SteamGrid(client, "fixture");
        var matches = await api.Search(" Game/Edition ?# ", default);
        Assert.Equal(123456L, Assert.Single(matches).ReleaseDate);
        Assert.Empty((await api.ForTitle(matches, 999, SteamGrid.Slot.Cover, default)).Items);
        Assert.Equal("/api/v2/search/autocomplete/Game%2FEdition%20%3F%23", Assert.Single(transport.Paths));
        transport.Data = [Header, Header with { id = 3, width = 600, height = 900, mime = "image/png" }];
        var image = Assert.Single((await api.ForTitle(matches, 123, SteamGrid.Slot.Cover, default)).Items);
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
        Assert.Empty((await api.ForSteam(0, SteamGrid.Slot.Header, default)).Items);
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

    private sealed class Stub(object[] data) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        internal readonly List<string> Paths = [];
        internal int Downloads;
        internal int Width = 920;
        internal int Height = 430;
        internal string MediaType = "image/png";
        internal object[] Data = data;
        internal int? Page;
        internal int? Limit;
        internal int? Total;
        internal bool Success = true;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsoluteUri is Cdn or HeroCdn)
            {
                Downloads++;
                Assert.Null(request.Headers.Authorization);
                if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
                using var bitmap = new SKBitmap(Width, Height);
                bitmap.Erase(SKColors.Gray);
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                var content = new ByteArrayContent(png.ToArray());
                content.Headers.ContentType = new(MediaType);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            Assert.Equal("https://www.steamgriddb.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
            Assert.DoesNotContain("fixture", request.RequestUri.AbsoluteUri);
            Paths.Add(request.RequestUri.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(Status)
                { Content = JsonContent.Create(new { success = Success, data = Data, page = Page, limit = Limit, total = Total }) });
        }
    }
}
