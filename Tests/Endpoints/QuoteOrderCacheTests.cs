using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public class QuoteOrderCacheTests
{
    private const string Search = "/api/Quotes/page?guildId=71&search=fixture&groupBy=quotedPersons";

    private static QuoteHeader Header(Quote quote) =>
        new(quote.Id!, quote.Timestamp, quote.QuotedPersons, quote.Submitter, quote.DiscordUserId, quote.ChannelName);

    private static Quote[] Seed(EndpointHost host)
    {
        var quotes = Enumerable.Range(0, QuoteQuery.PageSize + 1).Select(i => new Quote
        {
            Id = ObjectId.GenerateNewId().ToString(), Timestamp = DateTime.UnixEpoch.AddMinutes(i),
            QuoteText = $"fixture {i}", GuildId = "71", QuotedPersons = ["Alice", "Bob"],
            Submitter = "Logger", DiscordUserId = "42", ChannelName = "general"
        }).ToArray();
        EndpointHost.Find(host.Quotes, quotes);
        EndpointHost.Find<Quote, QuoteHeader>(host.Quotes, quotes.Select(Header).ToArray());
        return quotes;
    }

    private static int HeaderReads(EndpointHost host) => host.Quotes.Invocations.Count(call =>
        call.Method.Name == "FindAsync" && call.Arguments[1] is FindOptions<Quote, QuoteHeader>);

    [Fact]
    public async Task LibrarySendsEachQuoteOnceAndValidatesTheCurrentRepresentation()
    {
        using var host = new EndpointHost();
        var quotes = Seed(host);
        using var member = await host.ClientAsync(Actor.Member);
        const string path = "/api/Quotes/library?guildId=71&groupBy=quotedPersons";
        using var first = await member.GetAsync(path);
        first.EnsureSuccessStatusCode();
        Assert.True(first.Headers.CacheControl?.NoStore);
        Assert.NotNull(first.Headers.ETag);
        var json = await first.Content.ReadAsStringAsync();
        Assert.DoesNotContain("discordUserId", json);
        Assert.DoesNotContain("speakerHistory", json);
        var result = JsonSerializer.Deserialize<QuoteLibrary>(json, JsonSerializerOptions.Web)!;
        Assert.Equal(quotes.Length, result.UnfilteredTotal);
        Assert.Equal(quotes.Length, result.Items.Length);
        Assert.Equal(["Alice", "Bob"], result.Groups.Select(group => group.Label));
        foreach (var group in result.Groups)
            Assert.Equal(quotes.Reverse().Select(q => q.Id), group.Indexes.Select(index => result.Items[index].Id));
        Assert.Equal(0, HeaderReads(host));

        member.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag);
        using var unchanged = await member.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal(first.Headers.ETag, unchanged.Headers.ETag);
        Assert.Empty(await unchanged.Content.ReadAsByteArrayAsync());

        quotes[0].QuoteText = "Updated on a different instance";
        using var changed = await member.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(first.Headers.ETag, changed.Headers.ETag);
        Assert.Contains(quotes[0].QuoteText, await changed.Content.ReadAsStringAsync());
        using var regrouped = await member.GetAsync(path.Replace("quotedPersons", "submitter"));
        var library = await regrouped.Content.ReadFromJsonAsync<QuoteLibrary>();
        Assert.Equal("Logger", Assert.Single(library!.Groups).Label);
    }

    [Fact]
    public async Task BrowserLibraryHonorsAccessBeforeConditionalRequests()
    {
        using var host = new EndpointHost();
        Seed(host);
        const string active = "/api/Quotes/library";
        const string archived = "/api/Quotes/archived/library";
        using var admin = await host.ClientAsync(Actor.Admin);
        using var allowed = await admin.GetAsync(archived);
        allowed.EnsureSuccessStatusCode();
        using var member = await host.ClientAsync(Actor.Member);
        member.DefaultRequestHeaders.IfNoneMatch.Add(allowed.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await member.GetAsync(archived)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await member.GetAsync(active + "?groupBy=invalid")).StatusCode);
        foreach (var actor in new[] { Actor.Anonymous, Actor.Bot })
        {
            using var client = await host.ClientAsync(actor);
            client.DefaultRequestHeaders.IfNoneMatch.Add(allowed.Headers.ETag!);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(active)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(archived)).StatusCode);
        }
    }

    [Fact]
    public async Task SuccessivePagesReuseOneOrderButRefetchVisibleCardsAndKeepSeparateTotals()
    {
        using var host = new EndpointHost();
        var quotes = Seed(host);
        using var member = await host.ClientAsync(Actor.Member);
        var first = await member.GetFromJsonAsync<JsonElement>(Search);
        Assert.Equal(quotes.Length, first.GetProperty("total").GetInt32());
        Assert.Equal(quotes.Length * 2, first.GetProperty("groupedTotal").GetInt32());
        Assert.Equal(QuoteQuery.PageSize, first.GetProperty("items").GetArrayLength());

        quotes[0].QuoteText = "fixture updated";
        var second = await member.GetFromJsonAsync<JsonElement>(Search + "&page=2&includeTotal=false");
        var items = second.GetProperty("items");
        Assert.Equal("fixture updated", items[0].GetProperty("quoteText").GetString());
        Assert.Equal("Alice", items[0].GetProperty("group").GetProperty("label").GetString());
        Assert.Equal("Bob", items[1].GetProperty("group").GetProperty("label").GetString());
        Assert.Equal(quotes.Length, items[1].GetProperty("group").GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("total").ValueKind);
        Assert.True(second.GetProperty("hasMore").GetBoolean());

        var pastEnd = await member.GetFromJsonAsync<JsonElement>(Search + "&page=4&includeTotal=false");
        Assert.False(pastEnd.GetProperty("hasMore").GetBoolean());
        Assert.Equal(quotes.Length * 2, pastEnd.GetProperty("groupedTotal").GetInt32());
        Assert.Equal(1, HeaderReads(host));
        var reads = host.Quotes.Invocations.Where(call =>
            call.Method.Name == "FindAsync" && call.Arguments[1] is FindOptions<Quote, Quote>).ToArray();
        Assert.Equal(2, reads.Length);
        var filter = ((FilterDefinition<Quote>)reads[1].Arguments[0]).Render(EndpointHost.RenderArgs(host.Quotes));
        Assert.Equal("71", filter["guildId"].AsString);
        Assert.True(filter["archived"]["$ne"].AsBoolean);
        Assert.Equal("fixture", filter["$or"][0]["quoteText"].AsBsonRegularExpression.Pattern);
        Assert.Equal(QuoteQuery.PageSize, filter["_id"]["$in"].AsBsonArray.Count);
    }

    [Fact]
    public async Task RefreshingHeaderSnapshotAlsoRefreshesUnfilteredGroupOrder()
    {
        using var host = new EndpointHost();
        var quotes = Seed(host);
        using var member = await host.ClientAsync(Actor.Member);
        const string page = "/api/Quotes/page?guildId=71&groupBy=quotedPersons";
        var before = await member.GetFromJsonAsync<JsonElement>(page);
        Assert.Equal(quotes.Length, before.GetProperty("total").GetInt32());

        // Simulate a write by another process, followed by expiry of the shared
        // headers. The local write revision and browser session haven't changed.
        var latest = new Quote
        {
            Id = ObjectId.GenerateNewId().ToString(), Timestamp = DateTime.UtcNow,
            QuoteText = "new quote", GuildId = "71", QuotedPersons = ["Cara"], Submitter = "Logger"
        };
        var all = quotes.Append(latest).ToArray();
        EndpointHost.Find(host.Quotes, all);
        EndpointHost.Find<Quote, QuoteHeader>(host.Quotes, all.Select(Header).ToArray());
        host.Services.GetRequiredService<IMemoryCache>().Remove(("quote-headers", "71", false));

        var filters = await member.GetFromJsonAsync<JsonElement>("/api/Quotes/filters?guildId=71");
        Assert.Contains(filters.GetProperty("persons").EnumerateArray(), label => label.GetString() == "Cara");
        var after = await member.GetFromJsonAsync<JsonElement>(page);
        Assert.Equal(all.Length, after.GetProperty("total").GetInt32());
        Assert.Equal("Cara", after.GetProperty("items")[0].GetProperty("group").GetProperty("label").GetString());
        Assert.Equal(2, HeaderReads(host));
    }

    [Fact]
    public async Task FilteredOrdersStayWithinOneAccountAndArchiveAndBypassBotRequests()
    {
        using var host = new EndpointHost();
        Seed(host);
        using var admin = await host.ClientAsync(Actor.Admin);
        using var member = await host.ClientAsync(Actor.Member);
        using var other = await host.ClientAsync(Actor.Member, issuer: "another-issuer");
        using var bot = await host.ClientAsync(Actor.Bot);
        var archived = Search.Replace("/page", "/archived/page");
        await admin.GetFromJsonAsync<JsonElement>(Search);
        await admin.GetFromJsonAsync<JsonElement>(archived);
        var freshId = ObjectId.GenerateNewId().ToString();
        EndpointHost.Find<Quote, string?>(host.Quotes, freshId);
        var selection = await admin.GetFromJsonAsync<string[]>(Search.Replace("/page", "/selection/visible"));
        Assert.Equal(freshId, Assert.Single(selection!));

        await member.GetFromJsonAsync<JsonElement>(Search);
        await member.GetFromJsonAsync<JsonElement>(Search + "&page=2");
        await other.GetFromJsonAsync<JsonElement>(Search);
        await member.GetFromJsonAsync<JsonElement>(archived);
        Assert.Equal(5, HeaderReads(host));
        await bot.GetFromJsonAsync<JsonElement>(Search);
        await bot.GetFromJsonAsync<JsonElement>(Search);
        Assert.Equal(7, HeaderReads(host));
    }

    [Fact]
    public async Task AReadThatStartedBeforeAnEditCannotRestoreTheOldOrder()
    {
        using var host = new EndpointHost();
        var quotes = Seed(host);
        using var admin = await host.ClientAsync(Actor.Admin);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IAsyncCursor<QuoteHeader>>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Quotes.Setup(collection => collection.FindAsync(It.IsAny<FilterDefinition<Quote>>(),
            It.IsAny<FindOptions<Quote, QuoteHeader>>(), It.IsAny<CancellationToken>())).Returns(() =>
        {
            started.SetResult();
            return pending.Task;
        });
        var before = admin.GetFromJsonAsync<JsonElement>(Search);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var archive = await admin.PutAsJsonAsync("/api/Quotes/archive",
            new { ids = quotes.Select(quote => quote.Id), archived = true });
        archive.EnsureSuccessStatusCode();
        EndpointHost.Find<Quote, QuoteHeader>(host.Quotes);
        pending.SetResult(EndpointHost.Cursor(quotes.Select(Header).ToArray()));
        await before;
        var after = await admin.GetFromJsonAsync<JsonElement>(Search);
        Assert.Equal(0, after.GetProperty("total").GetInt32());
        Assert.Equal(2, HeaderReads(host));
    }

    [Fact]
    public async Task OpenInstallationsDoNotSharePrivateSearchesAcrossAnonymousRequests()
    {
        using var host = new EndpointHost(oidc: false);
        Seed(host);
        using var browser = await host.ClientAsync(Actor.Anonymous);
        await browser.GetFromJsonAsync<JsonElement>(Search);
        await browser.GetFromJsonAsync<JsonElement>(Search + "&page=2");
        Assert.Equal(2, HeaderReads(host));
    }

    [Fact]
    public async Task ArchiveEditsAliasChangesAndLoggerRenamesInvalidateTheOrder()
    {
        using var host = new EndpointHost();
        var quotes = Seed(host);
        using var admin = await host.ClientAsync(Actor.Admin);
        await admin.GetFromJsonAsync<JsonElement>(Search);
        using var archive = await admin.PutAsJsonAsync("/api/Quotes/archive", new { ids = new[] { quotes[0].Id }, archived = true });
        archive.EnsureSuccessStatusCode();
        await admin.GetFromJsonAsync<JsonElement>(Search);
        Assert.Equal(2, HeaderReads(host));

        var aliases = host.Services.GetRequiredService<IMongoClient>().GetDatabase("NH-Quotes")
            .GetCollection<QuoteAliases>("speaker-aliases");
        EndpointHost.Find(Mock.Get(aliases), new QuoteAliases { Revision = 1, Rules = [new("Alice", "Alex")] });
        var renamed = await admin.GetFromJsonAsync<JsonElement>(Search);
        Assert.Equal("Alex", renamed.GetProperty("items")[0].GetProperty("group").GetProperty("label").GetString());
        Assert.Equal(3, HeaderReads(host));

        var byLogger = Search.Replace("quotedPersons", "submitter");
        var logger = new UserMapping { SteamId = "1", DiscordId = "42", Username = "Original" };
        EndpointHost.Find(host.Mappings, logger);
        await admin.GetFromJsonAsync<JsonElement>(byLogger);
        logger.Nickname = "Latest";
        var updated = await admin.GetFromJsonAsync<JsonElement>(byLogger);
        Assert.Equal("Latest", updated.GetProperty("items")[0].GetProperty("group").GetProperty("label").GetString());
        Assert.Equal(5, HeaderReads(host));
    }

    [Fact]
    public void KeysIsolateLoginsAndAllFilterDimensionsAndDoNotRetainRawSearches()
    {
        var revision = Guid.NewGuid();
        var names = new QuoteLabels(new(), []);
        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "member")], "cookies"));
        string? Key(QuoteQuery query, string? session = "login") =>
            QuoteOrderCache.Key(member, session, revision, false, query, names);
        var key = Key(new());
        Assert.NotNull(key);
        Assert.Null(Key(new(), null));
        Assert.Null(Key(new() { Quote = ObjectId.GenerateNewId().ToString() }));
        Assert.NotEqual(key, Key(new(), "next-login"));
        Assert.NotEqual(Key(new() { Persons = ["A,B"] }), Key(new() { Persons = ["A", "B"] }));
        Assert.DoesNotContain("personal", Key(new() { Search = "personal" }));
        QuoteQuery[] variations =
        [
            new() { GuildId = "71" }, new() { Search = "fixture" }, new() { Persons = ["Alice"] },
            new() { Submitters = ["Alice"] }, new() { Channels = ["Alice"] }, new() { SpeakerGroups = ["Alice"] },
            new() { From = DateTimeOffset.UnixEpoch }, new() { Before = DateTimeOffset.UnixEpoch },
            new() { Sort = "submitter" }, new() { Descending = false }, new() { GroupBy = "channel" }
        ];
        Assert.Equal(variations.Length + 1, variations.Select(q => Key(q)).Append(key).Distinct().Count());
    }

    [Fact]
    public void OnlyMultiPageOrdersWithinTheBudgetAreRetained()
    {
        using var cache = new QuoteOrderCache();
        var placement = new QuotePlacement(ObjectId.GenerateNewId().ToString(), null);
        foreach (var count in new[] { QuoteQuery.PageSize, QuoteQuery.PageSize + 1, 100_000 })
        {
            var key = count.ToString();
            var result = new QuoteOrderCache.Result(count, Enumerable.Repeat(placement, count).ToArray());
            cache.Store(key, result);
            Assert.Same(count == QuoteQuery.PageSize + 1 ? result : null, cache.Get(key));
        }
    }
}
