using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NerdHub.Services;

// The API and CDN share a no-redirect client. Only API requests receive credentials.
internal sealed partial class SteamGrid(HttpClient http, string? key)
{
    internal enum Slot { Header, Cover }
    internal sealed record Game(int Id, string Name, bool Verified,
        [property: JsonPropertyName("release_date")] long? ReleaseDate);
    internal sealed record Image(int Id, string Author, int? Width, int? Height, string? Mime, [property: JsonIgnore] string Url);
    internal sealed record Page<T>(T[] Items, bool HasMore);
    private const int PageSize = 50;
    private sealed record Author(string? Name);
    private sealed record Grid(int Id, int? Width, int? Height, string? Mime, Author? Author, string[]? Tags,
        bool Animated, bool Nsfw, bool Humor, bool Epilepsy, string? Type, string? Url);
    private sealed record Response<T>(bool Success, T[] Data, int? Page, int? Total, int? Limit);

    [GeneratedRegex(@"\Ahttps://cdn2\.steamgriddb\.com/(?:file/sgdb-cdn/)?grid/[0-9a-fA-F]{32}\.(?:png|jpe?g|webp)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex GridUrl();

    private static string[] Dimensions(Slot slot) => slot switch
    {
        Slot.Header => ["920x430", "460x215"],
        Slot.Cover => ["660x930", "600x900", "342x482"],
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal async Task<Game[]> Search(string title, CancellationToken token)
    {
        title = title.Trim();
        if (title.Length is 0 or > 200 || title is "." or ".." || title.Any(char.IsControl)) return [];
        var matches = await Get<Game>("search/autocomplete/" + Uri.EscapeDataString(title), token);
        return matches.Data.Where(game => game is { Id: > 0, Name.Length: <= 300 } && !string.IsNullOrWhiteSpace(game.Name))
            .DistinctBy(game => game.Id).Take(20).ToArray();
    }

    internal Task<Page<Image>> ForSteam(int appId, Slot slot, CancellationToken token, int page = 0) =>
        Grids("steam", appId, slot, token, page);

    // Search alone cannot choose a game, even if exactly one verified result was returned.
    internal Task<Page<Image>> ForTitle(IEnumerable<Game> matches, int confirmedId, Slot slot, CancellationToken token, int page = 0) =>
        matches.Any(game => game.Id == confirmedId)
            ? Grids("game", confirmedId, slot, token, page)
            : Task.FromResult(new Page<Image>([], false));

    private async Task<Page<Image>> Grids(string source, int id, Slot slot, CancellationToken token, int page)
    {
        if (id <= 0 || page < 0) return new([], false);
        var dimensions = Dimensions(slot);
        var path = FormattableString.Invariant($"grids/{source}/{id}?dimensions={string.Join(',', dimensions)}");
        var grids = await Get<Grid>(path + "&types=static&nsfw=false&humor=false&epilepsy=false" +
            "&mimes=image%2Fjpeg,image%2Fpng,image%2Fwebp" +
            FormattableString.Invariant($"&limit={PageSize}&page={page}"), token);

        // A whole page can be excluded by the filters while later pages still have usable art.
        var limit = grids.Limit is > 0 ? grids.Limit.Value : PageSize;
        var more = (grids.Page ?? page) == page && grids.Data.Length > 0 &&
            (grids.Total is { } total ? ((long)page + 1) * limit < total : grids.Data.Length >= limit);
        var images = grids.Data.Where(grid => grid is { Id: > 0, Tags.Length: 0, Animated: false, Nsfw: false,
                    Humor: false, Epilepsy: false, Type: null or "static", Mime: null or "image/jpeg" or "image/png" or "image/webp",
                    Url: not null, Author.Name.Length: <= 160 }
                && !string.IsNullOrWhiteSpace(grid.Author.Name) && !grid.Author.Name.Any(char.IsControl)
                && GridUrl().IsMatch(grid.Url)
                && (grid.Width == null && grid.Height == null ||
                    dimensions.Contains(FormattableString.Invariant($"{grid.Width}x{grid.Height}"))))
            .OrderByDescending(grid => grid.Width)
            .DistinctBy(grid => grid.Id).Take(PageSize)
            .Select(grid => new Image(grid.Id, grid.Author!.Name!.Trim(), grid.Width, grid.Height, grid.Mime, grid.Url!))
            .ToArray();
        return new(images, more);
    }

    // Grid dimensions and MIME are optional in API v2. Validate even when the
    // provider supplied metadata. Never accept a URL supplied by the browser.
    internal async Task<GameCover.Result> Download(Image image, Slot slot, CancellationToken token)
    {
        if (!GridUrl().IsMatch(image.Url)) throw new InvalidDataException();
        using var response = await http.GetAsync(image.Url, token);
        response.EnsureSuccessStatusCode();
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is not ("image/png" or "image/jpeg" or "image/webp") || image.Mime != null && mime != image.Mime)
            throw new InvalidDataException();
        using var input = await response.Content.ReadAsStreamAsync(token);
        var sizes = Dimensions(slot);
        var result = GameCover.Encode(input, input.Length, token, mime, sizes);
        if (!sizes.Contains(FormattableString.Invariant($"{result.Width}x{result.Height}")) ||
            image.Width != null && (image.Width != result.Width || image.Height != result.Height))
            throw new InvalidDataException();
        return result;
    }

    private async Task<Response<T>> Get<T>(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("SteamGridDB is not configured.");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.steamgriddb.com/api/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(true, [], null, 0, null);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 512 * 1024)
            throw new HttpRequestException("SteamGridDB result too large.");
        var result = await response.Content.ReadFromJsonAsync<Response<T>>(token);
        return result is { Success: true, Data: not null } ? result
            : throw new JsonException("SteamGridDB did not return a result set.");
    }
}
