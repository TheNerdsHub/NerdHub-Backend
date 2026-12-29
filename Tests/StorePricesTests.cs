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
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());

    [Fact]
    public void StandaloneSteamAndUnlinkedGamesHaveDistinctDestinations()
    {
        var now = DateTime.UtcNow;
        var game = new GameDetails { Appid = 550, PriceObservation = new(PriceObservation.Free, "us", now) };
        var row = Assert.Single(GameOffers.Describe(game, Region, now, Platforms).Listings!);
        Assert.Equal(("Steam", "First-Party PC", "https://store.steampowered.com/app/550", "free"),
            (row.Store.Name, row.Store.Group, row.Store.Url, row.Offer!.Status));
        Assert.Same(game.BestOffer, row.Offer);
        game.PriceObservation = new(PriceObservation.Failed, "us", now);
        var failed = Assert.Single(GameOffers.Describe(game, Region, now, Platforms).Listings!).Offer!;
        Assert.Equal(PriceObservation.Failed, failed.Status);
        Assert.Null(failed.Price);
        Assert.Null(game.BestOffer);
        Assert.Empty(GameOffers.Describe(new() { LibrarySource = "Steam", IsFree = true }, Region, now, Platforms).Listings!);
    }

    [Theory]
    [InlineData("free", "ca", null)]
    [InlineData("free", null, null)]
    [InlineData("priced", "us", -1)]
    [InlineData("priced", "us", null)]
    [InlineData("priced", "ca", 75)]
    public void InvalidOrForeignSteamPricesCannotDisplaceARegionalOffer(string status, string? country, int? amount)
    {
        var now = DateTime.UtcNow;
        var game = new GameDetails
        {
            Appid = 42, IsFree = true, PriceObservation = new(status, country, now),
            PriceOverview = amount is int final ? new() { Currency = "USD", Final = final } : null,
            UsPrices = new(now, false, [new(new("GOG", null, "https://www.gog.com/game/test", 0),
                new() { Currency = "USD", Final = 200 }, null)])
        };
        GameOffers.Describe(game, Region, now, Platforms);
        Assert.Equal(PriceObservation.Unavailable, game.SteamOffer!.Status);
        Assert.Null(game.SteamOffer.Price);
        Assert.Equal("GOG", game.BestOffer!.Store);
        var wishlist = WishlistDeals.Offers(game, Region, now, Platforms);
        Assert.Equal(game.BestOffer, wishlist[0].Offer);
        Assert.Equal(game.SteamOffer, wishlist[1].Offer);
        Assert.False(wishlist[1].Fresh);
    }

    [Theory]
    [InlineData(42, "priced", "https://store.steampowered.com/app/42")]
    [InlineData(42, "unavailable", "https://store.steampowered.com/app/42")]
    [InlineData(null, "unavailable", "https://store.steampowered.com/app/999")]
    public void AThirdPartySteamQuoteUsesOnlyTheSelectedEditionsAppId(int? appId, string status, string expected)
    {
        var now = DateTime.UtcNow;
        var quote = new StoreOffer(new("Steam", null, "https://isthereanydeal.com/link/test", 0),
            new() { Currency = "USD", Final = 300, DiscountPercent = 50 }, now.AddHours(1));
        var selected = new GameDetails
        {
            Appid = appId, PriceObservation = new(status, "us", now),
            PriceOverview = new() { Currency = "USD", Final = 600 },
            ManualFields = ["storefronts"],
            Storefronts = [new("Steam", null, "https://store.steampowered.com/app/999", 0)],
            UsPrices = new(now, false, [quote])
        };
        var wishlist = Assert.Single(WishlistDeals.Offers(selected, Region, now, Platforms));
        var root = new GameDetails { Appid = 123, MatchedEdition = selected };
        var row = Assert.Single(GameOffers.Describe(root, Region, now, Platforms).Listings!);
        Assert.Equal(expected, row.Store.Url);
        Assert.Equal(expected, row.Offer!.Url);
        Assert.Same(quote.Price, row.Offer.Price);
        Assert.Equal(quote.Expiry, row.Offer.Expiry);
        Assert.Equal(row.Offer, root.BestOffer);
        Assert.Equal(row.Offer, wishlist.Offer);
        Assert.True(wishlist.Compatible && wishlist.Fresh);
        Assert.Equal(quote.Store.Url, selected.UsPrices.Offers[0].Store.Url);
        Assert.Equal(appId == null ? null : expected, root.SteamOffer?.Url);
    }

    [Fact]
    public void DuplicateStoresShowTheSameLastKnownPriceAcrossDetailsAndWishlists()
    {
        var now = DateTime.UtcNow;
        var game = new GameDetails
        {
            Appid = 42, PriceObservation = new(PriceObservation.Stale, "us", now, now.AddDays(-1)),
            PriceOverview = new() { Currency = "USD", Final = 300 },
            UsPrices = new(now, false, [new(new("Steam", null, "https://store.steampowered.com/app/42", 0),
                new() { Currency = "USD", Final = 100 }, now)])
        };
        var row = Assert.Single(GameOffers.Describe(game, Region, now, Platforms).Listings!);
        Assert.Null(game.BestOffer);
        Assert.Equal(PriceObservation.Stale, row.Offer!.Status);
        Assert.Equal(row.Offer, Assert.Single(WishlistDeals.Offers(game, Region, now, Platforms)).Offer);
    }

    [Fact]
    public void VerifiedConsoleLinksKeepTheirGroupAndInvalidOrDuplicateLinksDoNotCreatePhantomRows()
    {
        var game = new GameDetails { IgdbId = 42, PlatformName = "Xbox One", Storefronts = [
            new("Xbox", "console", "https://xbox.com/product/console", 99),
            new("Xbox Store", null, "https://xbox.com/duplicate", 1),
            new("GOG", "no-link", null, 2),
            new("Nintendo", null, "javascript:alert(0)", 3),
            new("PlayStation", null, "https://user@store.playstation.com/game", 4)
        ] };
        var row = Assert.Single(GameOffers.Describe(game, Region, DateTime.UtcNow, Platforms).Listings!);
        Assert.Equal(("Xbox", "First-Party Console", "https://xbox.com/product/console"),
            (row.Store.Name, row.Store.Group, row.Store.Url));
        Assert.Null(row.Offer);
        Assert.Null(game.BestOffer);
    }

    [Fact]
    public void MinecraftWindowsResolvesItsXboxWebsiteToTheSameProductWithoutAddingAConsoleEdition()
    {
        const string product = "9PJ8266BHFWN";
        const string pc = "https://www.microsoft.com/en-us/p/-1-/" + product;
        const string website = "https://www.xbox.com/en-US/games/store/minecraft-java-edition/" + product;
        var game = new GameDetails
        {
            Name = "Minecraft", IgdbId = 121, PlatformName = "PC (Windows)", LibrarySource = "Xbox",
            Storefronts = [new("Xbox", null, website, 101), new("Microsoft Store", product, pc, 3)]
        };
        var resolved = Assert.Single(Storefront.ForEdition(game, Platforms)!);
        Assert.Equal(("microsoft", "First-Party PC", product, pc),
            (resolved.StoreId, resolved.Group, resolved.ProductId, resolved.Url));
        Assert.Equal(2, game.Storefronts.Length);
        Assert.Equal("Xbox", game.LibrarySource);
        Assert.Equal(resolved, Assert.Single(GameOffers.Describe(game, Region, DateTime.UtcNow, Platforms).Listings!).Store);

        // Missing or unusable product URLs must not suppress the working website.
        foreach (var url in new[] { null, "http://www.microsoft.com/store/" + product })
        {
            game.Storefronts = [new("Microsoft Store", product, url, 3), new("Xbox", null, website, 101)];
            var fallback = Assert.Single(GameOffers.Describe(game, Region, DateTime.UtcNow, Platforms).Listings!);
            Assert.Equal(("microsoft", website), (fallback.Store.StoreId, fallback.Store.Url));
        }
    }

    [Fact]
    public void ExplicitSellersStayDistinctWhenTheEditionAndProviderWouldResolveDifferently()
    {
        var now = DateTime.UtcNow;
        var map = new PlatformMap(Platforms.Entries.Select(entry => entry.Id == "xbox"
            ? entry with { StoreLabel = "Console Shop", Order = 110 } : entry).ToArray());
        var game = new GameDetails
        {
            PlatformName = "PC", ManualFields = ["storefronts"],
            Storefronts = [
                Storefront.Create(Platforms, "Xbox", null, null, "https://xbox.com/console")!,
                Storefront.Create(Platforms, "Microsoft", null, null, "https://microsoft.com/pc")!
            ]
        };
        var rows = GameOffers.Describe(game, Region, now, map).Listings!;
        Assert.Equal(["microsoft", "xbox"], rows.Select(row => row.Store.StoreId));
        Assert.Equal("Console Shop", rows[1].Store.Name);
        Assert.Equal("https://xbox.com/console", rows[1].Store.Url);
        game.PlatformName = "Xbox One";
        Assert.Equal(["microsoft", "xbox"],
            GameOffers.Describe(game, Region, now, map).Listings!.Select(row => row.Store.StoreId));
    }

    [Theory]
    [InlineData(true, false, "priced")]
    [InlineData(false, true, "stale")]
    [InlineData(false, false, "expired")]
    public void ManualOrVerifiedProductLinksSurviveAnOldDealDestination(bool manual, bool stale, string status)
    {
        var now = DateTime.UtcNow;
        var game = new GameDetails
        {
            ManualFields = manual ? ["storefronts"] : [],
            Storefronts = [new("GOG", "123", "https://gog.com/product", 2)],
            UsPrices = new(now, stale, [new(new("GOG", null, "https://gog.com/old", 2),
                new() { Currency = "USD", Final = 99 }, status == "expired" ? now : null)])
        };
        var row = Assert.Single(GameOffers.Describe(game, Region, now, Platforms).Listings!);
        Assert.Equal("https://gog.com/product", row.Store.Url);
        Assert.Equal("123", row.Store.ProductId);
        Assert.Equal(status, row.Offer!.Status);
        Assert.Equal(status == "priced", game.BestOffer != null);
    }

    [Fact]
    public void SelectedEditionSuppliesAllListingsAndOnlyItsActivePricesCompete()
    {
        var now = DateTime.UtcNow;
        var selected = new GameDetails
        {
            Appid = 201, PriceObservation = new(PriceObservation.Priced, "us", now),
            PriceOverview = new() { Currency = "USD", Final = 1299 },
            Storefronts = [new("GOG.com", "201", "https://www.gog.com/game/alpine", 1)],
            UsPrices = new(now.AddDays(-7), false, [
                new(new("Humble Store", null, "https://humblebundle.com/game/alpine", 0),
                    new() { Currency = "USD", Final = 1 }, now),
                new(new("GOG", null, "https://isthereanydeal.com/link/alpine", 3),
                    new() { Currency = "USD", Final = 999 }, null)
            ])
        };
        var root = new GameDetails { Appid = 200, MatchedEdition = selected, IsFree = true,
            Storefronts = [new("Xbox", null, "https://www.xbox.com/game/alpha", 1)] };
        var result = new GameDetailResponse(GameOffers.Describe(root, Region, now, Platforms));
        Assert.Equal(["Steam", "GOG", "Humble Bundle"], result.Listings!.Select(row => row.Store.Name));
        Assert.Equal("https://store.steampowered.com/app/201", result.Listings![0].Store.Url);
        Assert.Equal("https://isthereanydeal.com/link/alpine", result.Listings[1].Store.Url);
        Assert.Same(result.Listings[1].Offer, result.BestOffer);
        Assert.Equal("expired", result.Listings[2].Offer!.Status);
        selected.UsPrices = selected.UsPrices with { Stale = true };
        GameOffers.Describe(root, Region, now, Platforms);
        Assert.Equal("stale", result.Listings![1].Offer!.Status);
        Assert.Equal("Steam", result.BestOffer!.Store);
        selected.PriceObservation = new(PriceObservation.Priced, "ca", now);
        GameOffers.Describe(root, Region, now, Platforms);
        Assert.Null(result.BestOffer);
        Assert.Equal("unavailable", result.Listings![0].Offer!.Status);
    }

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
