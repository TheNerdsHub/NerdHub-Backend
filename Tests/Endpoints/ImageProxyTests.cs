using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace NerdHub.Tests.Endpoints;

public sealed class ImageProxyTests
{
    [Fact]
    public async Task BrowserConfigurationAndAvifUseTheSameOrigin()
    {
        using var upstream = new FixtureProxy();
        using var host = new EndpointHost(imgproxy: upstream);
        using var browser = await host.ClientAsync(Actor.Anonymous);
        using var config = await browser.GetAsync("/config.js");
        config.EnsureSuccessStatusCode();
        Assert.Equal("text/javascript", config.Content.Headers.ContentType?.MediaType);
        Assert.Equal("window.__IMGPROXY_URL__ = \"/images\";\n", await config.Content.ReadAsStringAsync());

        const string source = "https://images.igdb.com/igdb/image/upload/t_cover_big/co123.jpg";
        var path = "/unsafe/format:avif/" + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(source));
        using var image = await browser.GetAsync("/images" + path);
        image.EnsureSuccessStatusCode();
        Assert.Equal("http://imgproxy:8080" + path, upstream.Uri?.AbsoluteUri);
        Assert.Equal("image/avif", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(FixtureProxy.Image, await image.Content.ReadAsByteArrayAsync());
    }

    private sealed class FixtureProxy : HttpMessageHandler
    {
        internal static readonly byte[] Image = [1, 2, 3];
        internal Uri? Uri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            var content = new ByteArrayContent(Image);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/avif");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
