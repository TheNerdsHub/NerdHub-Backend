using System.Net;
using System.Text.Json;

namespace NerdHub.Services;

internal static class ImageProxy
{
    private const string ImagePath = "/images";
    private const string AvifPath = "/unsafe/format:avif/";

    internal static void MapImageProxy(this WebApplication app, string? browserUrl)
    {
        browserUrl = browserUrl?.Trim().TrimEnd('/');
        app.MapGet("/config.js", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Text($"window.__IMGPROXY_URL__ = {JsonSerializer.Serialize(browserUrl)};\n", "text/javascript");
        }).ExcludeFromDescription();

        if (browserUrl == ImagePath)
            app.MapGet(ImagePath + AvifPath + "{source}", Convert).ExcludeFromDescription();
    }

    private static async Task<IResult> Convert(string source, HttpContext context, IHttpClientFactory clients,
        CancellationToken token)
    {
        if (source.Length > 4096 || source.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            return Results.BadRequest();

        try
        {
            using var client = clients.CreateClient("imgproxy");
            using var upstream = await client.GetAsync(AvifPath + source, token);
            if (upstream.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                return Results.NotFound();
            // imgproxy keeps tiny sources in their original raster format.
            var mediaType = upstream.Content.Headers.ContentType?.MediaType;
            if (!upstream.IsSuccessStatusCode || mediaType is not ("image/avif" or "image/png" or "image/jpeg" or "image/webp"))
                return Results.StatusCode(StatusCodes.Status502BadGateway);

            context.Response.Headers.CacheControl = upstream.Headers.CacheControl?.ToString() ?? "public, max-age=86400";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(await upstream.Content.ReadAsByteArrayAsync(token), mediaType);
        }
        catch (Exception error) when (error is HttpRequestException ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
    }
}
