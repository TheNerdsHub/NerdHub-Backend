using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Services;

public sealed class IgdbClient(IHttpClientFactory clients, IConfiguration configuration, TimeProvider clock)
{
    private const string GamesUrl = "https://api.igdb.com/v4/games";
    private const string SearchFields = "id,name,slug,first_release_date,cover.image_id,platforms.name,game_type.type";
    private readonly string? _clientId = configuration["Igdb:ClientId"];
    private readonly string? _clientSecret = configuration["Igdb:ClientSecret"];
    private readonly SemaphoreSlim _requests = new(1);
    private DateTimeOffset _nextRequest;
    private DateTimeOffset _tokenExpires;
    private string? _token;

    internal bool Enabled => !string.IsNullOrWhiteSpace(_clientId) && !string.IsNullOrWhiteSpace(_clientSecret);

    internal Task<IgdbGame[]> Search(string title, CancellationToken token)
    {
        var query = string.Concat(title.Select(character =>
            char.IsControl(character) || character is '"' or '\\' or ';' ? ' ' : character)).Trim();
        return query.Length == 0 ? Task.FromResult(Array.Empty<IgdbGame>()) :
            Query($"search \"{query}\"; fields {SearchFields}; limit 12;", token);
    }

    internal async Task<IgdbGame?> Get(long id, CancellationToken token)
    {
        var fields = SearchFields + ",summary,genres.name,involved_companies.company.name,involved_companies.developer,involved_companies.publisher";
        var games = await Query(FormattableString.Invariant($"fields {fields}; where id = {id}; limit 1;"), token);
        return games.FirstOrDefault(game => game.Id == id);
    }

    private async Task<IgdbGame[]> Query(string query, CancellationToken token)
    {
        await _requests.WaitAsync(token);
        try
        {
            using var client = clients.CreateClient("igdb");
            try
            {
                return await Send(client, query, token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
            {
                _token = null;
                return await Send(client, query, token);
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            var message = error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                ? "IGDB is rate limiting requests. Try again shortly."
                : "IGDB is unavailable. Check the app credentials or try again shortly.";
            throw new IgdbUnavailableException(message, error);
        }
        finally { _requests.Release(); }
    }

    private async Task<IgdbGame[]> Send(HttpClient client, string query, CancellationToken token)
    {
        if (_token is null || clock.GetUtcNow() >= _tokenExpires)
        {
            using var credentials = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _clientId!,
                ["client_secret"] = _clientSecret!,
                ["grant_type"] = "client_credentials"
            });
            using var response = await client.PostAsync("https://id.twitch.tv/oauth2/token", credentials, token);
            response.EnsureSuccessStatusCode();
            var auth = await response.Content.ReadFromJsonAsync<IgdbToken>(token);
            if (string.IsNullOrWhiteSpace(auth?.AccessToken)) throw new JsonException("Missing IGDB access token.");
            _token = auth.AccessToken;
            _tokenExpires = clock.GetUtcNow().AddSeconds(Math.Max(0, auth.ExpiresIn - 60));
        }

        var delay = _nextRequest - clock.GetUtcNow();
        if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
        _nextRequest = clock.GetUtcNow().AddMilliseconds(275);

        using var request = new HttpRequestMessage(HttpMethod.Post, GamesUrl);
        request.Headers.Add("Client-ID", _clientId!);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = new StringContent(query);
        using var result = await client.SendAsync(request, token);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<IgdbGame[]>(token) ?? [];
    }

    private sealed record IgdbToken(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

internal sealed class IgdbUnavailableException(string message, Exception cause) : Exception(message, cause);

internal sealed record IgdbName(long Id, string Name);
internal sealed record IgdbType(string Type);
internal sealed record IgdbCover([property: JsonPropertyName("image_id")] string ImageId);
internal sealed record IgdbCompany(IgdbName Company, bool Developer, bool Publisher);

internal sealed record IgdbGame(long Id, string Name, string? Slug, string? Summary, IgdbCover? Cover,
    IgdbName[]? Genres, IgdbName[]? Platforms,
    [property: JsonPropertyName("first_release_date")] long? FirstReleaseDate,
    [property: JsonPropertyName("game_type")] IgdbType? GameType,
    [property: JsonPropertyName("involved_companies")] IgdbCompany[]? InvolvedCompanies)
{
    internal string? CoverUrl(string size) => Cover?.ImageId is { Length: > 0 } imageId
        ? $"https://images.igdb.com/igdb/image/upload/t_{size}/{Uri.EscapeDataString(imageId)}.jpg" : null;

    internal DateTimeOffset? ReleasedAt => FirstReleaseDate is >= -62135596800 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(FirstReleaseDate.Value) : null;

    internal string? ReleaseDate => ReleasedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
