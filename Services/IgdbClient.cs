using NerdHub.Models;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NerdHub.Services;

public sealed partial class IgdbClient(IHttpClientFactory clients, IConfiguration configuration, TimeProvider clock)
{
    private const string GamesUrl = "https://api.igdb.com/v4/games";
    private const string MultiQueryUrl = "https://api.igdb.com/v4/multiquery";
    private const string SearchFields = "id,name,slug,first_release_date,cover.image_id,platforms.name,game_type.type";
    private const string ImageFields = "cover.width,cover.height,cover.animated," +
        "artworks.image_id,artworks.width,artworks.height,artworks.image_type.name,artworks.animated," +
        "screenshots.image_id,screenshots.width,screenshots.height,screenshots.animated";
    private const string StoreFields = "external_games.game,external_games.external_game_source.name,external_games.uid,external_games.url," +
        "external_games.platform.name,external_games.countries,websites.url";
    private const string MetadataFields = SearchFields + ",parent_game," + StoreFields + "," + ImageFields +
        ",summary,genres.name,involved_companies.company.name,involved_companies.developer,involved_companies.publisher";
    // IGDB's game_type IDs retain the values of the former category enum.
    private const int MainGame = 0;
    private const int Update = 14;
    private const string Variants = "3,8,9,11"; // Bundle, remake, remaster, port.
    private static readonly (string Name, string Filter, int Limit)[] SearchTiers =
    [
        ("main", $"game_type = {MainGame} & version_parent = null", 12),
        ("variants", $"game_type = ({Variants})", 8),
        ("editions", $"game_type = {MainGame} & version_parent != null", 4),
        ("other", $"game_type != ({MainGame},{Variants},{Update}) | game_type = null", 6),
        ("updates", $"game_type = {Update}", 4)
    ];
    private readonly string? _clientId = configuration["Igdb:ClientId"];
    private readonly string? _clientSecret = configuration["Igdb:ClientSecret"];
    private readonly SemaphoreSlim _requests = new(1);
    private DateTimeOffset _nextRequest;
    private DateTimeOffset _tokenExpires;
    private string? _token;

    internal bool Enabled => !string.IsNullOrWhiteSpace(_clientId) && !string.IsNullOrWhiteSpace(_clientSecret);

    private static string SearchText(string title) => string.Concat(title.Select(character =>
        char.IsControl(character) || character is '"' or '\\' or ';' or '{' or '}' ? ' ' : character)).Trim();

    internal async Task<IgdbGame[]> Search(string title, CancellationToken token)
    {
        var query = SearchText(title);
        if (query.Length == 0) return [];

        // Filter by type before each limit so a broad search cannot crowd out the main games.
        var body = string.Join('\n', SearchTiers.Select(tier => FormattableString.Invariant(
            $"query games \"{tier.Name}\" {{ search \"{query}\"; fields {SearchFields}; where {tier.Filter}; limit {tier.Limit}; }};")));
        var groups = await Query<IgdbSearchGroup>(MultiQueryUrl, body, token);
        var byName = groups.ToLookup(group => group.Name, StringComparer.Ordinal);
        return SearchTiers.SelectMany(tier => byName[tier.Name].SelectMany(group => group.Result ?? [])
                .OrderByDescending(game => string.Equals(game.Name, title, StringComparison.OrdinalIgnoreCase))
                .Take(tier.Limit))
            .DistinctBy(game => game.Id).ToArray();
    }

    internal Task<IgdbGame?> SearchById(long id, CancellationToken token) => Find(id, SearchFields, token);

    internal Task<IgdbGame?> Get(long id, CancellationToken token) => Find(id, MetadataFields, token);

    internal Task<IgdbGame?> Art(long id, CancellationToken token) =>
        Find(id, "id,name,cover.image_id," + ImageFields, token);

    internal Task<IgdbGame[]> ArtBatch(IEnumerable<long> ids, CancellationToken token) =>
        GameBatch(ids, $"id,name,cover.image_id,{ImageFields}", 20, token);

    internal Task<IgdbGame[]> Stores(IEnumerable<long> ids, CancellationToken token) =>
        GameBatch(ids, $"id,game_type.type,parent_game,platforms.name,{StoreFields}", 200, token);

