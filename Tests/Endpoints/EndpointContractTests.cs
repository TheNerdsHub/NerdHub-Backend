using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;

namespace NerdHub.Tests.Endpoints;

public sealed class EndpointContractTests : IDisposable
{
    private readonly EndpointHost _host = new();
    private const string SteamId = "76561198000000001";
    private const string RequestLink = """{"provider":"discord","accountId":"42","revision":0,"action":"request","sessionId":"test-session"}""";
    private const string ReviewLink = """{"provider":"discord","accountId":"42","revision":1,"action":"reject","sessionId":"test-session","memberId":"missing","confirmed":true}""";
    private const string AssignLinks = """{"sessionId":"test-session","source":"signins","confirmed":true,"assignments":[]}""";

    internal const string ScheduleBody = """
        {"task":{"kind":"prices"},"frequency":"hours","intervalHours":6,
         "timeZoneId":"America/New_York","localRunAt":"2099-01-01T03:00"}
        """;

    public static TheoryData<string, string, string, int, string?> Routes => new()
    {
        { "GET", "/", "public", 302, null },
        { "GET", "/api/info", "public", 200, null },
        { "GET", "/api/Version", "public", 200, null },
        { "GET", "/api/Version/health", "public", 200, null },
        { "GET", "/api/Version/ready", "public", 200, null },
        { "GET", "/api/Version/releases", "public", 200, null },
        { "GET", "/api/platforms", "public", 200, null },
        { "GET", "/api/platforms/admin", "admin", 200, null },
        { "POST", "/api/platforms/preview", "admin", 409, """{"revision":0,"entries":[]}""" },
        { "PUT", "/api/platforms", "admin", 409, """{"token":"invalid"}""" },
        { "GET", "/api/profile", "session", 200, null },
        { "GET", "/api/profile/members", "session", 200, null },
        { "POST", "/api/profile/connections", "session", 204, RequestLink },
        { "GET", "/api/profile/connections/review", "admin", 200, null },
        { "POST", "/api/profile/connections/review", "admin", 409, ReviewLink },
        { "GET", "/api/profile/connections/directory", "admin", 200, null },
        { "POST", "/api/profile/connections/assign", "admin", 400, AssignLinks },
        { "PUT", "/api/profile", "session", 200, """{"displayName":"New name","revision":0,"platforms":{}}""" },
        { "GET", "/api/session", "public", 200, null },
        { "GET", "/api/session/login", "public", 302, null },
        { "POST", "/api/session/logout", "session", 200, null },
        { "POST", "/api/party/plan", "session", 400, "{}" },
        { "POST", "/api/party/shortlists", "session", 400, "{}" },
        { "GET", "/api/party/shortlists", "member-bot", 200, null },
        { "GET", "/api/party/review", "admin", 200, null },
        { "POST", "/api/party/suggestions", "session", 400, "{}" },
        { "DELETE", "/api/party/suggestions/{id}", "admin", 409, null },
        { "GET", "/api/library-reviews", "admin", 200, null },
        { "GET", "/api/library-reviews/{id}", "admin", 404, null },
        { "POST", "/api/library-reviews/{id}/keep", "admin", 409, """{"gameId":"0123456789abcdef01234567","revision":1}""" },
        { "GET", "/api/catalog", "public", 200, null },
        { "GET", "/api/brackets", "member-bot", 200, null },
        { "GET", "/api/brackets/{id}", "member-bot", 404, null },
        { "DELETE", "/api/brackets/{id}", "admin", 404, null },
        { "POST", "/api/brackets", "admin", 201, """{"name":"Duel","size":2,"rounds":["Final"],"teams":["A","B"]}""" },
        { "PUT", "/api/brackets/{id}/winner", "admin-bot", 404, """{"match":1,"winner":"A","revision":0}""" },
        { "GET", "/api/brackets/{id}/standings", "session", 404, null },
        { "GET", "/api/brackets/{id}/picks", "session", 404, null },
        { "PUT", "/api/brackets/{id}/picks", "session", 404, """{"match":1,"winner":"A","revision":0}""" },
        { "GET", "/api/catalog/featured", "public", 200, null },
        { "GET", "/api/catalog/owners", "session", 200, null },
        { "GET", "/api/catalog/revision", "public", 200, null },
        { "GET", "/api/catalog/filters", "public", 200, null },
        { "GET", "/api/Games", "admin-bot", 200, null },
        { "POST", "/api/Games/manual", "admin", 201, null },
        { "GET", "/api/Games/submissions", "session", 200, null },
        { "GET", "/api/Games/submissions/suggestions", "session", 200, null },
        { "GET", "/api/Games/submissions/search", "session", 400, null },
        { "POST", "/api/Games/submissions", "session", 201, null },
        { "POST", "/api/Games/merge", "admin", 400, "{}" },
        { "POST", "/api/Games/merge-preview", "admin", 400, "[]" },
        { "GET", "/api/Games/merge-history", "admin", 200, null },
        { "POST", "/api/Games/undo-merge", "admin", 400, "{}" },
        { "GET", "/api/Games/merge-suggestions", "admin", 200, null },
        { "POST", "/api/Games/merge-suggestions/dismiss", "admin", 400, "{}" },
        { "GET", "/api/Games/metadata/unlinked", "admin", 200, null },
        { "GET", "/api/Games/metadata/igdb", "admin", 400, null },
        { "GET", "/api/Games/metadata/artwork", "admin", 503, null },
        { "GET", "/api/Games/metadata/steam", "admin", 400, null },
        { "POST", "/api/Games/metadata/by-id/{id}/igdb-preview", "admin", 400, "{}" },
        { "POST", "/api/Games/metadata/by-id/{id}/igdb", "admin", 400, "{}" },
        { "GET", "/api/Games/metadata/pending-steam", "admin", 200, null },
        { "POST", "/api/Games/metadata/pending-steam", "admin", 400, "[]" },
        { "GET", "/api/Games/metadata/manual-blacklist", "admin", 200, null },
        { "DELETE", "/api/Games/metadata/manual-blacklist/{id}", "admin", 204, null },
        { "POST", "/api/Games/metadata/by-id/{id}/blacklist-and-delete", "admin", 404, null },
        { "GET", "/api/Games/metadata/by-id/{id}/steam", "admin", 404, null },
        { "POST", "/api/Games/metadata/by-id/{id}/ignore-steam-match", "admin", 404, null },
        { "DELETE", "/api/Games/metadata/by-id/{id}/ignore-steam-match", "admin", 404, null },
        { "POST", "/api/Games/metadata/by-id/{id}/steam", "admin", 400, "{}" },
        { "POST", "/api/Games/playnite", "admin", 400, null },
        { "GET", "/api/Games/by-id/{id}", "public", 404, null },
        { "GET", "/api/Games/by-id/{id}/editor", "admin", 404, null },
        { "GET", "/api/Games/by-id/{id}/store-suggestions", "admin", 503, null },
        { "GET", "/api/Games/by-id/{id}/steamgriddb/search", "admin", 503, null },
        { "GET", "/api/Games/by-id/{id}/steamgriddb", "admin", 503, null },
        { "GET", "/api/Games/by-id/{id}/steamgriddb/preview", "admin", 404, null },
        { "GET", "/api/Games/by-id/{id}/cover", "public", 404, null },
        { "POST", "/api/Games/by-id/{id}/title", "admin", 404, """{"expectedRevision":0,"name":"Cleaned title"}""" },
        { "POST", "/api/Games/by-id/{id}/details", "admin", 404, """{"expectedRevision":0,"notes":"Emulator setup"}""" },
        { "POST", "/api/Games/by-id/{id}/party-play", "admin", 400, """{"expectedRevision":0,"partyPlay":{"minPlayers":9,"maxPlayers":4,"singleCopy":false}}""" },
        { "DELETE", "/api/Games/by-id/{id}", "admin", 404, null },
        { "POST", "/api/Games/blacklist", "admin", 400, "0" },
        { "GET", "/api/Games/blacklist", "admin", 200, null },
        { "DELETE", "/api/Games/blacklist/{appId}", "admin", 204, null },
        { "DELETE", "/api/Games/{appid}", "admin", 404, null },
        { "GET", "/api/Games/{appid}", "public", 404, null },
        { "GET", "/api/Games/{appId}/playtime", "session", 404, null },
        { "GET", "/api/steam/games/{appId}/achievements", "public", 404, null },
        { "GET", "/api/steam/games/{appId}/achievement-progress", "member-bot", 404, null },
        { "GET", "/api/steam/wishlists", "member-bot", 200, null },
        { "GET", "/api/wishlist-deals", "session", 200, null },
        { "GET", "/api/wishlist-deals/alerts", "session", 200, null },
        { "PUT", "/api/wishlist-deals/alerts", "session", 400, "{}" },
        { "DELETE", "/api/wishlist-deals/alerts/discord", "session", 204, null },
        { "POST", "/api/wishlist-deals/alerts/discord/claim", "bot", 204, null },
        { "POST", "/api/wishlist-deals/alerts/discord/complete", "bot", 409,
            """{"token":"0123456789abcdef0123456789abcdef","outcome":"sent"}""" },
        { "POST", "/api/Games/get-usernames", "admin-bot", 200, "[]" },
        { "GET", "/api/Games/get-all-usernames", "admin-bot", 200, null },
        { "POST", "/api/Games/add-or-update-user-mapping", "admin", 200,
            """{"steamId":"76561198000000001","username":"Unit fixture","discordId":"123"}""" },
        { "PUT", "/api/Games/accounts/{steamId}/primary", "admin", 404, """{"primarySteamId":null}""" },
        { "POST", "/api/Games/update-game-info/{appid}", "admin", 404, null },
        { "POST", "/api/Games/update-owned-games", "admin", 200, "\"" + SteamId + "\"" },
        { "POST", "/api/Games/start-update", "admin", 200, "\"" + SteamId + "\"" },
        { "POST", "/api/Games/start-price-update", "admin", 200, null },
        { "POST", "/api/Games/start-game-info-update", "admin", 200, null },
        { "GET", "/api/Games/update-progress/{operationId}", "admin", 404, null },
        { "GET", "/api/Games/update-result/{operationId}", "admin", 404, null },
        { "GET", "/api/game-lookup", "admin-bot", 400, null },
        { "GET", "/api/game-lookup/random", "admin-bot", 404, null },
        { "POST", "/api/game-lookup/shared", "admin-bot", 200, "{}" },
        { "GET", "/api/update-jobs", "admin", 200, null },
        { "POST", "/api/update-jobs/{operationId}/cancel", "admin", 404, null },
        { "POST", "/api/update-jobs/{operationId}/retry", "admin", 404, null },
        { "POST", "/api/update-jobs", "admin", 202, """{"kind":"prices"}""" },
        { "POST", "/api/update-jobs/{operationId}/blacklist", "admin", 404, "[123]" },
        { "GET", "/api/update-jobs/{operationId}", "admin", 404, null },
        { "GET", "/api/scheduled-tasks", "admin", 200, null },
        { "POST", "/api/scheduled-tasks", "admin", 201, ScheduleBody },
        { "PUT", "/api/scheduled-tasks/{id}", "admin", 404, ScheduleBody },
        { "POST", "/api/scheduled-tasks/{id}/enabled", "admin", 404, """{"enabled":false}""" },
        { "DELETE", "/api/scheduled-tasks/{id}", "admin", 404, null },
        { "GET", "/api/Games/providers", "admin", 200, null },
        { "GET", "/api/Quotes", "admin-bot", 200, null },
        { "GET", "/api/Quotes/page", "member-bot", 200, null },
        { "GET", "/api/Quotes/library", "session", 200, null },
        { "GET", "/api/Quotes/filters", "member-bot", 200, null },
        { "GET", "/api/Quotes/archived/page", "session", 200, null },
        { "GET", "/api/Quotes/archived/library", "session", 200, null },
        { "GET", "/api/Quotes/archived/filters", "session", 200, null },
        { "GET", "/api/Quotes/selection", "admin", 400, null },
        { "GET", "/api/Quotes/selection/visible", "admin", 200, null },
        { "POST", "/api/Quotes/selection/speakers", "admin", 400, """{"ids":[],"archived":false}""" },
        { "POST", "/api/Quotes/selection/speakers/preview", "admin", 409, """{"selection":"stale","source":"Me","target":"Bailey","updateDialogue":true}""" },
        { "POST", "/api/Quotes/selection/speakers/page", "admin", 409, """{"token":"stale","page":1}""" },
        { "PATCH", "/api/Quotes/selection/speakers", "admin", 409, """{"token":"stale"}""" },
        { "GET", "/api/Quotes/speakers", "admin", 200, null },
        { "PUT", "/api/Quotes/speakers", "admin", 400, """{"source":"missing","target":"missing","revision":0}""" },
        { "PUT", "/api/Quotes/speakers/groups", "admin", 400, """{"name":"Group","members":["missing"],"revision":0}""" },
        { "DELETE", "/api/Quotes/speakers/groups/{id}", "admin", 400, null },
        { "GET", "/api/Quotes/{id}/speakers", "admin", 404, null },
        { "POST", "/api/Quotes/{id}/speakers/preview", "admin", 404, """{"revision":0,"aliasRevision":0,"speakers":[]}""" },
        { "PATCH", "/api/Quotes/{id}/speakers", "admin", 409, """{"revision":0,"token":"stale"}""" },
        { "PUT", "/api/Quotes/archive", "admin", 200, """{"ids":["0123456789abcdef01234567"],"archived":true}""" },
        { "GET", "/api/Quotes/random", "member-bot", 404, null },
        { "GET", "/api/Quotes/daily", "member-bot", 404, null },
        { "GET", "/api/Quotes/daily/poster", "bot", 400, null },
        { "POST", "/api/Quotes", "admin-bot", 201, """{"quoteText":"Unit fixture"}""" },
        { "DELETE", "/api/Quotes/{id}", "admin", 404, null },
        { "GET", "/api/QuoteCategories", "admin-bot", 200, null },
        { "POST", "/api/QuoteCategories", "admin-bot", 201, """{"guildId":"71","categoryId":"72"}""" },
        { "GET", "/api/QuoteCategories/guild/{guildId}", "admin-bot", 404, null },
        { "DELETE", "/api/QuoteCategories/guild/{guildId}", "admin-bot", 404, null },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EndpointStatusForEachActor(string method, string route, string access, int allowedStatus, string? body)
    {
        var path = ExamplePath(route);
        foreach (var actor in Enum.GetValues<Actor>())
        {
            using var client = await _host.ClientAsync(actor);
            var botQuote = actor == Actor.Bot && path.StartsWith("/api/Quotes", StringComparison.Ordinal);
            using var response = await Send(client, method,
                botQuote && method == "GET" ? path + "?guildId=71" : path,
                botQuote && method == "POST" ? """{"quoteText":"Unit fixture","guildId":"71"}""" : body);
            var status = ExpectedStatus(access, actor, allowedStatus);
            Assert.True((int)response.StatusCode == status,
                $"{method} {path} as {actor}: expected {status}, got {(int)response.StatusCode}. " +
                await response.Content.ReadAsStringAsync());
        }
    }

    private static string ExamplePath(string route) => route.Replace("{appid}", "200").Replace("{appId}", "200")
            .Replace("{operationId}", "missing-job").Replace("{guildId}", "71")
            .Replace("{steamId}", SteamId)
            .Replace("{id}", "0123456789abcdef01234567");

    [Theory]
    [InlineData("nerdhub-admins", true)]
    [InlineData("nerdhub-members", false)]
    [InlineData("NerdHub-Admins", false)]
    public async Task OidcGroupControlsAdminPermissionAndSession(string group, bool isAdmin)
    {
        using var client = await _host.ClientAsync(Actor.Member, csrf: false, group: group);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.Equal(isAdmin, session.GetProperty("user").GetProperty("isAdmin").GetBoolean());
        using var response = await client.GetAsync("/api/update-jobs");
        Assert.Equal(isAdmin ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OpenInstallationAllowsAllBrowserOperationsWithoutAnIdentity()
    {
        using var host = new EndpointHost(oidc: false);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.False(session.GetProperty("loginEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, session.GetProperty("user").ValueKind);
        using var missingToken = await Send(client, "POST", "/api/update-jobs", """{"kind":"prices"}""");
        Assert.Equal(400, (int)missingToken.StatusCode);
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", session.GetProperty("csrfToken").GetString());
        foreach (var row in Routes)
        {
            var path = ExamplePath((string)row[1]!);
            var expected = path switch
            {
                "/api/session/login" or "/api/session/logout" => 404,
                _ when path.StartsWith("/api/profile", StringComparison.Ordinal) => 401,
                "/api/wishlist-deals/alerts" or "/api/wishlist-deals/alerts/discord" => 401,
                _ when (string)row[2]! == "bot" => 401,
                _ => (int)row[3]!
            };
            using var response = await Send(client, (string)row[0]!, path, (string?)row[4]);
            Assert.True((int)response.StatusCode == expected, $"{path}: expected {expected}, got {response.StatusCode}");
        }

        using var bot = await host.ClientAsync(Actor.Bot);
        using var capture = await Send(bot, "POST", "/api/Quotes", """{"quoteText":"Fixture","guildId":"71"}""");
        Assert.Equal(201, (int)capture.StatusCode);
        using var denied = await Send(bot, "POST", "/api/Games/add-or-update-user-mapping", "{}");
        Assert.Equal(401, (int)denied.StatusCode);
        foreach (var endpoint in new[] { "page", "library", "filters" })
        {
            using var archive = await bot.GetAsync($"/api/Quotes/archived/{endpoint}?guildId=71");
            Assert.Equal(HttpStatusCode.Unauthorized, archive.StatusCode);
        }
    }

    [Fact]
    public void IncompleteOidcConfigurationDoesNotOpenAccess()
    {
        using var app = _host.WithWebHostBuilder(builder => builder.UseSetting("Auth:ClientSecret", ""));
        var error = Assert.Throws<InvalidOperationException>(() => app.CreateClient());
        Assert.Contains("Auth:ClientSecret", error.Message);
    }

    [Fact]
    public async Task PrivateHttpInstallationCanWriteWithoutSigningIn()
    {
        using var host = new EndpointHost(oidc: false);
        using var production = host.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = production.CreateClient(new() { BaseAddress = new Uri("http://192.168.1.10") });
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", session.GetProperty("csrfToken").GetString());
        using var response = await Send(client, "POST", "/api/update-jobs", """{"kind":"prices"}""");
        Assert.Equal(202, (int)response.StatusCode);
    }

    [Fact]
    public async Task MatrixCoversAllDocumentedOperations()
    {
        using var client = await _host.ClientAsync(Actor.Anonymous);
        var spec = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        string[] methods = ["get", "post", "put", "patch", "delete", "head", "options", "trace"];
        var documented = spec.GetProperty("paths").EnumerateObject().SelectMany(path =>
            path.Value.EnumerateObject().Where(op => methods.Contains(op.Name)).Select(op => $"{op.Name} {path.Name}"));
        var covered = Routes.Select(row => $"{row[0]} {row[1]}");
        Assert.Equal(documented.Order(StringComparer.OrdinalIgnoreCase), covered.Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("POST", "/api/platforms/preview", """{"revision":1,"entries":[]}""")]
    [InlineData("PUT", "/api/platforms", """{"token":"invalid"}""")]
    [InlineData("PUT", "/api/profile", """{"displayName":"New name","revision":0,"platforms":{}}""")]
    [InlineData("POST", "/api/profile/connections", RequestLink)]
    [InlineData("POST", "/api/profile/connections/review", ReviewLink)]
    [InlineData("POST", "/api/profile/connections/assign", AssignLinks)]
    [InlineData("DELETE", "/api/wishlist-deals/alerts/discord", null)]
    [InlineData("POST", "/api/session/logout", null)]
    [InlineData("POST", "/api/update-jobs", """{"kind":"prices"}""")]
    [InlineData("POST", "/api/scheduled-tasks", ScheduleBody)]
    [InlineData("POST", "/api/Quotes", """{"quoteText":"Blocked"}""")]
    [InlineData("PUT", "/api/Quotes/archive", """{"ids":["0123456789abcdef01234567"],"archived":true}""")]
    [InlineData("POST", "/api/Quotes/selection/speakers", """{"ids":["0123456789abcdef01234567"],"archived":false}""")]
    [InlineData("POST", "/api/Quotes/selection/speakers/preview", """{"selection":"stale","source":"Me","target":"Bailey","updateDialogue":true}""")]
    [InlineData("POST", "/api/Quotes/selection/speakers/page", """{"token":"stale","page":1}""")]
    [InlineData("PATCH", "/api/Quotes/selection/speakers", """{"token":"stale"}""")]
    [InlineData("PUT", "/api/Quotes/speakers", """{"source":"Alex","target":"Alexander","revision":0}""")]
    [InlineData("PUT", "/api/Quotes/speakers/groups", """{"name":"Group","members":[],"revision":0}""")]
    [InlineData("DELETE", "/api/Quotes/speakers/groups/0123456789abcdef01234567?revision=1", null)]
    [InlineData("POST", "/api/Quotes/0123456789abcdef01234567/speakers/preview", """{"revision":0,"aliasRevision":0,"speakers":[]}""")]
    [InlineData("PATCH", "/api/Quotes/0123456789abcdef01234567/speakers", """{"revision":0,"token":"stale"}""")]
    [InlineData("DELETE", "/api/Quotes/0123456789abcdef01234567", null)]
    [InlineData("DELETE", "/api/brackets/0123456789abcdef01234567", null)]
    [InlineData("POST", "/api/Games/get-usernames", "[]")]
    [InlineData("POST", "/api/Games/manual", null)]
    [InlineData("POST", "/api/Games/submissions", null)]
    public async Task CookieAuthenticatedWritesRequireCsrf(string method, string path, string? body)
    {
        using var client = await _host.ClientAsync(Actor.Admin, csrf: false);
        using var response = await Send(client, method, path, body);
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("refresh", response.Headers.GetValues("X-NerdHub-CSRF").Single());
    }

    public void Dispose() => _host.Dispose();

    internal static async Task<HttpResponseMessage> Send(HttpClient client, string method, string path, string? json = null,
        string mediaType = "application/json")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST" && path is "/api/Games/manual" or "/api/Games/submissions")
            request.Content = new MultipartFormDataContent
            {
                { new StringContent("Fixture game"), "Name" },
                { new StringContent("Nintendo 64"), "Platform" }
            };
        else if (method == "POST" && path == "/api/Games/playnite")
            request.Content = new MultipartFormDataContent
            {
                { new StringContent("invalid"), "steamId" },
                { new StringContent("Name,Sources,Game Id"), "file", "library.csv" }
            };
        else if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, mediaType);
        return await client.SendAsync(request);
    }

    private static int ExpectedStatus(string access, Actor actor, int allowed) => (access, actor) switch
    {
        ("public", _) => allowed,
        ("bot", Actor.Bot) => allowed,
        ("bot", _) => 401,
        ("session", Actor.Member or Actor.Admin) => allowed,
        ("member-bot", Actor.Member or Actor.Admin or Actor.Bot) => allowed,
        ("admin-bot", Actor.Admin or Actor.Bot) => allowed,
        ("admin", Actor.Admin) => allowed,
        (_, Actor.Member) => 403,
        _ => 401
    };
}
