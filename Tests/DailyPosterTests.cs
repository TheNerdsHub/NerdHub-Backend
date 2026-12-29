using System.Net;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;
using SkiaSharp;

namespace NerdHub.Tests;

public sealed class DailyPosterTests
{
    [Theory]
    [InlineData("One more round.", "Zoë")]
    [InlineData("We spent three hours planning a shortcut. By the time we found the bridge, the long way had become a perfectly reasonable option.", "Renée")]
    [InlineData("Alex: \"Did we save?\"\nJo: \"I saved the screenshot.\"", "Alex", "Jo")]
    [InlineData("Trust the plan. 😁", "Zoë")]
    [InlineData("Это было красиво.", "Юля")]
    public void LegibleTextRendersAnActualPhotoWithReadablePhoneScale(string text, params string[] speakers)
    {
        var quote = new Quote { QuoteText = text, QuotedPersons = [.. speakers] };
        var data = DailyPoster.Render(quote);
        Assert.NotNull(data);
        Assert.InRange(data.Length, 10_000, 1_000_000);
        using var poster = SKBitmap.Decode(data);
        Assert.Equal(1280, poster.Width);
        Assert.Equal(800, poster.Height);
        using var phone = poster.Resize(new SKImageInfo(320, 200), new SKSamplingOptions(SKCubicResampler.CatmullRom));
        // The body includes light strokes on a darkened background. Check both
        // remain distinct after reducing a full-size JPEG to 320 pixels.
        var center = phone.Pixels.Skip(320 * 60).Take(320 * 65).ToArray();
        Assert.Contains(center, pixel => pixel.Red > 225 && pixel.Green > 225 && pixel.Blue > 225);
        Assert.Contains(center, pixel => pixel.Red < 110 && pixel.Green < 110 && pixel.Blue < 110);
    }

    [Fact]
    public void UnsupportedTextUsesTheEmbedWithoutClippingOrMissingGlyphs()
    {
        foreach (var text in new[] { new string('w', 80), string.Concat(Enumerable.Repeat("Example. ", 38)),
                     "👨‍👩‍👧‍👦", "文字", "مرحبا", "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine" })
            Assert.Null(DailyPoster.Render(new Quote { QuoteText = text }));
        Assert.Null(DailyPoster.Render(new Quote { QuoteText = "Hello", QuotedPersons = [new string('W', 50)] }));
    }

    [Fact]
    public async Task ContentAndScopeIdentifyTheCacheEntryAndRepeatedRendersAreStable()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var quote = new Quote { Id = "a", GuildId = "71", QuoteText = "Ready?", QuotedPersons = ["Zoë"] };
        var version = DailyPoster.Version(quote);
        var bytes = await DailyPoster.Get(quote, version, cache, default);
        Assert.NotNull(bytes);
        Assert.Same(bytes, await DailyPoster.Get(quote, version, cache, default));
        Assert.Equal(bytes, DailyPoster.Render(quote));
        quote.GuildId = "72";
        Assert.NotEqual(version, DailyPoster.Version(quote));
        quote.GuildId = "71";
        quote.Id = "b";
        Assert.NotEqual(version, DailyPoster.Version(quote));
        quote.Id = "a";
        quote.QuoteText = "Go!";
        Assert.NotEqual(version, DailyPoster.Version(quote));
        quote.QuoteText = "Ready?";
        quote.QuotedPersons = ["Alex"];
        Assert.NotEqual(version, DailyPoster.Version(quote));
    }

    [Fact]
    public async Task PosterRequestsRecheckTheCurrentDailyQuoteBeforeServingCachedBytes()
    {
        using var host = new EndpointHost();
        using var bot = await host.ClientAsync(Actor.Bot);
        const string daily = "/api/Quotes/daily";
        const string poster = daily + "/poster";
        var quote = new Quote { Id = ObjectId.GenerateNewId().ToString(), GuildId = "71", QuoteText = "Ready?", QuotedPersons = ["Zoë"] };
        EndpointHost.Find(host.Quotes, quote);
        EndpointHost.Find<Quote, string?>(host.Quotes, quote.Id);
        using var text = await bot.GetAsync(daily + "?guildId=71");
        var version = Assert.Single(text.Headers.GetValues(DailyPoster.VersionHeader));
        bot.DefaultRequestHeaders.Add(DailyPoster.VersionHeader, version);
        Assert.Equal(HttpStatusCode.BadRequest, (await bot.GetAsync(poster)).StatusCode);
        using var image = await bot.GetAsync(poster + "?guildId=71");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/jpeg", image.Content.Headers.ContentType?.MediaType);
        Assert.True(image.Headers.CacheControl?.NoStore);
        quote.QuotedPersons = ["Jo"];
        Assert.Equal(HttpStatusCode.Conflict, (await bot.GetAsync(poster + "?guildId=71")).StatusCode);
        EndpointHost.Find<Quote, string?>(host.Quotes);
        Assert.Equal(HttpStatusCode.NotFound, (await bot.GetAsync(poster + "?guildId=71")).StatusCode);
    }
}
