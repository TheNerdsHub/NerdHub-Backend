using NerdHub.Models;

namespace NerdHub.Services;

internal sealed record ArtCandidate(string Source, string ImageId, int Width, int Height, string Url, bool Suitable);
internal sealed record ArtPreview(string Id, string? Name, long? IgdbId, int? Appid, string? PlatformName,
    string? HeaderImage, string Status, ArtCandidate[] Candidates, ArtCandidate? Proposed);

/// <summary>Use IGDB IDs from an exact game match. Never accept an image URL from the editor.</summary>
internal static class GameArtwork
{
    internal const string Cover = "IGDB cover";
    internal const string Artwork = "IGDB artwork";
    internal const string Screenshot = "IGDB screenshot";
    internal const string BaseUrl = "https://images.igdb.com/igdb/image/upload/";

    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 100 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Fraction of original area kept by a centered crop to a 460 by 215 window.
    private static double Retained(int width, int height)
    {
        if (width <= 0 || height <= 0) return 0;
        var ratio = width * 215d / (height * 460d);
        return Math.Min(ratio, 1 / ratio);
    }

    internal static ArtCandidate[] Candidates(IgdbGame game)
    {
        IEnumerable<ArtCandidate> Select(IEnumerable<IgdbCover> images, string type)
        {
            foreach (var image in images)
            {
                if (image is null || image.Animated || !ValidId(image.ImageId)) continue;
                var label = image.ImageType?.Name;
                if (label?.Contains("logo", StringComparison.OrdinalIgnoreCase) == true ||
                    label?.Contains("icon", StringComparison.OrdinalIgnoreCase) == true) continue;
                var wide = type != Cover && image.Width >= 460 && image.Height >= 215 &&
                    Retained(image.Width, image.Height) >= .75;
                var size = type == Cover ? "cover_big" : "720p";
                yield return new(type, image.ImageId, image.Width, image.Height,
                    $"{BaseUrl}t_{size}/{image.ImageId}.jpg", wide);
            }
        }

        return Select(game.Artworks ?? [], Artwork).Concat(Select(game.Screenshots ?? [], Screenshot))
            .Concat(Select(game.Cover == null ? [] : [game.Cover], Cover))
            .OrderByDescending(item => item.Suitable)
            .ThenBy(item => item.Source switch { Artwork => 0, Screenshot => 1, _ => 2 })
            .ThenByDescending(item => Retained(item.Width, item.Height))
            .ThenByDescending(item => item.Width >= 920 && item.Height >= 430)
            .ThenBy(item => item.ImageId, StringComparer.Ordinal)
            .DistinctBy(item => item.ImageId).ToArray();
    }

    internal static ArtCandidate? Header(IEnumerable<ArtCandidate> candidates) =>
        candidates.FirstOrDefault(item => item.Suitable) ?? candidates.FirstOrDefault(item => item.Source == Cover);

    internal static ArtPreview Preview(GameDetails game, IgdbGame? match)
    {
        var candidates = match != null && match.Id == game.IgdbId ? Candidates(match) : [];
        var current = game.HeaderImage;
        var next = Header(candidates);
        var status = game.ManualFields?.Contains("headerImage") == true || game.ManualCover != null ||
            current?.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) == true ? "manual"
            : string.IsNullOrWhiteSpace(current) ? next == null ? "missing" : "replace"
            : IsSteam(current) ? "steam"
            : !current.StartsWith(BaseUrl, StringComparison.Ordinal) ? "unverified"
            : current == next?.Url ? "unchanged"
            // Replace legacy covers only. An existing wide URL could be an admin's selection.
            : !current.StartsWith(BaseUrl + "t_cover_", StringComparison.Ordinal) ? "unverified"
            : next == null ? "missing" : "replace";
        return new(game.Id.ToString(), game.Name, game.IgdbId, game.Appid, game.PlatformName, current,
            status, candidates, status is "replace" or "unchanged" ? next : null);
    }

    private static bool IsSteam(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        (uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase));
}
