using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

internal enum Actor { Anonymous, Member, Admin, Bot }

internal sealed class EndpointHost : WebApplicationFactory<Program>
{
    private const string BotToken = "endpoint-test-token";
    private const string AdminSubject = "endpoint-test-admin";
    private readonly Mock<IMongoClient> _mongo = new(MockBehavior.Strict);
    private readonly Mock<IMongoDatabase> _gamesDb = new(MockBehavior.Strict);
    private readonly Mock<IMongoDatabase> _quotesDb = new(MockBehavior.Strict);
    private readonly Mock<IMongoDatabase> _adminDb = new(MockBehavior.Strict);

    public Mock<IMongoCollection<GameDetails>> Games { get; }
    public Mock<IMongoCollection<Bracket>> Brackets { get; }
    public Mock<IMongoCollection<BracketPicks>> Picks { get; }
    public Mock<IMongoCollection<Quote>> Quotes { get; }
    public Mock<IMongoCollection<QuoteCategory>> Categories { get; }
    public Mock<IMongoCollection<UserMapping>> Mappings { get; }
    public Mock<IMongoCollection<MemberConnections>> Connections { get; }
    public Mock<IMongoCollection<MemberLogin>> Logins { get; }
    public Mock<IMongoCollection<UpdateJob>> Jobs { get; }
    public Mock<IMongoCollection<ScheduledTask>> Schedules { get; }
    public Mock<IMongoCollection<SteamWishlist>> Wishlists { get; }
    public Mock<IMongoCollection<BlacklistedAppId>> Blacklist { get; }
    public Mock<IMongoCollection<ManualGameBlacklist.Entry>> ManualBlacklist { get; }
    public List<string> SteamRequests { get; } = [];
    public Func<Uri, HttpResponseMessage> SteamResponse { get; set; } = _ =>
        new(HttpStatusCode.OK) { Content = new StringContent("""{"response":{"game_count":0,"games":[]}}""") };

    private readonly bool _oidc;
    private readonly HttpMessageHandler? _igdb;
    private readonly HttpMessageHandler? _imgproxy;

