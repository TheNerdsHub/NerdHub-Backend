using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Services;

/// <summary>
/// Offline API v2 prototype. No registered client, credentials, endpoints or image delivery.
/// Only expose candidate metadata until SteamGridDB's usage terms have been verified.
/// </summary>
internal sealed class SteamGrid(HttpClient http, string? key)
{
    internal enum Slot { Header, Cover }
    internal sealed record Game(int Id, string Name, bool Verified,
        [property: JsonPropertyName("release_date")] long? ReleaseDate);
    internal sealed record Image(int Id, string Author, int Width, int Height, string Mime);
    private sealed record Author(string? Name);
    private sealed record Grid(int Id, int Width, int Height, string? Mime, Author? Author, string[]? Tags,
        bool Animated, bool Nsfw, bool Humor, bool Epilepsy, string? Type);
    private sealed record Response<T>(bool Success, T[]? Data);

    internal async Task<Game[]> Search(string title, CancellationToken token)
    {
        title = title.Trim();
        if (title.Length is 0 or > 200 || title is "." or ".." || title.Any(char.IsControl)) return [];
        var matches = await Get<Game>("search/autocomplete/" + Uri.EscapeDataString(title), token);
        return matches.Where(game => game is { Id: > 0 } && !string.IsNullOrWhiteSpace(game.Name))
            .DistinctBy(game => game.Id).ToArray();
    }

    internal Task<Image[]> ForSteam(int appId, Slot slot, CancellationToken token) =>
        Grids("steam", appId, slot, token);

    // Search alone cannot choose a game, even if exactly one verified result was returned.
    internal Task<Image[]> ForTitle(IEnumerable<Game> matches, int confirmedId, Slot slot, CancellationToken token) =>
        matches.Any(game => game.Id == confirmedId)
            ? Grids("game", confirmedId, slot, token)
            : Task.FromResult(Array.Empty<Image>());

    private async Task<Image[]> Grids(string source, int id, Slot slot, CancellationToken token)
    {
        if (id <= 0) return [];
        var dimensions = slot switch
        {
            Slot.Header => new[] { "920x430", "460x215" },
            Slot.Cover => ["660x930", "600x900", "342x482"],
            _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        var path = FormattableString.Invariant($"grids/{source}/{id}?dimensions={string.Join(',', dimensions)}");
        var grids = await Get<Grid>(path + "&types=static&nsfw=false&humor=false&epilepsy=false" +
            "&mimes=image%2Fjpeg,image%2Fpng,image%2Fwebp", token);

        return grids.Where(grid => grid is { Id: > 0, Tags.Length: 0, Animated: false, Nsfw: false,
                    Humor: false, Epilepsy: false, Type: null or "static", Mime: "image/jpeg" or "image/png" or "image/webp" }
                && !string.IsNullOrWhiteSpace(grid.Author?.Name)
                && dimensions.Contains(FormattableString.Invariant($"{grid.Width}x{grid.Height}")))
            .OrderByDescending(grid => grid.Width)
            .DistinctBy(grid => grid.Id)
            .Select(grid => new Image(grid.Id, grid.Author!.Name!.Trim(), grid.Width, grid.Height, grid.Mime!))
            .ToArray();
    }

    private async Task<T[]> Get<T>(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("SteamGridDB is not configured.");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.steamgriddb.com/api/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(512 * 1024, token);
        var result = await response.Content.ReadFromJsonAsync<Response<T>>(token);
        return result is { Success: true, Data: not null } ? result.Data
            : throw new JsonException("SteamGridDB did not return a result set.");
    }
}