    // Consumers index these results by edition. Missing games are left alone.
    // A duplicate or foreign ID makes the response unsafe to apply.
    private async Task<IgdbGame[]> GameBatch(IEnumerable<long> ids, string fields, int limit, CancellationToken token)
    {
        var games = new List<IgdbGame>();
        foreach (var batch in ids.Where(id => id > 0).Distinct().Chunk(limit))
        {
            var filter = string.Join(',', batch.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var rows = await Query<IgdbGame>(GamesUrl,
                FormattableString.Invariant($"fields {fields}; where id = ({filter}); limit {limit};"), token);
            var expected = batch.ToHashSet();
            if (rows.Any(game => !expected.Remove(game.Id)))
                throw new IgdbUnavailableException("IGDB returned inconsistent game IDs. Try again shortly.", new JsonException());
            games.AddRange(rows);
        }
        return [.. games];
    }

    private async Task<IgdbGame?> Find(long id, string fields, CancellationToken token)
    {
        var games = await Query<IgdbGame>(GamesUrl, FormattableString.Invariant($"fields {fields}; where id = {id}; limit 1;"), token);
        return games.FirstOrDefault(game => game.Id == id);
    }

    private async Task<T[]> Query<T>(string url, string query, CancellationToken token)
    {
        await _requests.WaitAsync(token);
        try
        {
            using var client = clients.CreateClient("igdb");
            try
            {
                return await Send<T>(client, url, query, token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
            {
                _token = null;
                return await Send<T>(client, url, query, token);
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

    private async Task<T[]> Send<T>(HttpClient client, string url, string query, CancellationToken token)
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

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Client-ID", _clientId!);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = new StringContent(query);
        using var result = await client.SendAsync(request, token);
        result.EnsureSuccessStatusCode();
        var rows = await result.Content.ReadFromJsonAsync<T[]>(token);
        if (rows == null || rows.Any(row => row switch
        {
            null => true,
            IgdbGame game => InvalidGame(game),
            IgdbSearchGroup group => group.Result?.Any(InvalidGame) == true,
            _ => false
        })) throw new JsonException("Invalid IGDB result array.");
        return rows;
    }

    private static bool InvalidGame(IgdbGame? game) => game == null ||
        game.Genres?.Any(genre => genre == null || string.IsNullOrWhiteSpace(genre.Name)) == true ||
        game.InvolvedCompanies?.Any(row => row == null) == true ||
        game.Platforms?.Any(row => row == null) == true ||
        game.ExternalGames?.Any(row => row == null) == true ||
        game.Websites?.Any(row => row == null) == true ||
        game.Artworks?.Any(row => row == null) == true ||
        game.Screenshots?.Any(row => row == null) == true;

    private sealed record IgdbToken(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record IgdbSearchGroup(string Name, IgdbGame[]? Result);
}

internal sealed class IgdbUnavailableException(string message, Exception cause) : Exception(message, cause);

internal sealed record IgdbName(long Id, string Name);
internal sealed record IgdbType(string Type);
internal sealed record IgdbCover([property: JsonPropertyName("image_id")] string ImageId,
    int Width = 0, int Height = 0, bool Animated = false,
    [property: JsonPropertyName("image_type")] IgdbName? ImageType = null);
internal sealed record IgdbCompany(IgdbName Company, bool Developer, bool Publisher);

internal sealed record IgdbListing([property: JsonPropertyName("external_game_source")] IgdbName? Source,
    string? Uid, string? Url, IgdbName? Platform, int[]? Countries, long? Game = null);
internal sealed record IgdbWebsite(string? Url);

internal sealed record IgdbGame(long Id, string Name, string? Slug, string? Summary, IgdbCover? Cover,
    IgdbName[]? Genres, IgdbName[]? Platforms,
    [property: JsonPropertyName("first_release_date")] long? FirstReleaseDate,
    [property: JsonPropertyName("game_type")] IgdbType? GameType,
    [property: JsonPropertyName("involved_companies")] IgdbCompany[]? InvolvedCompanies,
    [property: JsonPropertyName("external_games")] IgdbListing[]? ExternalGames = null, IgdbWebsite[]? Websites = null,
    IgdbCover[]? Artworks = null, IgdbCover[]? Screenshots = null,
    [property: JsonPropertyName("parent_game")] long? ParentGame = null,
    [property: JsonPropertyName("version_parent")] long? VersionParent = null, long[]? Ports = null)
{
    internal long? ParentId => ParentGame is > 0 && ParentGame != Id ? ParentGame : null;

    internal string[] PlatformNames() => (Platforms ?? []).Select(item => item?.Name?.Trim())
        .OfType<string>().Where(name => name.Length is > 0 and <= 250 && !name.Any(char.IsControl))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal IgdbDiscovery Discover(PlatformMap map) => IgdbDiscovery.For(this, map);

    internal Storefront[] Listings(PlatformMap map) => Discover(map).Listings;

    internal string? CoverUrl(string size) => Cover is { Animated: false, ImageId: { } imageId } && GameArtwork.ValidId(imageId)
        ? $"https://images.igdb.com/igdb/image/upload/t_{size}/{Uri.EscapeDataString(imageId)}.jpg" : null;

    internal DateTimeOffset? ReleasedAt => FirstReleaseDate is >= -62135596800 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(FirstReleaseDate.Value) : null;

    internal string? ReleaseDate => ReleasedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
