using Microsoft.Extensions.Configuration;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class PartyPlannerTests
{
    private static readonly PlatformMap Platforms = new(PlatformSeed.Create());
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly PartyRequest Pair = new(["1", "2"], 2, 2, 0);
    private static GameDetails Game(string name, params string[] owners) => new()
    {
        Name = name, Appid = 100, PartyPlay = new(2, 4, false),
        OwnedBy = new OwnedBy { SteamId = [.. owners] }
    };

    [Fact]
    public void UnverifiedRequiresSharedOwnershipAndNeverOverridesKnownLimits()
    {
        var game = Game("Unknown", "1", "2");
        game.PartyPlay = null;
        var discover = Pair with { IncludeUnverified = true };
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
        var match = Assert.Single(PartyPlanner.Rank([game], new(), discover, Region, Now, Platforms));
        Assert.True(match.Mode.Unverified);
        Assert.Null(match.Mode.MaxPlayers);
        Assert.Empty(PartyPlanner.Rank([game], new(), discover with { Mods = "only" }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), discover with { Store = "GOG" }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), discover with { TargetSize = 3 }, Region, Now, Platforms));
        game.PartyPlay = new(null, null, false) { Solo = true };
        Assert.Empty(PartyPlanner.Rank([game], new(), discover, Region, Now, Platforms));
    }

    [Fact]
    public void LimitedDiscordResultsRetainRequestedFallbacks()
    {
        var verified = Game("A", "1", "2");
        var other = Game("B", "1", "2");
        var mixed = Game("C", "1", "2");
        mixed.OwnedBy!.LibraryOwners = [new("1", "Steam"), new("2", "GOG")];
        var unknown = Game("D", "1", "2");
        unknown.PartyPlay = null;
        var ranked = PartyPlanner.Rank([verified, other, mixed, unknown], new(),
            Pair with { IncludeUnverified = true, AllowUnknown = true }, Region, Now, Platforms);
        var shown = Controllers.GameLookupController.Examples(ranked, 3);
        Assert.Equal(new[] { "A", "C", "D" }, shown.Select(game => game.Name));
        Assert.True(shown[1].CompatibilityUnknown);
        Assert.True(shown[2].Mode.Unverified);
    }

    [Fact]
    public void SoloGameCanBeModOnlyWithoutAnyStoreCategory()
    {
        var game = Game("Modded", "1", "2");
        game.PartyPlay = new(null, null, false, new(2, true) { Name = "Co-op", MinPlayers = 2 });
        var result = Assert.Single(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
        Assert.True(result.Mode.Mod!.AllPlayers);
        Assert.Equal("Co-op", result.Mode.Mod.Name);
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair with { Mods = "off" }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair with { TargetSize = 3 }, Region, Now, Platforms));
        game.PartyPlay = new(null, null, false) { Solo = true };
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
    }

    [Fact]
    public void LegacyModAppliesOnlyAboveNativeMaximumAndHonorsHost()
    {
        var game = Game("Legacy", "1");
        game.PartyPlay = new(2, 4, true, new(8, false));
        Assert.Null(Assert.Single(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms)).Mode.Mod);
        var six = Pair with { PartySize = 6, TargetSize = 6 };
        var match = Assert.Single(PartyPlanner.Rank([game], new(), six, Region, Now, Platforms));
        Assert.Equal("1", match.HostSteamId);
        Assert.Equal(5, match.Mode.MinPlayers);
        Assert.False(match.Mode.Mod!.AllPlayers);
        Assert.Empty(PartyPlanner.Rank([game], new(), six with { TargetSize = 9 }, Region, Now, Platforms));
        game.PartyPlay = game.PartyPlay with { Connection = "local" };
        Assert.Empty(PartyPlanner.Rank([game], new(), six, Region, Now, Platforms));
        Assert.Single(PartyPlanner.Rank([game], new(), six with { InPerson = true }, Region, Now, Platforms));
    }

    [Fact]
    public void AdditionalNativeModesKeepTheirOwnCapacityCopyRulesAndFreeVersions()
    {
        var game = Game("Multi-mode", "1");
        game.PartyPlay = new(2, 4, false)
        {
            AdditionalModes =
            [
                new(2, 8, true, "local"),
                new(2, 8, false, "wireless") { FreeVersions = [new("Demo Store")] },
            ]
        };
        var six = Pair with { PartySize = 6, TargetSize = 6, Mods = "off" };
        Assert.Empty(PartyPlanner.Rank([game], new(), six, Region, Now, Platforms));
        var match = Assert.Single(PartyPlanner.Rank([game], new(),
            six with { InPerson = true, Store = "Demo Store" }, Region, Now, Platforms));
        Assert.Equal("lan", match.Mode.Connection);
        Assert.Equal("lan", game.PartyPlay.Normalized().AdditionalModes![1].Connection);
        Assert.False(match.Mode.SingleCopy);
        Assert.Equal("Demo Store", match.Mode.FreeVersion!.Store);
        Assert.Empty(PartyPlanner.Rank([game], new(), six with { InPerson = true, Mods = "only" }, Region, Now, Platforms));
    }

    [Fact]
    public void StoresAndEditionsOnlyPoolWhenDeclaredCompatible()
    {
        var steam = Game("First", "1");
        var gog = Game("Second", "2");
        gog.Appid = null;
        gog.LibrarySource = "GOG";
        var state = new GameMergeState();
        state.Join(gog.Id, steam.Id, "Admin", Now);
        Assert.Empty(PartyPlanner.Rank([steam, gog], state, Pair, Region, Now, Platforms));
        steam.PartyPlay = steam.PartyPlay! with { EditionIds = [gog.Id.ToString()] };
        Assert.Empty(PartyPlanner.Rank([steam, gog], state, Pair, Region, Now, Platforms));
        Assert.True(Assert.Single(PartyPlanner.Rank([steam, gog], state,
            Pair with { AllowUnknown = true }, Region, Now, Platforms)).CompatibilityUnknown);
        steam.PartyPlay = steam.PartyPlay with { Stores = ["Steam", "GOG"] };
        var match = Assert.Single(PartyPlanner.Rank([steam, gog], state, Pair, Region, Now, Platforms));
        Assert.Equal(steam.Id, match.Id);
        Assert.Equal(2, match.OwnerSteamIds.Length);
        steam.PartyPlay = steam.PartyPlay with { Stores = ["Steam"] };
        Assert.Empty(PartyPlanner.Rank([steam, gog], state, Pair with { AllowUnknown = true }, Region, Now, Platforms));
    }

    [Fact]
    public void ACompatibleCurrentSaleCanFillAGapButRanksBelowOwnedGames()
    {
        var sale = Game("Deal", "1");
        sale.Metacritic = new() { Score = 98 };
        sale.PriceObservation = new(PriceObservation.Priced, "us", Now);
        sale.PriceOverview = new() { Currency = "USD", Final = 2500 };
        sale.ManualFields = ["storefronts"];
        sale.Storefronts = [new("GOG.com", null, "https://www.gog.com/game/corrected", 2)];
        var offer = new StoreOffer(new("GOG", "id", "https://isthereanydeal.com/link/old", 2),
            new() { Currency = "USD", Final = 999, DiscountPercent = 60 }, Now.AddDays(1));
        sale.UsPrices = new(Now, false, [offer]);
        GameOffers.Describe(sale, Region, Now);
        Assert.Equal("GOG", sale.BestOffer!.Store);
        Assert.Equal(2500, sale.SteamOffer!.Price!.Final);
        var buyers = Pair with { MaxBuyers = 1 };
        Assert.Empty(PartyPlanner.Rank([sale], new(), buyers, Region, Now, Platforms));
        sale.PartyPlay = sale.PartyPlay! with { Stores = ["Steam", "GOG"] };
        Assert.Empty(PartyPlanner.Rank([sale], new(), Pair, Region, Now, Platforms));
        var owned = Game("Owned", "1", "2");
        var result = PartyPlanner.Rank([sale, owned], new(), buyers, Region, Now, Platforms);
        Assert.Equal(owned.Id, result.First().Id);
        Assert.Equal("GOG", result.Last().BestOffer!.Store);
        Assert.Equal("https://www.gog.com/game/corrected", result.Last().BestOffer!.Url);
        Assert.Equal(999, result.Last().BestOffer!.Price!.Final);
        Assert.Equal(["2"], result.Last().MissingSteamIds);
        Assert.Empty(PartyPlanner.Rank([sale], new(), buyers, Region, Now.AddDays(1), Platforms));
        sale.UsPrices = sale.UsPrices with { Stale = true };
        Assert.Empty(PartyPlanner.Rank([sale], new(), buyers, Region, Now, Platforms));
        offer.Price.Currency = "CAD";
        sale.UsPrices = sale.UsPrices with { Stale = false };
        Assert.Empty(PartyPlanner.Rank([sale], new(), buyers, Region, Now, Platforms));
    }

    [Theory]
    [InlineData("itch", "Itch.IO", "itch io", "itch.io")]
    [InlineData(" Xbox ", "XBOX", "xBox", "Xbox")]
    [InlineData("PS", "PlayStation", "psn", "PlayStation")]
    [InlineData("Epic", "Epic Games Store", "EGS", "Epic Games Store")]
    [InlineData("GOG", "gog.com", "Gog", "GOG")]
    public void AliasesCountAsOneStoreEvenOnOldCopies(string library, string manual, string requested, string canonical)
    {
        var game = Game("Aliases", "1", "2");
        game.OwnedBy!.LibraryOwners = [new("1", library)];
        game.OwnerLinks = [new("2", manual)];
        var match = Assert.Single(PartyPlanner.Rank([game], new(), Pair with { Store = requested }, Region, Now, Platforms));
        Assert.Equal([canonical], match.Mode.Stores);
        Assert.False(match.CompatibilityUnknown);
        game.PartyPlay = game.PartyPlay! with { Stores = [library, manual] };
        Assert.Equal([canonical], Assert.Single(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms)).Mode.Stores);
        Assert.Equal(library, game.OwnedBy.LibraryOwners[0].Platform);
    }

    [Theory]
    [InlineData("PS4", "PlayStation 5")]
    [InlineData("Xbox", "Xbox PC")]
    [InlineData("Custom", "Custom 2")]
    public void SimilarNamesDoNotImplyCrossplay(string first, string second)
    {
        var game = Game("Distinct", "1", "2");
        game.OwnedBy!.LibraryOwners = [new("1", first), new("2", second)];
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
        game.PartyPlay = game.PartyPlay! with { Stores = [first, second] };
        Assert.Single(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
    }

    [Fact]
    public void MobileFreeVersionDoesNotMakeSteamDesktopOrModdedPlayFree()
    {
        var game = Game("Paid on PC");
        game.PriceObservation = new(PriceObservation.Priced, "us", Now);
        game.PriceOverview = new() { Currency = "USD", Final = 500 };
        game.Platforms = new() { Windows = true };
        game.PartyPlay = new(2, 8, false, new(10, true) { MinPlayers = 2, Name = "PC mod" })
        {
            Stores = ["steam", "Google Play Store"],
            FreeVersions = [new("Google Play", true, " 1.99 USD ")]
        };
        var match = Assert.Single(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
        Assert.True(match.FreeToClaim);
        Assert.Equal(0, match.BuyersNeeded);
        Assert.Equal("Google Play", match.Mode.FreeVersion!.Store);
        Assert.Equal("1.99 USD", match.Mode.FreeVersion.AdFreePrice);
        Assert.Equal(500, match.SteamOffer!.Price!.Final);
        Assert.Null(match.BestOffer);
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair with { Store = "Steam" }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair with { Systems = ["Windows"] }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair with { Mods = "only" }, Region, Now, Platforms));
        Assert.Equal("Steam", GameOffers.Describe(game, Region, Now).BestOffer!.Store);
        Assert.Equal(500, game.BestOffer!.Price!.Final);
    }

    [Fact]
    public void FreeModUsesOnlyItsOwnStoreAndConfirmedDesktopSystems()
    {
        var game = Game("Standalone", "1");
        game.PartyPlay = new(null, null, false, new(4, true)
        {
            MinPlayers = 2, Name = "Community edition", FreeVersions = [new("itch", Systems: ["Linux"])]
        });
        var plan = Pair with { Systems = ["Linux"], Store = "itch.io" };
        var match = Assert.Single(PartyPlanner.Rank([game], new(), plan, Region, Now, Platforms));
        Assert.Equal(["itch.io"], match.Mode.Stores);
        Assert.True(match.FreeToClaim);
        Assert.Empty(match.OwnerSteamIds);
        Assert.Empty(PartyPlanner.Rank([game], new(), plan with { Systems = ["Mac"] }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), plan with { Mods = "off" }, Region, Now, Platforms));
    }

    [Fact]
    public void SelectedSystemsAndStoreRestrictActualCopies()
    {
        var game = Game("Crossplay", "1", "2");
        game.Platforms = new() { Windows = true, Linux = true };
        game.OwnedBy!.LibraryOwners = [new("1", "Steam"), new("2", "GOG")];
        game.PartyPlay = game.PartyPlay! with { Stores = ["Steam", "GOG"] };
        var plan = Pair with { Systems = ["Windows", "Linux"] };
        Assert.Single(PartyPlanner.Rank([game], new(), plan, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), plan with { Systems = ["Mac"] }, Region, Now, Platforms));
        Assert.Empty(PartyPlanner.Rank([game], new(), plan with { Store = "Steam" }, Region, Now, Platforms));
    }

    [Fact]
    public void ScopedSourceOverridesChangeCompatibilityWithoutMutatingTheImportedCopy()
    {
        var game = Game("Mixed", "1", "2");
        game.PlatformName = "PC (Windows)";
        game.OwnedBy!.LibraryOwners = [new("1", "Xbox"), new("2", "Windows Store")];
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair, Region, Now, Platforms));
        var scoped = new PlatformMap(Platforms.Entries.Select(e => e.Id == "microsoft"
            ? e with { Rules = [.. e.Rules, new("source", "Xbox", "windows")] } : e).ToArray());
        var match = Assert.Single(PartyPlanner.Rank([game], new(), Pair with { Store = "Microsoft" }, Region, Now, scoped));
        Assert.Equal(["Microsoft Store"], match.Mode.Stores);
        Assert.Equal("Xbox", game.OwnedBy.LibraryOwners[0].Platform);
        game.PlatformName = "Xbox One";
        Assert.Empty(PartyPlanner.Rank([game], new(), Pair, Region, Now, scoped));
    }
}
