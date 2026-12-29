using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class WishlistDealsTests
{
    private static readonly PlatformMap Platforms = new(PlatformSeed.Create());
    private static readonly DateTime Now = new(2026, 1, 2, 1, 0, 0, DateTimeKind.Utc);
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());
    private static readonly PriceWatch Watch = new("member", new(1, true, "USD", "us", "UTC", null, null, [new(42, 500)]), []);
    private static GameDetails Game() => new()
    {
        Appid = 42, PartyPlay = new(2, 4, false),
        PriceObservation = new(PriceObservation.Priced, "us", Now, Now),
        PriceOverview = new() { Currency = "USD", Final = 500 },
        UsPrices = new(Now, false, [new(new("GOG", "sku", null, 1), new() { Currency = "USD", Final = 250 }, Now.AddHours(2))])
    };

    private static PriceWatch Check(PriceWatch watch, GameDetails game, DateTime? time = null)
    {
        var now = time ?? Now;
        return PriceAlerts.Evaluate(watch,
            new() { [42] = new(42, "Test", true, ["Player"], Now, WishlistDeals.Offers(game, Region, now, Platforms)) }, now, Region, Platforms);
    }

    [Fact]
    public void CorrectedLinksChangeOnlyTheMatchingDestinationAndCanBeRestored()
    {
        var game = Game();
        game.PartyPlay = game.PartyPlay! with { Stores = ["GOG", "Steam"] };
        var quote = game.UsPrices!.Offers.Single();
        game.UsPrices = game.UsPrices with
        {
            Offers = [quote with { Store = quote.Store with { Url = "https://isthereanydeal.com/link/old" } }]
        };
        WishlistOffer[] Offers(DateTime now) => WishlistDeals.Offers(game, Region, now, Platforms);
        var original = Offers(Now);
        var gog = original.Single(item => item.Offer.Store == "GOG");
        const string corrected = "https://www.gog.com/game/corrected";
        game.ManualFields = ["storefronts"];
        game.Storefronts = [new("Humble", null, "https://www.humblebundle.com/store/other", 2),
            new("Previous label", null, corrected, 1) { StoreId = "gog" }];
        var updated = Offers(Now);
        var expected = gog.Offer with { Url = corrected };
        Assert.Contains(gog with { Offer = expected }, updated);
        Assert.Contains(original.Single(row => row.Offer.Store == "Steam"), updated);
        Assert.Equal(expected, GameOffers.Describe(game, Region, Now, Platforms).BestOffer);
        Assert.Equal("GOG", Assert.Single(Check(Watch, game).Inbox).Store);
        var expired = Offers(Now.AddHours(2)).Single(item => item.Offer.Store == "GOG");
        Assert.Equal(corrected, expired.Offer.Url);
        Assert.False(expired.Offer.Current || expired.Fresh);
        game.ManualFields = [];
        Assert.Equal(original, Offers(Now));
    }

    [Fact]
    public void CheaperOffersMustBeCompatibleAndExpireEvenIfTheCatalogIsUnchanged()
    {
        var game = Game();
        Assert.Equal("Steam", Assert.Single(Check(Watch, game).Inbox).Store);
        game.PartyPlay = game.PartyPlay! with { Stores = ["GOG", "Steam"] };
        Assert.Equal("GOG", Assert.Single(Check(Watch, game).Inbox).Store);
        Assert.Equal("Steam", Assert.Single(Check(Watch, game, Now.AddHours(2)).Inbox).Store);
        Assert.Empty(Check(Watch, game, Now.AddHours(49)).Inbox);
        Assert.Empty(Check(Watch with { Settings = Watch.Settings with { Enabled = false } }, game).Inbox);
        Assert.Empty(Check(Watch with { Settings = Watch.Settings with { Currency = "GBP" } }, game).Inbox);
        Assert.Empty(Check(Watch with { Settings = Watch.Settings with { Targets = [new(42, 249)] } }, game).Inbox);
    }

    [Fact]
    public void CatalogSalesStayVisibleAfterDeliveryWindowAndRepriceWithoutChangingInterest()
    {
        var game = Game();
        game.PriceOverview!.DiscountPercent = 50;
        game.UsPrices = null;
        var later = Now.AddDays(3);
        var row = Assert.Single(WishlistDeals.Offers(game, Region, later, Platforms));
        Assert.Equal(GameOffers.Describe(game, Region, later, Platforms).BestOffer, row.Offer);
        Assert.True(row.Offer.Current);
        Assert.False(row.Fresh);
        Assert.Empty(Check(Watch, game, later).Inbox);
        game.PriceOverview.Final = 299;
        game.PriceObservation = new(PriceObservation.Priced, "us", later, later);
        Assert.Equal(299, Assert.Single(WishlistDeals.Offers(game, Region, later, Platforms)).Offer.Price!.Final);
        Assert.Equal(299, Assert.Single(Check(Watch, game, later).Inbox).Amount);
    }

    [Theory]
    [InlineData("stale", "us", "stale")]
    [InlineData("failed", "us", "failed")]
    [InlineData("priced", "ca", "unavailable")]
    public void NonCurrentOffersCannotTriggerAlerts(string status, string country, string expected)
    {
        var game = Game();
        game.PriceObservation = new(status, country, Now);
        var later = Now.AddHours(2);
        var rows = WishlistDeals.Offers(game, Region, later, Platforms);
        Assert.Contains(rows, item => item.Offer.Status == expected);
        Assert.Contains(rows, item => item.Offer.Status == "expired");
        Assert.All(rows, item => { Assert.False(item.Offer.Current); Assert.False(item.Fresh); });
        Assert.Empty(Check(Watch, game, later).Inbox);
    }

    [Fact]
    public void WishlistUsesStoreAliasesAndOnlyTrackedPrices()
    {
        var game = Game();
        game.PartyPlay = new(2, 4, false)
        {
            Stores = ["Steam", "gog.com", "itch.io"],
            FreeVersions = [new("itch")]
        };
        var offers = WishlistDeals.Offers(game, Region, Now, Platforms);
        Assert.Equal(2, offers.Length);
        Assert.Equal("GOG", Assert.Single(Check(Watch, game).Inbox).Store);
    }

    [Fact]
    public void AnotherNativeModeCanConfirmCrossplayThroughBothStoreAliases()
    {
        var game = Game();
        game.PartyPlay = game.PartyPlay! with
        {
            Stores = ["Steam"],
            AdditionalModes = [new(2, 3, false, "lan") { Stores = ["Steam Store", "GOG.com"] }]
        };
        Assert.Equal("GOG", Assert.Single(Check(Watch, game).Inbox).Store);
    }

    [Fact]
    public void SeparateNativeModesAndModOnlyCrossplayCannotQualifyASeller()
    {
        var game = Game();
        game.PartyPlay = new(2, 4, false, new(6, false) { Stores = ["Steam", "GOG"] })
        {
            Stores = ["Steam", "Epic"],
            AdditionalModes = [new(2, 3, false, "online") { Stores = ["Epic", "GOG"] }]
        };
        Assert.False(WishlistDeals.Offers(game, Region, Now, Platforms).Single(row => row.Offer.Store == "GOG").Compatible);
        Assert.Equal("Steam", Assert.Single(Check(Watch, game).Inbox).Store);
    }

    [Fact]
    public void NativeSteamOfferStaysEligibleWithoutAnyRegistryEntries()
    {
        var empty = new PlatformMap([]);
        var offers = WishlistDeals.Offers(Game(), Region, Now, empty);
        Assert.Equal("steam", Assert.Single(offers, row => row.Compatible).Offer.StoreId);
        var saved = PriceAlerts.Evaluate(Watch,
            new() { [42] = new(42, "Test", true, ["Player"], Now, offers) }, Now, Region, empty);
        Assert.Equal("Steam", Assert.Single(saved.Inbox).Store);
    }

    [Fact]
    public void AnObservationTimeChangeDoesNotNotifyTwice()
    {
        var game = Game();
        var saved = Check(Watch, game);
        game.PriceObservation = new(PriceObservation.Priced, "us", Now.AddMinutes(10), Now.AddMinutes(10));
        Assert.Same(saved, Check(saved, game, Now.AddHours(1)));
        game.PriceOverview!.Final = 400;
        Assert.Equal([400m, 500m], Check(saved, game, Now.AddHours(1)).Inbox.Select(alert => alert.Amount));
    }

    [Fact]
    public void DeliveryRechecksExpiryAndFreshnessBeforeSelectingTheBestStore()
    {
        var game = Game();
        game.PartyPlay = game.PartyPlay! with { Stores = ["Steam", "GOG"] };
        var offers = WishlistDeals.Offers(game, Region, Now, Platforms);
        Assert.All(offers, item => Assert.True(item.Fresh));
        var loaded = new Dictionary<int, WishlistDeal> { [42] = new(42, "Test", true, ["Player"], Now, offers) };
        PriceAlert[] Deliver(DateTime time) => PriceAlerts.Evaluate(Watch, loaded, time, Region, Platforms).Inbox;
        Assert.Equal("GOG", Assert.Single(Deliver(Now.AddHours(2).AddTicks(-1))).Store);
        Assert.Equal("Steam", Assert.Single(Deliver(Now.AddHours(2))).Store);
        Assert.Equal("Steam", Assert.Single(Deliver(Now.AddHours(48))).Store);
        Assert.Empty(Deliver(Now.AddHours(48).AddTicks(1)));
        Assert.Empty(Deliver(Now.AddTicks(-1)));
    }

    [Fact]
    public async Task AnOfferThatExpiresDuringABatchIsNotDeliveredToTheNextMember()
    {
        using var host = new EndpointHost();
        using var scope = host.Services.CreateScope();
        var mongo = scope.ServiceProvider.GetRequiredService<IMongoClient>();
        var map = scope.ServiceProvider.GetRequiredService<PlatformRegistry>();
        var users = scope.ServiceProvider.GetRequiredService<UserMappingService>();
        var time = new Mock<TimeProvider>();
        var now = Now.AddHours(2).AddSeconds(-1);
        time.Setup(clock => clock.GetUtcNow()).Returns(() => new DateTimeOffset(now));
        var game = Game();
        game.PartyPlay = game.PartyPlay! with { Stores = ["Steam", "GOG"] };
        EndpointHost.Find(host.Games, game);
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = "1", Username = "Player" });
        EndpointHost.Find(host.Wishlists, new SteamWishlist { SteamId = "1", Status = "synced",
            Items = [new(42, "Test", 1, null)] });
        var watches = Mock.Get(mongo.GetDatabase("NH-Games").GetCollection<PriceWatch>("priceWatches"));
        EndpointHost.Find(watches, Watch, Watch with { Member = "next" });
        var deliveries = new List<string>();
        watches.Setup(collection => collection.ReplaceOneAsync(It.IsAny<FilterDefinition<PriceWatch>>(),
                It.IsAny<PriceWatch>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<PriceWatch>, PriceWatch, ReplaceOptions, CancellationToken>((_, watch, _, _) =>
            {
                deliveries.Add(Assert.Single(watch.Inbox).Store);
                now = now.AddSeconds(1);
            }).ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));
        var deals = new WishlistDeals(mongo, users, Region, time.Object, map);
        await new PriceAlerts(mongo, deals, Region, time.Object, map,
            scope.ServiceProvider.GetRequiredService<AccountConnections>(), new ConfigurationBuilder().Build()).Check(default);
        Assert.Equal(["GOG", "Steam"], deliveries);
    }

    [Fact]
    public void DeliveryRejectsMismatchedCurrenciesAndMalformedPricesEvenOnAPreviouslyFreshOffer()
    {
        var offers = WishlistDeals.Offers(Game(), Region, Now, Platforms);
        var store = offers.Single(item => item.Offer.Store == "Steam");
        foreach (var price in new PriceOverview?[] { null, new() { Currency = "CAD", Final = 50 },
                     new() { Currency = "USD", Final = -1 } })
        {
            var item = store with { Offer = store.Offer with { Price = price } };
            var result = PriceAlerts.Evaluate(Watch,
                new() { [42] = new(42, "Test", true, ["Player"], Now, [item]) }, Now, Region, Platforms);
            Assert.Same(Watch, result);
        }
    }

    [Fact]
    public void RepeatedSteamSaleCanNotifyAfterAConfirmedHigherPrice()
    {
        var game = Game();
        var first = Check(Watch, game);
        Assert.Single(first.Inbox);
        game.PriceOverview!.Final = 1200;
        var high = Check(first, game, Now.AddMinutes(10));
        Assert.Single(high.Inbox);
        game.PriceOverview.Final = 500;
        Assert.Equal(2, Check(high, game, Now.AddMinutes(20)).Inbox.Length);
    }

    [Fact]
    public void WatchPausesAcrossCountriesEvenWithSameCurrency()
    {
        var foreign = Watch with { Settings = Watch.Settings with { Country = "ec" } };
        Assert.Same(foreign, Check(foreign, Game()));
    }

    [Theory]
    [InlineData("UTC", 1380, 420, 6)]
    [InlineData("America/New_York", 1200, 1320, 2)]
    public void QuietHoursUseLocalTimeAndRecheckAtTheEnd(string zone, int start, int end, int hours)
    {
        var watch = Watch with { Settings = Watch.Settings with { TimeZoneId = zone, QuietFrom = start, QuietUntil = end } };
        Assert.Same(watch, Check(watch, Game()));
        Assert.Single(Check(watch, Game(), Now.AddHours(hours)).Inbox);
    }

    [Fact]
    public void StoreRenameDoesNotSendAnExistingDealAgain()
    {
        var game = Game();
        game.PartyPlay = game.PartyPlay! with { Stores = ["GOG", "Steam"] };
        var original = Check(Watch, game);
        var renamed = new PlatformMap(Platforms.Entries.Select(e => e.Id == "gog"
            ? e with { Name = "Galaxy", Aliases = [.. e.Aliases, "GOG"] } : e).ToArray());
        var offers = WishlistDeals.Offers(game, Region, Now, renamed);
        Assert.Equal("Galaxy", offers[0].Offer.Store);
        Assert.True(offers[0].Compatible);
        var repeated = PriceAlerts.Evaluate(original,
            new() { [42] = new(42, "Test", true, ["Player"], Now, offers) }, Now, Region, renamed);
        Assert.Same(original, repeated);
        Assert.Single(repeated.Inbox);
    }
}
