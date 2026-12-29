using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NerdHub.Models;
using SkiaSharp;

namespace NerdHub.Services;

internal static class DailyPoster
{
    internal const string VersionHeader = "X-NerdHub-Poster";
    private const int Width = 1280, Height = 800, MaxLine = Width - 160;
    private const int CreditSize = 48, MinSize = 56;
    private static readonly SemaphoreSlim Rendering = new(1);
    private static readonly string[] Scenes = ["pines.jpg", "rialto.jpg", "teton.jpg"];

    internal static bool Candidate(Quote quote) =>
        !string.IsNullOrWhiteSpace(quote.QuoteText) && quote.QuoteText.Length <= 350 &&
        quote.QuotedPersons.Count <= 8 && quote.QuotedPersons.All(name => name.Length <= 100);

    // The bot echoes the version of the text embed. A replacement daily pick or a
    // changed speaker credit cannot accidentally be attached to an older embed.
    internal static string Version(Quote quote) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { quote.GuildId, quote.Id, quote.QuoteText, quote.QuotedPersons })));

    internal static async Task<byte[]?> Get(Quote quote, string version, IMemoryCache cache, CancellationToken token)
    {
        var key = ("daily-poster", version);
        if (cache.TryGetValue(key, out byte[]? bytes)) return bytes;
        // Bound native memory during a burst of requests. A slow render can
        // always be skipped because the command already has its text embed.
        if (!await Rendering.WaitAsync(TimeSpan.FromSeconds(1), token)) return null;
        try
        {
            if (cache.TryGetValue(key, out bytes)) return bytes;
            return cache.Set(key, Render(quote), TimeSpan.FromMinutes(30));
        }
        finally
        {
            Rendering.Release();
        }
    }

    private static Stream Asset(string filename) =>
        typeof(DailyPoster).Assembly.GetManifestResourceStream($"NerdHub.Services.Posters.{filename}")
        ?? throw new InvalidDataException("Missing poster asset.");

    internal static byte[]? Render(Quote quote)
    {
        if (!Candidate(quote)) return null;

        var text = quote.QuoteText.Trim().ReplaceLineEndings("\n").Normalize();
        var credit = string.Join(", ", quote.QuotedPersons).Trim().Normalize();
        if (credit.Length == 0) credit = "Unknown";
        if (!text.Contains('\n') && !(text.StartsWith('“') && text.EndsWith('”')) &&
            !(text.StartsWith('"') && text.EndsWith('"')))
            text = $"“{text}”";

        using var serif = SKTypeface.FromStream(Asset("DejaVuSerif-Bold.ttf"));
        using var sans = SKTypeface.FromStream(Asset("DejaVuSans.ttf"));
        using var speaker = new SKFont(sans, CreditSize);
        if (!CanDraw(speaker, credit) || speaker.MeasureText(credit) > MaxLine) return null;
        // Keep the whole line in a font with every glyph. The sans face includes
        // simple emoji. Complex shaping and unsupported emoji use the text embed.
        using var body = new SKFont(serif, 112);
        var singleLine = text.Replace('\n', ' ');
        if (!CanDraw(body, singleLine))
        {
            body.Typeface = sans;
            if (!CanDraw(body, singleLine)) return null;
        }

        // Preserve a short quote or each speaker's line in one piece when
        // that still gives the text enough weight at phone size.
        body.Size = text.Contains('\n') ? 64 : 88;
        var preferredLines = Wrap(body, text)?.Count ?? int.MaxValue;
        for (body.Size = 112; body.Size >= MinSize; body.Size -= 4)
        {
            var lines = Wrap(body, text);
            if (lines == null || lines.Count > preferredLines) continue;
            var lineHeight = body.Size * 1.18f;
            var textHeight = lineHeight * lines.Count;
            if (textHeight > Height - 270) continue;

            var top = (Height - textHeight - 125) * .66f;
            var scene = Convert.ToByte(Version(quote)[..2], 16) % Scenes.Length;
            using var source = Asset(Scenes[scene]);
            using var image = SKBitmap.Decode(source);
            using var poster = new SKBitmap(Width, Height);
            using var canvas = new SKCanvas(poster);
            canvas.DrawBitmap(image, 0, (Height - image.Height) / 2f, new SKSamplingOptions(SKFilterMode.Linear));
            var fadeStart = Math.Min(0, top - 320);
            using var shade = SKShader.CreateLinearGradient(new SKPoint(0, fadeStart), new SKPoint(0, Height),
                [new SKColor(5, 9, 17, 25), new SKColor(5, 9, 17, 160), new SKColor(5, 9, 17, 184)],
                [0, (top - fadeStart) / (Height - fadeStart), 1], SKShaderTileMode.Clamp);
            using var overlay = new SKPaint { Shader = shade };
            canvas.DrawRect(0, 0, Width, Height, overlay);

            using var ink = new SKPaint { Color = SKColors.White, IsAntialias = true };
            var y = top - body.Metrics.Ascent;
            foreach (var line in lines)
            {
                canvas.DrawText(line, Width / 2f, y, SKTextAlign.Center, body, ink);
                y += lineHeight;
            }

            ink.Color = new SKColor(255, 224, 158);
            canvas.DrawRect(Width / 2f - 44, top + textHeight + 25, 88, 4, ink);
            ink.Color = new SKColor(255, 246, 223);
            canvas.DrawText(credit, Width / 2f, top + textHeight + 100, SKTextAlign.Center, speaker, ink);
            using var encoded = poster.Encode(SKEncodedImageFormat.Jpeg, 90);
            return encoded?.ToArray();
        }

        return null;
    }

    private static bool CanDraw(SKFont font, string text) =>
        font.ContainsGlyphs(text) && !text.Any(ch => char.IsControl(ch) ||
            ch is >= '\u0590' and <= '\u1fff' or '\u200d' or '\ufe0f' || char.GetUnicodeCategory(ch) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format);

    // Minimize ragged line lengths (including the last) without splitting words
    // or joining dialogue. Widths are additive for SKCanvas.DrawText.
    private static List<string>? Wrap(SKFont font, string text)
    {
        var lines = new List<string>();
        var space = font.MeasureText(" ");
        foreach (var paragraph in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var words = paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var widths = words.Select(word => font.MeasureText(word)).ToArray();
            if (widths.Any(width => width > MaxLine)) return null;
            var costs = new float[words.Length + 1];
            var ends = new int[words.Length];
            for (var start = words.Length - 1; start >= 0; start--)
            {
                costs[start] = float.MaxValue;
                var remaining = MaxLine + space;
                for (var end = start; end < words.Length; end++)
                {
                    remaining -= widths[end] + space;
                    if (remaining < 0) break;
                    var cost = remaining * remaining + costs[end + 1];
                    if (cost >= costs[start]) continue;
                    costs[start] = cost;
                    ends[start] = end + 1;
                }
                if (ends[start] == 0) return null;
            }
            for (var i = 0; i < words.Length; i = ends[i])
                lines.Add(string.Join(" ", words, i, ends[i] - i));
        }
        return lines;
    }
}
