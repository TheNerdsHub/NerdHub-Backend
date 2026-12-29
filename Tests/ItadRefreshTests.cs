using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Services.Interfaces;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class ItadRefreshTests
{
    private const string Existing = "00000000-0000-4000-8000-000000000001";
    private const string Other = "00000000-0000-4000-8000-000000000002";
    private static readonly PlatformMap Map = new(PlatformSeed.Create());

    private static Storefront Product(string id) => Storefront.Create(Map, "GOG", null, id, null)!;

    private static GameDetails Priced(string id = Existing) => new()
    {
        ItadId = id, IgdbId = 42, Storefronts = [Product("123")], StorefrontsCheckedAt = DateTime.UnixEpoch,
        UsPrices = new(DateTime.UnixEpoch, false, [])
    };

    [Fact]
    public void OnlyAnUnambiguousReplacementAtTheSamePriceStoreInvalidatesAMatch()
    {
        var game = Priced();
        var next = Product("456");
        Assert.True(PriceProductState.Compare(game, [next], Map).Replaced);
        Assert.False(PriceProductState.Compare(game, [], Map).Replaced);
        Assert.False(PriceProductState.Compare(game, [next with { ProductId = null }], Map).Replaced);
        Assert.False(PriceProductState.Compare(game, [Product("123") with { Url = "https://gog.com/game/changed" },
            Storefront.Create(Map, "Steam", null, "550", null)!], Map).Replaced);
        game.Appid = 550;
        Assert.False(PriceProductState.Compare(game, [next], Map).Replaced);
        game.Appid = null;
        game.Storefronts = [new("GOG", "123", null, 2)];
        Assert.False(PriceProductState.Compare(game, [next], Map).Replaced);
        game.Storefronts = [Product("123"), Product("789")];
        Assert.False(PriceProductState.Compare(game, [next], Map).Replaced);
        game.ManualFields = ["storefronts"];
        game.Storefronts = [Product("123")];
        Assert.False(PriceProductState.Compare(game, [next], Map).Replaced);
    }

    [Fact]
    public void ATemporaryStoreGapCannotHideASubsequentProductChange()
    {
        var game = Priced();
        var missing = PriceProductState.Compare(game, [], Map);
        Assert.False(missing.Replaced);
        Assert.Equal("123", missing.Products["gog"]);
        game.ItadProducts = missing.Products;
        game.Storefronts = [];
        Assert.False(PriceProductState.Compare(game, [Product("123")], Map).Replaced);
        Assert.True(PriceProductState.Compare(game, [Product("456")], Map).Replaced);
        var fields = new BsonDocument();
        missing.Apply(fields);
        Assert.Equal("123", fields["itadProducts"]["$literal"]["gog"].AsString);
        PriceProductState.Reset.Apply(fields);
        foreach (var key in new[] { "itadId", "itadProducts", "usPrices" }) Assert.Equal("$$REMOVE", fields[key].AsString);
    }

    [Fact]
    public async Task BackfillRemembersWhichVerifiedProductItMatchedWithoutPublishingExtraListings()
    {
        using var provider = new Provider("[]", Other);
        using var host = new EndpointHost(igdb: provider);
        var game = new GameDetails { IgdbId = 42, Storefronts = [Product("123")] };
        Prepare(host, [game]);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("itad")).Returns(new HttpClient(provider, disposeHandler: false)
            { BaseAddress = new Uri("https://api.isthereanydeal.com/") });
        var service = new StorePrices(host.Services.GetRequiredService<IMongoClient>(),
            host.Services.GetRequiredService<IgdbClient>(), new ConfigurationBuilder().Build(), clients.Object, TimeProvider.System,
            NullLogger<StorePrices>.Instance, host.Services.GetRequiredService<PlatformRegistry>());
        await service.Backfill("job", [], Mock.Of<IProgressTracker>(), default);
        var set = Writes(host)[game.Id].Update["$set"].AsBsonDocument;
        Assert.Equal(Other, set["itadId"].AsString);
        Assert.Equal("456", set["itadProducts"]["gog"].AsString);
        Assert.False(set.Contains("storefronts"));
    }

    [Fact]
    public async Task NativeSteamIdentityTakesPriorityOverConflictingProviderProducts()
    {
        using var provider = new Provider("[]", Existing);
        using var client = new HttpClient(provider) { BaseAddress = new Uri("https://api.isthereanydeal.com/") };
        var game = new GameDetails
        {
            Appid = 550, IgdbId = 42,
            Storefronts = [Product("456"), Storefront.Create(Map, "Steam", null, "999", null)!]
        };
        var matches = await StorePrices.Resolve(client, [game], [new(35, "GOG"), new(61, "Steam")], [], Map, default);
        Assert.Equal("app/550", Assert.Single(provider.Lookup!));
        Assert.Equal(Guid.Parse(Existing), matches[game]);
    }

    [Fact]
    public async Task OmittedGamesKeepStaleOffersWhileExplicitEmptyDealsClearThem()
    {
        using var host = new EndpointHost();
        var omitted = Priced();
        var empty = Priced(Other);
        using var provider = new Provider($$"""[{"id":"{{Other}}","deals":[]}]""");
        var result = await Refresh(host, provider, omitted, empty);
        Assert.Equal(0, result.StoreBatchFailures);
        Assert.Empty(result.FailedGameIds);
        var writes = Writes(host);
        var stale = writes[omitted.Id].Update["$set"].AsBsonDocument;
        Assert.True(stale["usPrices.stale"].AsBoolean);
        Assert.False(stale.Contains("usPrices"));
        var fresh = writes[empty.Id].Update["$set"]["usPrices"];
        Assert.False(fresh["stale"].AsBoolean);
        Assert.Empty(fresh["offers"].AsBsonArray);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"id":"00000000-0000-4000-8000-000000000002","deals":[]}]""")]
    [InlineData("""[{"id":"ID","deals":[]},{"id":"ID","deals":[]}]""")]
    [InlineData("""[{"id":"ID","deals":null}]""")]
    [InlineData("""[{"id":"ID","deals":[null]}]""")]
    [InlineData("""[{"id":"ID","deals":[{"shop":{"name":"GOG"},"price":{"amountInt":50,"currency":"USD"},"regular":{"amountInt":100,"currency":"USD"},"platforms":[null]}]}]""")]
    public async Task InvalidQuotesAreRetryableAndDoNotPublishOldPricesAsCurrent(string body)
    {
        using var host = new EndpointHost();
        using var provider = new Provider(body.Replace("ID", Existing));
        var game = Priced();
        var result = await Refresh(host, provider, game);
        Assert.Equal(1, result.StoreBatchFailures);
        Assert.Equal(game.Id.ToString(), Assert.Single(result.FailedGameIds));
        var set = Writes(host)[game.Id].Update["$set"].AsBsonDocument;
        Assert.True(set["usPrices.stale"].AsBoolean);
        Assert.False(set.Contains("usPrices"));
        Assert.False(set.Contains("itadId"));
    }

    [Fact]
    public async Task AvailabilityDropsObsoletePricesButKeepsManualLinksAndGuardsNewerWrites()
    {
        using var provider = new Provider("[]");
        using var host = new EndpointHost(igdb: provider);
        var game = Priced();
        game.ManualFields = ["storefronts"];
        game.ProviderDefaults = new BsonDocument("storefronts", new BsonArray { Product("123").ToBsonDocument() });
        game.Storefronts = [new("GOG", null, "https://gog.com/game/manual", 2)];
        var native = Priced();
        native.Appid = 550;
        Prepare(host, [game, native]);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorePrices>();
        await service.RefreshAvailability(new() { Kind = UpdateJobKind.Availability }, [],
            Mock.Of<IProgressTracker>(), default);
        Assert.Null(provider.Lookup);
        Assert.Null(provider.Prices);
        var writes = Writes(host);
        var (filter, update) = writes[game.Id];
        Assert.Equal(Existing, filter["itadId"].AsString);
        Assert.Equal(DateTime.UnixEpoch, filter["usPrices.checkedAt"].ToUniversalTime());
        Assert.Equal(DateTime.UnixEpoch, filter["storefrontsCheckedAt"].ToUniversalTime());
        Assert.True(update["$unset"].AsBsonDocument.Contains("itadId"));
        Assert.True(update["$unset"].AsBsonDocument.Contains("itadProducts"));
        Assert.True(update["$unset"].AsBsonDocument.Contains("usPrices"));
        Assert.True(update["$set"].AsBsonDocument.Contains("providerDefaults.storefronts"));
        Assert.False(update["$set"].AsBsonDocument.Contains("storefronts"));
        var nativeUnset = writes[native.Id].Update.GetValue("$unset", new BsonDocument()).AsBsonDocument;
        Assert.False(nativeUnset.Contains("itadId"));
        Assert.False(nativeUnset.Contains("usPrices"));
    }

    [Theory]
    [InlineData(Other)]
    [InlineData(null)]
    [InlineData(Existing)]
    public async Task PriceRefreshRechecksTheReplacementBeforeQuoting(string? resolved)
    {
        using var provider = new Provider("[]", resolved);
        using var host = new EndpointHost(igdb: provider);
        var game = Priced();
        var result = await Refresh(host, provider, game);
        Assert.Empty(result.FailedGameIds);
        Assert.Equal("456", Assert.Single(provider.Lookup!));
        var (filter, update) = Writes(host)[game.Id];
        Assert.Equal(Existing, filter["itadId"].AsString);
        Assert.Equal(DateTime.UnixEpoch, filter["usPrices.checkedAt"].ToUniversalTime());
        Assert.Equal(DateTime.UnixEpoch, filter["storefrontsCheckedAt"].ToUniversalTime());
        if (resolved == null)
        {
            Assert.Null(provider.Prices);
            Assert.True(update["$unset"].AsBsonDocument.Contains("itadId"));
        }
        else
        {
            Assert.Equal(resolved, Assert.Single(provider.Prices!));
            Assert.Equal("456", update["$set"]["itadProducts"]["gog"].AsString);
            if (resolved != Existing) Assert.Equal(resolved, update["$set"]["itadId"].AsString);
        }
        if (resolved == Existing) Assert.True(update["$set"]["usPrices.stale"].AsBoolean);
        else Assert.True(update["$unset"].AsBsonDocument.Contains("usPrices"));
    }

    private static async Task<UpdateGamePricesResult> Refresh(EndpointHost host, Provider provider, params GameDetails[] games)
    {
        Prepare(host, games);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("itad")).Returns(new HttpClient(provider, disposeHandler: false)
            { BaseAddress = new Uri("https://api.isthereanydeal.com/") });
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Itad:ApiKey"] = "fixture" }).Build();
        var service = new StorePrices(host.Services.GetRequiredService<IMongoClient>(),
            host.Services.GetRequiredService<IgdbClient>(), config, clients.Object, TimeProvider.System,
            NullLogger<StorePrices>.Instance, host.Services.GetRequiredService<PlatformRegistry>());
        var result = new UpdateGamePricesResult();
        await service.Refresh(new() { Kind = UpdateJobKind.Prices }, result, [], Mock.Of<IProgressTracker>(), default);
        return result;
    }

    private static void Prepare(EndpointHost host, GameDetails[] games)
    {
        EndpointHost.Find(host.Games, games);
        host.Games.Setup(c => c.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(
                new BulkWriteResult<GameDetails>.Acknowledged(games.Length, games.Length, 0, 0, games.Length, [], []));
    }

    private static Dictionary<ObjectId, (BsonDocument Filter, BsonDocument Update)> Writes(EndpointHost host)
    {
        var bulk = Assert.Single(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        return ((IEnumerable<WriteModel<GameDetails>>)bulk.Arguments[0]).Cast<UpdateOneModel<GameDetails>>()
            .Select(write => (Filter: write.Filter.Render(args), Update: write.Update.Render(args).AsBsonDocument))
            .ToDictionary(write => write.Filter["_id"].AsObjectId);
    }

    private sealed class Provider(string body, string? resolved = null) : HttpMessageHandler
    {
        public string[]? Lookup { get; private set; }
        public string[]? Prices { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/oauth2/token":
                    return new() { Content = JsonContent.Create(new { access_token = "fixture", expires_in = 300 }) };
                case "/v4/games":
                    return new() { Content = new StringContent("""
                        [{"id":42,"external_games":[{"game":42,"external_game_source":{"name":"GOG"},"uid":"456"}]}]
                        """) };
                case "/service/shops/v1":
                    return new() { Content = JsonContent.Create(new[] { new { id = 35, title = "GOG" } }) };
                case "/lookup/id/shop/35/v1":
                case "/lookup/id/shop/61/v1":
                    Lookup = await request.Content!.ReadFromJsonAsync<string[]>(token);
                    return new() { Content = JsonContent.Create(new Dictionary<string, string?> { [Assert.Single(Lookup!)] = resolved }) };
                case "/games/prices/v3":
                    Prices = await request.Content!.ReadFromJsonAsync<string[]>(token);
                    return new() { Content = new StringContent(body) };
                default:
                    throw new InvalidOperationException("Unexpected provider request.");
            }
        }
    }
}