    public EndpointHost(bool oidc = true, HttpMessageHandler? igdb = null, HttpMessageHandler? imgproxy = null)
    {
        _oidc = oidc;
        _igdb = igdb;
        _imgproxy = imgproxy;
        _mongo.Setup(client => client.GetDatabase("NH-Games", null)).Returns(_gamesDb.Object);
        _mongo.Setup(client => client.GetDatabase("NH-Quotes", null)).Returns(_quotesDb.Object);
        _mongo.Setup(client => client.GetDatabase("admin", null)).Returns(_adminDb.Object);
        SetPingResult(true);
        Games = Collection<GameDetails>(_gamesDb, "games");
        Brackets = Collection<Bracket>(_gamesDb, "brackets");
        Picks = Collection<BracketPicks>(_gamesDb, "bracketPicks");
        Delete(Brackets, 0);
        Delete(Picks, 0);
        Collection<GameMergeState>(_gamesDb, "gameMerges");
        Collection<GameMergeDismissal>(_gamesDb, "gameMergeDismissals");
        Quotes = Collection<Quote>(_quotesDb, "quotes");
        Collection<QuoteAliases>(_quotesDb, "speaker-aliases");
        var rotations = Collection<DailyRotation>(_quotesDb, "dailyRotations");
        rotations.Setup(collection => collection.ReplaceOneAsync(It.IsAny<FilterDefinition<DailyRotation>>(),
            It.IsAny<DailyRotation>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));
        Find<Quote, QuoteHeader>(Quotes);
        Find<Quote, List<string>>(Quotes);
        Categories = Collection<QuoteCategory>(_quotesDb, "quote-categories");
        var reviews = Collection<LibraryReview>(_gamesDb, "libraryReviews");
        reviews.Setup(value => value.UpdateOneAsync(It.IsAny<FilterDefinition<LibraryReview>>(),
            It.IsAny<UpdateDefinition<LibraryReview>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, null));
        Collection<GameNightList>(_gamesDb, "gameNightLists");
        var suggestions = Collection<PartySuggestion>(_gamesDb, "partySuggestions");
        Delete(suggestions, 0);
        var profiles = Collection<MemberProfile>(_gamesDb, "memberProfiles");
        Connections = Collection<MemberConnections>(_gamesDb, "memberConnections");
        Logins = Collection<MemberLogin>(_gamesDb, "memberLogins");
        Find<MemberProfile, Dictionary<string, PlatformHandle>>(profiles);
        var platforms = Collection<PlatformDocument>(_gamesDb, "platforms");
        Find(platforms, new PlatformDocument("registry", 1, PlatformSeed.Create(), Collected: true));
        var observations = Collection<PlatformObservation>(_gamesDb, "platformObservations");
        observations.Setup(values => values.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<PlatformObservation>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<PlatformObservation>.Acknowledged(1, 1, 0, 0, 0, [], []));
        Collection<PriceWatch>(_gamesDb, "priceWatches");
        Mappings = Collection<UserMapping>(_gamesDb, "UserMappings");
        Jobs = Collection<UpdateJob>(_gamesDb, "updateJobs");
        Schedules = Collection<ScheduledTask>(_gamesDb, "scheduledTasks");
        Delete(Schedules, 0);
        Schedules.Setup(collection => collection.FindOneAndUpdateAsync(
            It.IsAny<FilterDefinition<ScheduledTask>>(), It.IsAny<UpdateDefinition<ScheduledTask>>(),
            It.IsAny<FindOneAndUpdateOptions<ScheduledTask, ScheduledTask>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ScheduledTask)null!);
        Wishlists = Collection<SteamWishlist>(_gamesDb, "steamWishlists");
        Blacklist = Collection<BlacklistedAppId>(_gamesDb, "appBlacklist");
        ManualBlacklist = Collection<ManualGameBlacklist.Entry>(_gamesDb, "manualGameBlacklist");
        Find<ManualGameBlacklist.Entry, string>(ManualBlacklist);
        Find<ManualGameBlacklist.Entry, BsonDocument>(ManualBlacklist);
        Find<GameDetails, BsonDocument>(Games);
        Delete(ManualBlacklist, 0);
        Find<Quote, string?>(Quotes);
        Find<GameDetails, byte[]?>(Games);
        Find<GameDetails, int?>(Games);
        Find<BlacklistedAppId, int>(Blacklist);
        Aggregate<GameDetails, CatalogCard>(Games);
        Aggregate<GameDetails, AggregateCountResult>(Games);
        Aggregate<GameDetails, GameDetails>(Games);
        Aggregate<Quote, Quote>(Quotes);
        Delete(Games, 0);
        Delete(Blacklist, 0);
        Quotes.Setup(collection => collection.UpdateManyAsync(
            It.IsAny<FilterDefinition<Quote>>(), It.IsAny<UpdateDefinition<Quote>>(),
            It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        Quotes.Setup(collection => collection.FindOneAndDeleteAsync(
            It.IsAny<FilterDefinition<Quote>>(), It.IsAny<FindOneAndDeleteOptions<Quote, Quote>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((Quote)null!);
        Delete(Categories, 0);
        Categories.Setup(collection => collection.FindOneAndUpdateAsync(
            It.IsAny<FilterDefinition<QuoteCategory>>(), It.IsAny<UpdateDefinition<QuoteCategory>>(),
            It.IsAny<FindOneAndUpdateOptions<QuoteCategory, QuoteCategory>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QuoteCategory)null!);
        Games.Setup(collection => collection.UpdateOneAsync(
            It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<UpdateDefinition<GameDetails>>(),
            It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, null));
        Mappings.Setup(collection => collection.UpdateOneAsync(
            It.IsAny<FilterDefinition<UserMapping>>(), It.IsAny<UpdateDefinition<UserMapping>>(),
            It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseWebRoot(Path.Combine(AppContext.BaseDirectory, "endpoint-test-web-root"));
        builder.UseSetting("Auth:AdminSubject", AdminSubject);
        builder.UseSetting("Auth:AdminGroup", "nerdhub-admins");
        builder.UseSetting("Auth:DiscordApiToken", BotToken);
        builder.UseSetting("Auth:Authority", _oidc ? "https://fixture.invalid" : "");
        builder.UseSetting("Auth:ClientId", _oidc ? "fixture" : "");
        builder.UseSetting("Auth:ClientSecret", _oidc ? "fixture-secret" : "");
        builder.UseSetting("Auth:DataProtectionPath", "");
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> {
                ["Authentik:Token"] = "", ["Authentik:GroupId"] = "", ["Authentik:SubjectMode"] = "",
                ["Steam:ApiKey"] = "fixture-key", ["Version"] = "endpoint-tests",
                ["ReleaseStatus:DiscordVersionUrl"] = "",
                ["ImageProxy:Url"] = _imgproxy is null ? "" : "/images",
                ["Igdb:ClientId"] = _igdb is null ? "" : "fixture-igdb",
                ["Igdb:ClientSecret"] = _igdb is null ? "" : "fixture-igdb-secret"
            }));
        builder.ConfigureTestServices(services =>
        {
            services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                Access.OidcScheme, options => options.Configuration = new()
                {
                    AuthorizationEndpoint = "https://fixture.invalid/authorize"
                });
            services.RemoveAll<IMongoClient>();
            services.AddSingleton(_mongo.Object);
            // The unit harness supplies Mongo results and inspects queued jobs directly.
            services.RemoveAll<IHostedService>();
            services.AddSingleton(provider =>
            {
                var registry = ActivatorUtilities.CreateInstance<PlatformRegistry>(provider);
                registry.Publish(new PlatformDocument("registry", 1, PlatformSeed.Create(), Collected: true));
                return registry;
            });
            services.AddSingleton<ISteamRateLimiter>(_ => new SteamRateLimiter(delayBetweenRequests: TimeSpan.Zero));
            services.AddHttpClient("steam").ConfigurePrimaryHttpMessageHandler(() => new SteamHandler(this));
            if (_igdb is not null)
                services.AddHttpClient("igdb").ConfigurePrimaryHttpMessageHandler(() => _igdb);
            if (_imgproxy is not null)
                services.AddHttpClient("imgproxy").ConfigurePrimaryHttpMessageHandler(() => _imgproxy);
            services.AddHttpClient("release-registry").ConfigurePrimaryHttpMessageHandler(() => new OfflineRegistry());
        });
    }

    private sealed class OfflineRegistry : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    public async Task<HttpClient> ClientAsync(Actor actor, bool csrf = true, string botToken = BotToken,
        string? group = null, string? issuer = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost")
        });
        if (actor == Actor.Bot)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", botToken);
        }
        else if (actor is Actor.Member or Actor.Admin)
        {
            var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme);
            var subject = actor == Actor.Admin ? AdminSubject : "endpoint-test-member";
            var identity = new ClaimsIdentity([new Claim("sub", subject), new Claim(ClaimTypes.Name, subject)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            if (group is not null)
                identity.AddClaim(new Claim("groups", group));
            if (issuer is not null)
                identity.AddClaim(new Claim("iss", issuer));
            var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) };
            properties.SetString("sessionId", "test-session");
            var data = options.TicketDataFormat.Protect(new AuthenticationTicket(
                new ClaimsPrincipal(identity), properties,
                CookieAuthenticationDefaults.AuthenticationScheme));
            var cookie = $"{options.Cookie.Name}={data}";
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            if (csrf)
            {
                using var session = await client.GetAsync("/api/session");
                session.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
                var token = body.RootElement.GetProperty("csrfToken").GetString();
                Assert.NotNull(token);
                client.DefaultRequestHeaders.Remove("Cookie");
                client.DefaultRequestHeaders.Add("Cookie",
                    $"{cookie}; {session.Headers.GetValues("Set-Cookie").Single().Split(';')[0]}");
                client.DefaultRequestHeaders.Add(Access.CsrfHeader, token);
            }
        }
        return client;
    }

    public void SetPingResult(bool ready)
    {
        _adminDb.Setup(database => database.RunCommandAsync(
            It.IsAny<Command<BsonDocument>>(), It.IsAny<ReadPreference>(), It.IsAny<CancellationToken>()))
            .Returns(() => ready ? Task.FromResult(new BsonDocument("ok", 1)) :
                Task.FromException<BsonDocument>(new MongoException("Test database unavailable")));
    }

    private static Mock<IMongoCollection<T>> Collection<T>(Mock<IMongoDatabase> database, string name)
    {
        var collection = new Mock<IMongoCollection<T>>(MockBehavior.Strict);
        database.Setup(db => db.GetCollection<T>(name, null)).Returns(collection.Object);
        collection.SetupGet(value => value.DocumentSerializer).Returns(() => MongoDB.Bson.Serialization.BsonSerializer.LookupSerializer<T>());
        collection.SetupGet(value => value.Settings).Returns(new MongoCollectionSettings());
        collection.Setup(value => value.CountDocumentsAsync(It.IsAny<FilterDefinition<T>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        collection.Setup(value => value.DistinctAsync(It.IsAny<FieldDefinition<T, string>>(),
            It.IsAny<FilterDefinition<T>>(), It.IsAny<DistinctOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Cursor<string>([]));
        collection.Setup(value => value.InsertOneAsync(It.IsAny<T>(), It.IsAny<InsertOneOptions>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        collection.Setup(value => value.DistinctAsync(It.IsAny<FieldDefinition<T, BsonValue>>(),
            It.IsAny<FilterDefinition<T>>(), It.IsAny<DistinctOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Cursor<BsonValue>([]));
        Find<T, T>(collection);
        return collection;
    }

    public static void Find<T, TResult>(Mock<IMongoCollection<T>> collection, params TResult[] items) =>
        collection.Setup(value => value.FindAsync(It.IsAny<FilterDefinition<T>>(), It.IsAny<FindOptions<T, TResult>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(() => Cursor(items));

    public static void Aggregate<T, TResult>(Mock<IMongoCollection<T>> collection, params TResult[] items) =>
        collection.Setup(value => value.AggregateAsync(It.IsAny<PipelineDefinition<T, TResult>>(),
            It.IsAny<AggregateOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Cursor(items));

    public static void Delete<T>(Mock<IMongoCollection<T>> collection, long count)
    {
        var result = new DeleteResult.Acknowledged(count);
        collection.Setup(value => value.DeleteOneAsync(It.IsAny<FilterDefinition<T>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        collection.Setup(value => value.DeleteManyAsync(It.IsAny<FilterDefinition<T>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
    }

    public static IAsyncCursor<T> Cursor<T>(T[] items)
    {
        var cursor = new Mock<IAsyncCursor<T>>();
        cursor.SetupGet(value => value.Current).Returns(items);
        cursor.SetupSequence(value => value.MoveNextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(items.Length > 0).ReturnsAsync(false);
        return cursor.Object;
    }

    public static RenderArgs<T> RenderArgs<T>(Mock<IMongoCollection<T>> collection) =>
        new(collection.Object.DocumentSerializer, MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry);

    private sealed class SteamHandler(EndpointHost host) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            lock (host.SteamRequests) host.SteamRequests.Add(url.AbsoluteUri);
            return Task.FromResult(host.SteamResponse(url));
        }
    }
}
