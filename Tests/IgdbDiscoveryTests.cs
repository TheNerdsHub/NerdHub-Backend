using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Services.Interfaces;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public sealed class IgdbDiscoveryTests
{
    private static readonly PlatformMap Map = new(PlatformSeed.Create());
    private static readonly IgdbGame Game = new(121, "Example", null, null, null, null, null, null, null, null);

    private static IgdbListing Product(string source, string? id, string? url = null, string? platform = null) =>
        new(new(1, source), id, url, platform == null ? null : new(2, platform), null);

    [Fact]
    public async Task RefreshRequestsTheSameProductAndPlatformFieldsAsMatchingWithoutArtwork()
    {
        using var handler = new IgdbFixture();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(item => item.CreateClient("igdb")).Returns(() => new HttpClient(handler, false));
        var client = new IgdbClient(factory.Object, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Igdb:ClientId"] = "id", ["Igdb:ClientSecret"] = "secret" }).Build(),
            TimeProvider.System);
        Assert.Empty(await client.Stores([], default));
        Assert.Null(handler.Query);
        var result = Assert.Single(await client.Stores([121, 121, -1], default));
        Assert.Contains("where id = (121);", handler.Query);
        foreach (var field in new[] { "platforms.name", "external_games.game", "external_games.uid",
            "external_games.external_game_source.name", "external_games.platform.name", "external_games.countries",
            "external_games.url", "websites.url" })
            Assert.Contains(field, handler.Query);
        Assert.DoesNotContain("artworks", handler.Query);
        Assert.Equal(["PC (Microsoft Windows)", "Android"], result.PlatformNames());
        Assert.Equal(["microsoft", "playstation", "nintendo", "googleplay", "appstore"],
            result.Listings(Map).Select(link => link.StoreId));
    }

    [Fact]
    public async Task APriceRefreshOnlyWritesDueEditionsAndKeepsTheManualLayerIntact()
    {
        using var handler = new IgdbFixture();
        using var host = new EndpointHost(igdb: handler);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorePrices>();
        var current = new GameDetails { IgdbId = 121, StorefrontsCheckedAt = DateTime.UtcNow };
        var due = new GameDetails
        {
            IgdbId = 121, StorefrontsCheckedAt = DateTime.UnixEpoch,
            ManualFields = ["storefronts"], ExcludedStoreIds = ["microsoft"],
            Storefronts = [new("Nintendo", null, "https://www.nintendo.com/games/chosen", 1)],
            ItadId = Guid.NewGuid().ToString()
        };
        EndpointHost.Find(host.Games, current, due);
        host.Games.Setup(c => c.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, 1, 0, 0, 1, [], []));
        var prices = new UpdateGamePricesResult();
        await service.Refresh(new() { Kind = UpdateJobKind.Prices }, prices, [], Mock.Of<IProgressTracker>(), default);
        Assert.Equal(1, prices.StoreConfirmedWrites);
        Assert.Equal(0, prices.StoreBatchFailures);
        var bulk = Assert.Single(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var write = Assert.IsType<UpdateOneModel<GameDetails>>(Assert.Single((IEnumerable<WriteModel<GameDetails>>)bulk.Arguments[0]));
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = write.Filter.Render(args);
        Assert.Equal(due.Id, filter["_id"].AsObjectId);
        Assert.Equal(DateTime.UnixEpoch, filter["storefrontsCheckedAt"].ToUniversalTime());
        Assert.Equal("storefronts", filter["manualFields"].AsString);
        var fields = write.Update.Render(args)["$set"].AsBsonDocument;
        Assert.Equal(5, fields["providerDefaults.storefronts"].AsBsonArray.Count);
        Assert.False(fields.Contains("storefronts"));
        Assert.False(fields.Contains("excludedStoreIds"));
        Assert.Equal("Android", fields["igdbPlatforms"][1].AsString);
    }

    private sealed class IgdbFixture : HttpMessageHandler
    {
        public string? Query { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"fixture","expires_in":300}""") };
            Query = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                [{"id":121, "platforms":[{"name":" PC (Microsoft Windows) "}, {"name":"Android"}, {"name":"android"},
                        {"name":" "}, {}, {"name":"Bad\nvalue"}],
                  "external_games":[
                    {"game":121,"external_game_source":{"name":"Xbox"},"platform":{"name":"PC"},"uid":"9PJ8266BHFWN"},
                    {"game":121,"external_game_source":{"name":"playstation_store_us"},"uid":"UP4433-PPSA17221_00-MINECRAFTPS50000"},
                    {"game":121,"external_game_source":{"name":"android"},"uid":"com.mojang.minecraftpe","countries":[840]},
                    {"game":121,"external_game_source":{"name":"apple"},"uid":"479516143"},
                    {"game":121,"external_game_source":{"name":"Epic"},"uid":"foreign","countries":[392]},
                    {"game":122,"external_game_source":{"name":"Steam"},"uid":"444"}],
                  "websites":[{"url":"https://www.nintendo.com/us/store/products/example-switch/"}]}]
                """) };
        }
    }

    [Theory]
    [InlineData("Steam", "220", "https://store.steampowered.com/app/220")]
    [InlineData("Microsoft", "9PJ8266BHFWN", "https://apps.microsoft.com/detail/9PJ8266BHFWN")]
    [InlineData("Xbox", "9MVXMVT8ZKWC", "https://www.xbox.com/en-US/games/store/-/9MVXMVT8ZKWC")]
    [InlineData("PlayStation", "UP4433-PPSA17221_00-MINECRAFTPS50000",
        "https://store.playstation.com/en-us/product/UP4433-PPSA17221_00-MINECRAFTPS50000")]
    [InlineData("Apple", "479516143", "https://apps.apple.com/app/id479516143")]
    [InlineData("Android", "com.example.game_2", "https://play.google.com/store/apps/details?id=com.example.game_2")]
    [InlineData("Oculus", "2448060205267927", "https://www.meta.com/experiences/2448060205267927/")]
    [InlineData("Android", "com.example.game&other=2", null)]
    [InlineData("Apple", "not-a-number", null)]
    [InlineData("PlayStation", "EP1234-CUSA12345_00-OTHERREGION00000", null)]
    [InlineData("Steam", "220/other", null)]
    [InlineData("Steam", "4294967296", null)]
    [InlineData("Steam", "0", null)]
    [InlineData("GOG", "123", null)]
    [InlineData("Nintendo", "example", null)]
    public void OnlyValidatedIdsBecomeDirectDestinations(string source, string id, string? expected)
    {
        var match = Game with { ExternalGames = [Product(source, id)] };
        var row = Assert.Single(match.Listings(Map));
        Assert.Equal(id, row.ProductId);
        Assert.Equal(expected, row.Url);
    }

    [Fact]
    public void ProductDuplicatesAreCollapsedAndWebsitesCanSupplyAMissingDestination()
    {
        const string url = "https://www.gog.com/game/example";
        var match = Game with
        {
            ExternalGames = [Product("Steam", "220"), Product("Steam", "220"), Product("GOG", "123")],
            Websites = [new("https://store.steampowered.com/app/220/Some_Title/?utm=one"), new(url), new(url),
                new("https://www.gog.com/en/game/example?utm_campaign=store")]
        };
        var result = match.Discover(Map);
        Assert.Empty(result.Ambiguous);
        Assert.Equal(["220", "123", null], result.Listings.Select(row => row.ProductId));
        Assert.Equal(url, result.Listings.Last().Url);
        Assert.Single(result.Listings, row => row.StoreId == "steam");
    }

    [Fact]
    public void MultipleProductsOrDifferentDestinationIdsRequireManualReview()
    {
        var match = Game with
        {
            ExternalGames = [Product("Steam", "220"), Product("Steam", "221"), Product("Apple", "456")],
            Websites = [new("https://www.gog.com/game/one"), new("https://www.gog.com/game/two")]
        };
        var result = match.Discover(Map);
        Assert.Equal("appstore", Assert.Single(result.Listings).StoreId);
        Assert.Equal(["steam", "steam", "gog", "gog"], result.Ambiguous.Select(row => row.StoreId));
        Assert.All(result.Ambiguous, row => Assert.NotNull(row.Url));
    }

    [Fact]
    public void RepeatedWebsiteCannotReintroduceRejectedProductOrUnrelatedEdition()
    {
        var match = Game with
        {
            ExternalGames = [Product("Steam", "220") with { Countries = [392] },
                Product("Apple", "123456") with { Game = 122 }],
            Websites = [new("https://store.steampowered.com/app/220/Some_Title"),
                new("https://apps.apple.com/us/app/example/id123456")]
        };
        Assert.Empty(match.Listings(Map));
    }

    [Fact]
    public void UnscopedXboxAndMicrosoftWebsitesCannotReintroduceForeignWindowsSku()
    {
        const string url = "https://www.xbox.com/en-US/games/store/-/9PJ8266BHFWN";
        var match = Game with
        {
            ExternalGames = [Product("Xbox", "9PJ8266BHFWN", url, "PC") with { Countries = [392] }],
            Websites = [new(url), new("https://apps.microsoft.com/detail/9pj8266bhfwn"),
                new("https://www.xbox.com/en-US/games/store/example/9PJ8266BHFWN?campaign=listing")]
        };
        Assert.Empty(match.Listings(Map));
    }

    [Fact]
    public void UnscopedStoreWebsitesCannotResolveCompetingPcProductsOrRemoveIndependentConsoleListing()
    {
        const string first = "9PJ8266BHFWN";
        const string second = "9TEST0000002";
        const string console = "9MVXMVT8ZKWC";
        var match = Game with
        {
            ExternalGames = [Product("Xbox", first, platform: "Windows"),
                Product("Microsoft", second, platform: "PC"), Product("Microsoft", console, platform: "Xbox One")],
            Websites = [new("https://www.xbox.com/en-US/games/store/-/" + first),
                new("https://www.xbox.com/en-US/games/store/-/" + second),
                new("https://apps.microsoft.com/detail/" + console)]
        };
        var result = match.Discover(Map);
        var accepted = Assert.Single(result.Listings);
        Assert.Equal(("xbox", console), (accepted.StoreId, accepted.ProductId));
        Assert.Equal([first, second], result.Ambiguous.Select(link => link.ProductId));
    }

    [Fact]
    public void ScopedProductTakesPrecedenceAndAnUnrelatedSourceCanReuseItsId()
    {
        var match = Game with
        {
            ExternalGames = [Product("Xbox", "9PJ8266BHFWN", platform: "PC"),
                Product("Microsoft", "9pj8266bhfwn", platform: "Windows"), Product("Steam", "220")],
            Websites = [new("https://www.xbox.com/en-US/games/store/-/9PJ8266BHFWN"),
                new("https://store.playstation.com/en-us/concept/220")]
        };
        var result = match.Discover(Map);
        Assert.Empty(result.Ambiguous);
        Assert.Equal(["steam", "microsoft", "playstation"], result.Listings.Select(link => link.StoreId));
    }

    [Fact]
    public void OneExternalProductWithContradictoryUrlAndIdAlsoNeedsReview()
    {
        var match = Game with { ExternalGames = [Product("Steam", "220", "https://store.steampowered.com/app/221")] };
        var result = match.Discover(Map);
        Assert.Empty(result.Listings);
        Assert.Equal(["https://store.steampowered.com/app/221", "https://store.steampowered.com/app/220"],
            result.Ambiguous.Select(row => row.Url));
    }

    [Fact]
    public void UnknownSourcesCannotSupplyProductIdsForAnotherStore()
    {
        var match = Game with
        {
            ExternalGames = [
                Product("Unknown", "not-a-steam-app", "https://store.steampowered.com/app/220"),
                Product("Google Play", "com.example.game", "https://store.steampowered.com/app/330")
            ]
        };
        var result = match.Listings(Map);
        Assert.Null(Assert.Single(result, row => row.StoreId == "steam").ProductId);
        Assert.Equal("https://play.google.com/store/apps/details?id=com.example.game",
            Assert.Single(result, row => row.StoreId == "googleplay").Url);
    }

    [Fact]
    public void DiscoveryHonorsConfiguredStoreDomainsLabelsAndRetirement()
    {
        var custom = new PlatformEntry("test-shop", "Test Shop")
            { Store = true, Group = "General", Domains = ["store.invalid"] };
        var map = new PlatformMap(Map.Entries.Select(entry => entry.Id switch
        {
            "steam" => entry with { Domains = [], StoreLabel = "Custom" },
            "googleplay" => entry with { Retired = true },
            _ => entry
        }).Append(custom).ToArray());
        var match = Game with
        {
            ExternalGames = [Product("Steam", "220"), Product("Android", "com.example.game")],
            Websites = [new("https://sub.store.invalid/product/test")]
        };
        var result = match.Listings(map);
        Assert.Equal(["Custom", "Test Shop"], result.Select(row => row.Name));
        Assert.Null(result[0].Url);
        Assert.Equal("https://sub.store.invalid/product/test", result[1].Url);
    }

    [Theory]
    [InlineData("https://store.steampowered.com/search/?term=example")]
    [InlineData("https://store.steampowered.com/app/not-numeric")]
    [InlineData("https://play.google.com/store/apps/details")]
    [InlineData("https://play.google.com/store/apps/details?id=com.example.game&id=com.example.other")]
    [InlineData("https://apps.apple.com/us/developer/test/id123")]
    [InlineData("https://www.meta.com/help/")]
    [InlineData("https://support.microsoft.com/")]
    [InlineData("https://support.microsoft.com/en-us/topic/example")]
    [InlineData("https://accounts.epicgames.com/settings")]
    [InlineData("https://help.steampowered.com/app/42")]
    [InlineData("https://gog.com.example.invalid/game/fake")]
    [InlineData("https://user@www.gog.com/game/foo")]
    [InlineData("http://www.gog.com/game/foo")]
    [InlineData("https://www.nintendo.com/us/search/#q=Example")]
    [InlineData("https://www.gog.com:8800/game/other")]
    public void GenericPagesAndUntrustedDestinationsAreNotListings(string url)
    {
        Assert.Empty((Game with { Websites = [new(url)] }).Listings(Map));
    }
}
