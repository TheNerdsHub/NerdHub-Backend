using System.Text.Json;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Services.Interfaces;
using NerdHub.Tests.Endpoints;
using Microsoft.Extensions.DependencyInjection;

namespace NerdHub.Tests;

public class StorePricesTests
{
    private static readonly PlatformMap Platforms = new(PlatformSeed.Create());

    [Fact]
    public async Task KeylessBackfillWritesOnlyExactMatchesAndGuardsExistingIds()
    {
        var request = UpdateJobRequest.Normalize(new UpdateRequest { Kind = "itad-backfill" });
        Assert.Equal(UpdateJobKind.ItadBackfill, UpdateJobRequest.CreateJob(request, "job").Kind);
        using var host = new EndpointHost();
        var gog = new GameDetails { IgdbId = 42, Storefronts = [new("GOG", "123", null, 2)] };
        var ambiguous = new GameDetails { Storefronts = [new("GOG", "1", null, 2), new("GOG", "2", null, 2)] };
        EndpointHost.Find(host.Games, gog, ambiguous, new GameDetails { Appid = 42 }, new GameDetails { Name = "Offline" });
        host.Games.Setup(c => c.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, 1, 0, 0, 1, [], []));
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("itad")).Returns(new HttpClient(new PriceFixture())
            { BaseAddress = new Uri("https://api.isthereanydeal.com/") });
        var config = new ConfigurationBuilder().Build();
        var service = new StorePrices(host.Services.GetRequiredService<IMongoClient>(),
            new IgdbClient(clients.Object, config, TimeProvider.System), config,
            clients.Object, TimeProvider.System, NullLogger<StorePrices>.Instance, host.Services.GetRequiredService<PlatformRegistry>());
        var result = await service.Backfill("job", [42], Mock.Of<IProgressTracker>(), default);
        Assert.Equal(new ItadBackfillResult(4, 1, 2, 1, 0), result);
        var bulk = Assert.Single(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var write = Assert.IsType<UpdateOneModel<GameDetails>>(Assert.Single((IEnumerable<WriteModel<GameDetails>>)bulk.Arguments[0]));
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = write.Filter.Render(args);
        Assert.Equal(gog.Id, filter["_id"].AsObjectId);
        Assert.True(filter["itadId"].IsBsonNull);
        var fields = write.Update.Render(args)["$set"].AsBsonDocument;
        Assert.Single(fields.Elements);
        Assert.True(Guid.TryParse(fields["itadId"].AsString, out _));
    }

    [Fact]
    public async Task MapsExactSteamAndGogIdsToOneUsPriceBatch()
    {
        var config = new ConfigurationBuilder().Build();
        var clients = Mock.Of<IHttpClientFactory>();
        var clock = TimeProvider.System;
        using var host = new EndpointHost();
        var mongo = new Mock<IMongoClient> { DefaultValue = DefaultValue.Mock };
        var service = new StorePrices(mongo.Object, new IgdbClient(clients, config, clock), config,
            clients, clock, NullLogger<StorePrices>.Instance, host.Services.GetRequiredService<PlatformRegistry>());
        using var client = new HttpClient(new PriceFixture()) { BaseAddress = new Uri("https://api.isthereanydeal.com/") };
        var steam = new GameDetails { Appid = 220 };
        var gog = new GameDetails { Storefronts = [new("GOG", "123", null, 2)] };
        var resolved = await StorePrices.Resolve(client, [steam, gog], [new(61, "Steam"), new(35, "GOG")], [], Platforms, default);
        var result = await service.Fetch(client, resolved, Platforms, default);
        Assert.Equal("$9.99", Assert.Single(result[steam]).Price.FinalFormatted);
        Assert.Equal("$9.99", Assert.Single(result[gog]).Price.FinalFormatted);
    }

    private sealed class PriceFixture : HttpMessageHandler
    {
        private readonly Guid _game = Guid.NewGuid();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.False(request.Headers.Contains("ITAD-API-Key"));
                return new HttpResponseMessage { Content = JsonContent.Create(new[] { new { id = 35, title = "GOG" } }) };
            }
            var product = Assert.Single((await request.Content!.ReadFromJsonAsync<string[]>(token))!);
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/games/prices/v3?country=US&vouchers=false")
            {
                Assert.Equal(_game.ToString(), product);
                return new HttpResponseMessage { Content = JsonContent.Create(new[] { new { id = _game, deals = new[] {
                    new { shop = new { name = "GOG" }, price = new { amountInt = 999, currency = "USD" },
                        regular = new { amountInt = 999, currency = "USD" }, cut = 0,
                        platforms = new[] { new { name = "Windows" } }, url = "https://isthereanydeal.com/link/example" }
                } } }) };
            }
            Assert.Equal(product == "app/220" ? "/lookup/id/shop/61/v1" : "/lookup/id/shop/35/v1", path);
            Assert.Contains(product, new[] { "app/220", "123" });
            return new HttpResponseMessage { Content = JsonContent.Create(new Dictionary<string, Guid> { [product] = _game }) };
        }
    }

    [Fact]
    public void LinksSeparateXboxAndWindowsAndExcludeNonUsProducts()
    {
        var match = JsonSerializer.Deserialize<IgdbGame>("""
            {"id": 42, "external_games": [
              {"external_game_source":{"name":"Microsoft"},"uid":"console","platform":{"name":"Xbox One"}},
              {"external_game_source":{"name":"Microsoft"},"uid":"pc","platform":{"name":"PC (Microsoft Windows)"}},
              {"external_game_source":{"name":"GOG"},"uid":"12","countries":[840]},
              {"external_game_source":{"name":"Steam"},"uid":"22","countries":[392]},
              {"external_game_source":{"name":"Twitch"},"uid":"30"}
            ],"websites":[{"url":"https://www.nintendo.com/us/store/products/game/"}]}
            """, JsonSerializerOptions.Web)!;
        Assert.Equal(["GOG", "Microsoft Store", "Xbox", "Nintendo"], match.Listings(Platforms).Select(s => s.Name));
    }

    [Fact]
    public void OnlyCurrentUsPcOffersCompeteWithPriorityBreakingTies()
    {
        var now = DateTimeOffset.UtcNow;
        StorePrices.Deal Deal(string name, int cents, string platform = "Windows", string currency = "USD") =>
            new(new(name), new(cents, currency), new(2000, currency), 50, [new(platform)], null, "https://example.com/shop");
        var offers = StorePrices.Parse([
            Deal("Xbox", 0, "Xbox Series X"), Deal("PlayStation", 0), Deal("GOG", 0, currency: "CAD"),
            Deal("Steam", 0) with { Expiry = now }, Deal("Green Man Gaming", 500), Deal("Humble Store", 500),
            Deal("GOG", 1000), Deal("Epic Game Store", 1000), Deal("Steam", 1000)
        ], now, Platforms);
        Assert.Equal(["Humble Bundle", "Green Man Gaming", "Steam", "Epic Games Store", "GOG"],
            offers.Select(o => o.Store.Name));
        Assert.Equal("$5.00", offers[0].Price.FinalFormatted);
        MongoMapping.Register();
        var document = new UsPrices(now.UtcDateTime, false, offers).ToBsonDocument();
        Assert.Equal(500, document["offers"][0]["price"]["final"].ToInt32());
        Assert.Equal(offers[0].Store, BsonSerializer.Deserialize<UsPrices>(document).Offers[0].Store);
    }

    [Fact]
    public void VerifiedListingsKeepTheProductIdentityWhileLabelsAndPriorityChange()
    {
        var pc = Storefront.Create(Platforms, "Xbox", "PC (Windows)", "pc-sku", "https://www.xbox.com/games/test");
        var console = Storefront.Create(Platforms, "Microsoft", "Xbox One", "console-sku", null);
        Assert.Equal("microsoft", pc?.StoreId);
        Assert.Equal("xbox", console?.StoreId);
        Assert.Null(Storefront.Create(Platforms, "Xbox", "PC (Windows)", null, null));
        Assert.Null(Storefront.Create(Platforms, "GOG", null, null, "http://www.gog.com/test"));
        Assert.Null(Storefront.Create(Platforms, null, null, null, "https://gog.com.example.test/test"));
        var other = new PlatformMap(Platforms.Entries.Select(entry => entry.Id == "microsoft"
            ? entry with { Group = "Web", Order = 42, StoreLabel = "PC Store" } : entry).ToArray());
        Assert.Equal(("PC Store", "Web", 42, "pc-sku"),
            (pc!.Resolved(other).Name, pc.Resolved(other).Group, pc.Resolved(other).Priority, pc.Resolved(other).ProductId));
        Assert.Equal("Xbox", console!.Resolved(other, "PC (Windows)").Name);
        var generic = new Storefront("Xbox", null, "https://www.xbox.com/games/test", 101);
        Assert.Equal("PC Store", generic.Resolved(other, "PC (Windows)").Name);
    }

    [Fact]
    public void ChangedPricePlatformMappingsApplyToNewOffersOnly()
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new StorePrices.Deal(new("GOG"), new(100, "USD"), new(200, "USD"), 50,
            [new("Custom Desktop")], null, "https://example.com/shop");
        Assert.Empty(StorePrices.Parse([offer], now, Platforms));
        var other = new PlatformMap(Platforms.Entries.Select(entry => entry.Id == "windows"
            ? entry with { PricePlatforms = ["Custom Desktop"] } : entry).ToArray());
        Assert.Equal("gog", Assert.Single(StorePrices.Parse([offer], now, other)).Store.StoreId);
    }
}
