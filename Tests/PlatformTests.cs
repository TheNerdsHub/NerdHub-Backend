using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class PlatformTests
{
    [Fact]
    public async Task GameListsAndRandomPicksMatchConfiguredAliasesAndMergedManualCopiesOnly()
    {
        using var host = new EndpointHost();
        host.Games.Setup(collection => collection.DistinctAsync(It.IsAny<FieldDefinition<GameDetails, string>>(),
            It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<DistinctOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => EndpointHost.Cursor(["other", "Some-System", "S.S.", "Unmapped"]));
        var entry = new PlatformEntry("console", "Some System") { Platform = true, Aliases = ["ss"] };
        var map = new PlatformMap([entry]);
        var state = new GameMergeState();
        async Task<BsonDocument> Filter(string label) =>
            (await SteamService.BuildListFilter(new GameListQuery { Platform = label }, host.Games.Object,
                map, state, default)).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(new BsonArray { "Some-System", "S.S." }, (await Filter("SS"))["platformName"]["$in"]);
        Assert.Equal(new BsonArray { "Unmapped" }, (await Filter("unmapped"))["platformName"]["$in"]);
        Assert.Empty((await Filter("$unknown"))["platformName"]["$in"].AsBsonArray);

        var alias = ObjectId.GenerateNewId();
        var root = ObjectId.GenerateNewId();
        state.Parents.Add(alias.ToString(), root);
        EndpointHost.Find<GameDetails, ObjectId>(host.Games, alias);
        Assert.Equal(root, (await Filter("SS"))["$or"][1]["_id"]["$in"][0].AsObjectId);
    }

    [Fact]
    public async Task BotLookupUsesSystemLabelsAndDoesNotConfuseSourcesWithPlatforms()
    {
        using var host = new EndpointHost();
        EndpointHost.Find(host.Games, new GameDetails
        {
            Appid = 42, Name = "Game", PlatformName = "PC (Windows)", LibrarySource = "Xbox",
            Platforms = new Platforms { Windows = true, Linux = true }
        });
        using var client = await host.ClientAsync(Actor.Bot);
        var result = await client.GetFromJsonAsync<JsonElement>("/api/game-lookup?appId=42");
        Assert.Equal(["Windows", "Linux"], result.GetProperty("platformLabels").Deserialize<string[]>()!);
    }

    [Fact]
    public void MigrationRetainsAllLegacyNamesAndAddsTheProfileFields()
    {
        var map = new PlatformMap(PlatformSeed.Create());
        string[][] groups =
        [
            ["Steam", "Steam Store"], ["Epic Games Store", "Epic", "Epic Games", "Epic Game Store", "EGS"],
            ["GOG", "GOG.com", "Good Old Games"], ["itch.io", "itch"], ["Xbox", "Xbox Store"],
            ["PlayStation", "PS", "PSN", "PS Store", "PlayStation Store", "PlayStation Network"],
            ["PlayStation 4", "PS4"], ["PlayStation 5", "PS5"], ["Nintendo Switch", "Switch"],
            ["Microsoft Store", "Windows Store"], ["Google Play", "Google Play Store"],
            ["App Store", "Apple App Store", "iOS App Store"], ["Humble Bundle", "Humble", "Humble Store"],
            ["Green Man Gaming", "GMG"], ["Meta Quest", "Oculus"]
        ];
        foreach (var group in groups)
        {
            Assert.Equal([group[0]], map.Distinct(group)!);
            Assert.Equal(group[0], map.Label("  " + group[^1].Replace(" ", "-").ToUpperInvariant() + " "));
        }
        Assert.Equal(40, groups.Sum(group => group.Length));
        Assert.Equal(["battlenet", "discord", "epic", "gog", "meta", "nintendo", "playstation", "plex", "riot", "steam", "ubisoft", "xbox"],
            map.Entries.Where(e => e.ShowOnProfile).Select(e => e.Id).Order());
        Assert.Null(map.Resolve("Riot"));
        Assert.Equal("ubisoft", map.Resolve("Ubisoft Connect", "store")?.Id);
        Assert.Null(map.Resolve("Discord"));
        Assert.Null(map.Resolve("Plex"));
        Assert.Equal("PC", map.Resolve("PC (Windows)", "platform")?.CardLabel);
        Assert.Equal("Windows", map.Resolve("PC (Windows)", "system")?.Name);
        Assert.Equal("xbox", map.Resolve("Xbox", "source", "PC (Windows)")?.Id);
        Assert.Equal("microsoft", map.Resolve("Xbox", "store", "PC (Windows)")?.Id);
        Assert.Equal("xbox", map.Resolve("Microsoft", "store", "Xbox One")?.Id);
        Assert.NotEqual(map.Id("PS4"), map.Id("PS5"));
    }

    [Fact]
    public void ProfileUpgradeIsIndependentOfAvailabilityAndRespectsLaterAdminChanges()
    {
        MongoMapping.Register();
        var steam = new PlatformEntry("steam", "Steam") { ShowOnProfile = true };
        var ubisoft = new PlatformEntry("ubisoft", "Ubisoft Connect")
            { Store = true, Group = "Custom", Hint = "Nickname", Aliases = ["Uplay"] };
        var old = new PlatformDocument("registry", 7, [steam, ubisoft], [steam], true, true).ToBsonDocument();
        old.Remove("profileFieldsConfigured");
        var saved = BsonSerializer.Deserialize<PlatformDocument>(old);
        var upgraded = PlatformSeed.Upgrade(saved)!;
        Assert.Equal(8, upgraded.Revision);
        Assert.True(upgraded.ProfileFieldsConfigured);
        var map = new PlatformMap(upgraded.Entries);
        Assert.True(map.ById("riot")!.HasRole("profile"));
        Assert.Equal(saved.Entries[1] with { ShowOnProfile = true }, map.Resolve("Uplay", "store"));
        Assert.Null(map.ById("steam")!.Icon);
        Assert.Contains(upgraded.Previous!, e => e.Id == "riot" && e.ShowOnProfile);
        Assert.DoesNotContain(upgraded.Previous!, e => e.Id == "ubisoft");
        Assert.Null(PlatformSeed.Upgrade(upgraded with { Entries = saved.Entries }));
        var disabled = PlatformSeed.Upgrade(saved, hasUbisoftHandles: true)!;
        Assert.False(disabled.Entries.Single(e => e.Id == "ubisoft").ShowOnProfile);
    }

    [Fact]
    public void ProfileUpgradeLeavesCustomServicesAndRetiredOrDisabledProfilesAlone()
    {
        var service = new PlatformEntry("social", "Friends") { ShowOnProfile = true };
        var ubisoft = new PlatformEntry("ubisoft", "Ubisoft Connect") { Store = true, Group = "PC", Retired = true };
        var saved = new PlatformDocument("registry", 7, [service, ubisoft, new("riot", "Custom")], AvailabilityConfigured: true);
        Assert.Null(PlatformSeed.Upgrade(saved));
        Assert.Null(PlatformSeed.Upgrade(saved with { Entries = [service, new("custom", "Riot Games")] }));
        Assert.Null(PlatformSeed.Upgrade(saved with { Entries = [service with { ShowOnProfile = false }] }));
        Assert.Null(PlatformSeed.Upgrade(saved with
        {
            Entries = [service, ubisoft with { Retired = false }],
            Previous = [service, ubisoft with { Retired = false, ShowOnProfile = true }, new("riot", "Custom")]
        }));
    }

    [Fact]
    public async Task RegistryPublishesHardwareFamiliesAndIconsSeparatelyFromStoreGroupsAndCopyAliases()
    {
        var map = new PlatformMap(PlatformSeed.Create());
        foreach (var (name, group, icon) in new[]
        {
            ("Windows", "PC", "pc"), ("Steam", "PC", "pc"), ("Mac", "Mac", "mac"),
            ("PlayStation 5", "PlayStation", "playstation"), ("Xbox Series X|S", "Xbox", "xbox"),
            ("Nintendo Switch 2", "Nintendo", "nintendo"), ("Meta Quest", "Meta Quest", "vr"),
            ("Android", "Android", "android"), ("iOS", "iOS", "ios")
        })
        {
            var entry = map.Resolve(name)!;
            Assert.Equal(group, entry.AvailabilityLabel);
            Assert.Equal(icon, entry.Icon);
        }
        Assert.Equal("appstore", map.ByHost("apps.apple.com")?.Id);
        Assert.Equal("appstore", map.ByHost("itunes.apple.com")?.Id);
        Assert.Equal("googleplay", map.ByHost("play.google.com")?.Id);
        Assert.Equal("appstore", map.Resolve("Apple", "store")?.Id);
        Assert.Null(map.Resolve("Apple", "source"));
        Assert.Equal("googleplay", map.Resolve("Android", "store")?.Id);
        Assert.Equal("android", map.Resolve("Android", "platform")?.Id);
        Assert.Equal("nintendo", map.Resolve("Nintendo eShop", "store")?.Id);
        Assert.Equal("playstation", map.Resolve("playstation_store_us", "store")?.Id);
        Assert.Equal("xbox", map.Resolve("xbox_marketplace", "store")?.Id);
        Assert.Equal("microsoft", map.Resolve("xbox_marketplace", "store", "PC (Microsoft Windows)")?.Id);
        Assert.Equal("xbox", map.Resolve("XBLA", "store", "Xbox 360")?.Id);
        Assert.NotEqual(map.Id("PS5"), map.Id("PS4"));

        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Anonymous);
        var result = await client.GetFromJsonAsync<JsonElement>("/api/platforms");
        var google = result.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "googleplay");
        Assert.Equal("Mobile", google.GetProperty("group").GetString());
        Assert.Equal("Android", google.GetProperty("availabilityGroup").GetString());
        Assert.Equal("android", google.GetProperty("icon").GetString());
        Assert.False(google.TryGetProperty("domains", out _));
    }

    [Fact]
    public void AvailabilityUpgradeKeepsCustomMappingsUndoAndAnIntentionallyEmptyRegistry()
    {
        MongoMapping.Register();
        var phone = new PlatformEntry("mobile", "My Phone")
            { Platform = true, Store = true, Group = "Phone", Aliases = ["Android"], Domains = ["apple.com"] };
        var android = new PlatformEntry("googleplay", "GP") { Store = true, Group = "My Downloads" };
        var apple = new PlatformEntry("appstore", "App Store") { Store = true, Group = "Apple" };
        var epic = new PlatformEntry("epic", "EG") { Store = true, Hidden = true, Group = "Other" };
        var old = new PlatformDocument("registry", 8, [phone, android, apple, epic], [epic], true).ToBsonDocument();
        Assert.Equal("epic", old["previous"][0]["_id"].AsString);
        old.Remove("availabilityConfigured");
        var saved = BsonSerializer.Deserialize<PlatformDocument>(old);
        var upgraded = PlatformSeed.Upgrade(saved)!;
        Assert.True(upgraded.AvailabilityConfigured);
        Assert.Equal(9, upgraded.Revision);
        var map = new PlatformMap(upgraded.Entries);
        Assert.Equal("PC", Assert.Single(upgraded.Previous!).AvailabilityLabel);
        Assert.True(map.ById("epic")!.Hidden);
        Assert.Null(map.Resolve("EGS"));
        Assert.Equal("mobile", map.Resolve("Android", "platform")?.Id);
        Assert.Equal("mobile", map.Resolve("Android", "store")?.Id);
        Assert.Equal("mobile", map.ByHost("apps.apple.com")?.Id);
        Assert.Equal("googleplay", map.ByHost("play.google.com")?.Id);
        Assert.Equal("My Downloads", map.ById("googleplay")!.Group);
        Assert.Equal("iOS", map.ById("ios")!.AvailabilityLabel);
        Assert.Null(map.ById("steam"));
        Assert.Null(PlatformSeed.Upgrade(upgraded with { Entries = [epic] }));
        Assert.Null(PlatformSeed.Upgrade(new PlatformDocument("registry", 10, [])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupUpgradesOnlyTheReadRevisionAndRespectsAConcurrentSave(bool won)
    {
        using var host = new EndpointHost();
        var documents = Mock.Get(host.Services.GetRequiredService<IMongoClient>()
            .GetDatabase("NH-Games").GetCollection<PlatformDocument>("platforms"));
        var gameStore = new PlatformEntry("steam", "Steam") { Store = true, Group = "Desktop" };
        var original = new PlatformDocument("registry", 7, [gameStore], Collected: true);
        var other = original with { Revision = 8, Entries = [], AvailabilityConfigured = true };
        documents.SetupSequence(c => c.FindAsync(It.IsAny<FilterDefinition<PlatformDocument>>(),
            It.IsAny<FindOptions<PlatformDocument, PlatformDocument>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EndpointHost.Cursor([original])).ReturnsAsync(EndpointHost.Cursor([other]));
        documents.Setup(c => c.ReplaceOneAsync(It.IsAny<FilterDefinition<PlatformDocument>>(),
            It.IsAny<PlatformDocument>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(won ? 1 : 0, won ? 1 : 0, null));
        using var registry = ActivatorUtilities.CreateInstance<PlatformRegistry>(host.Services);
        await registry.StartAsync(default);
        try
        {
            Assert.Equal(8, registry.Current.Revision);
            Assert.Equal(won ? "PC" : null, registry.Current.ById("steam")?.AvailabilityGroup);
            var write = Assert.Single(documents.Invocations, call => call.Method.Name == "ReplaceOneAsync");
            var condition = (FilterDefinition<PlatformDocument>)write.Arguments[0];
            Assert.Equal(7L, condition.Render(EndpointHost.RenderArgs(documents))["revision"].AsInt64);
            var next = (PlatformDocument)write.Arguments[1];
            Assert.True(next.AvailabilityConfigured);
            Assert.Equal("Desktop", Assert.Single(next.Entries).Group);
        }
        finally { await registry.StopAsync(default); }
    }

    [Fact]
    public async Task AvailabilityImpactIncludesIgdbPlatformsAndDeliberatelyRemovedStoreLinks()
    {
        using var host = new EndpointHost();
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        var console = new PlatformEntry("handheld", "Handheld") { Platform = true, Icon = "handheld" };
        var store = new PlatformEntry("store", "Store") { Store = true, Group = "Shopping" };
        var before = new PlatformMap([console, store]);
        EndpointHost.Find(host.Games,
            new GameDetails
            {
                Name = "Portable", IgdbPlatforms = ["Handheld", "Unknown"],
                ManualFields = ["storefronts"], Storefronts = [new("Manual store", null, null, 0)],
                ProviderDefaults = new BsonDocument("storefronts", new BsonArray
                    { new Storefront("Original", "123", null, 0) { ProviderSource = "New IGDB seller" }.ToBsonDocument() })
            },
            new GameDetails { Name = "Exclusion", ExcludedStoreIds = ["store"] });
        var preview = await usage.Preview(before, new PlatformMap([
            console with { Icon = "console", Aliases = ["Unknown"] }, store with { AvailabilityGroup = "PC" }
        ]), default);
        Assert.Equal(2, preview.Games);
        Assert.Equal(0, preview.Compatibility);
        var review = await usage.Labels(before, default);
        Assert.Contains(review, label => label.Label == "Unknown" && label.EntryId == null);
        Assert.Contains(review, label => label.Label == "New IGDB seller" && label.Role == "store");
        Assert.DoesNotContain(review, label => label.Label == "Manual store");
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([console]), default));
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([store]), default));
    }

    [Fact]
    public async Task StoreReferencesRequireTheStorefrontRoleButAllowRetirement()
    {
        using var host = new EndpointHost();
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        var seller = new PlatformEntry("steam", "Steam") { Store = true, Source = true, Group = "PC" };
        var before = new PlatformMap([seller]);
        var disabled = new PlatformMap([seller with { Store = false }]);
        var retired = new PlatformMap([seller with { Retired = true }]);
        var product = new Storefront("Old name", null, "https://example.org/game", 0) { StoreId = seller.Id };
        GameDetails[] games =
        [
            new() { Appid = 123 },
            new() { Storefronts = [product] },
            new() { ManualFields = ["storefronts"], Storefronts = [product with { Name = "Steam", StoreId = null }] },
            new() { ExcludedStoreIds = [seller.Id] },
            new() { ProviderDefaults = new("storefronts", new BsonArray { product.ToBsonDocument() }) },
            new() { UsPrices = new(DateTime.UnixEpoch, false, [new(product, new PriceOverview(), null)]) }
        ];
        foreach (var game in games)
        {
            EndpointHost.Find(host.Games, game);
            var error = await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, disabled, default));
            Assert.Contains("Keep the Storefront role for Steam", error.Message);
            Assert.Equal(1, (await usage.Preview(before, retired, default)).Games);
        }

        // Copy labels alone do not need a seller when the source role is retained.
        EndpointHost.Find(host.Games, new GameDetails { LibrarySource = seller.Name });
        await usage.Preview(before, disabled, default);
        var watches = Mock.Get(host.Services.GetRequiredService<IMongoClient>()
            .GetDatabase("NH-Games").GetCollection<PriceWatch>("priceWatches"));
        EndpointHost.Find(watches, new PriceWatch("member", new(1, true, "USD", "US", "UTC", null, null, []),
            [new PriceAlert(10, "Game", "Old name", "US", "USD", 999, default, null, default) { StoreId = seller.Id }]));
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, disabled, default));
        await usage.Preview(before, retired, default);
    }

    [Fact]
    public async Task ConfirmationRejectsAnExclusionAddedAfterAStoreRoleChangeWasPreviewed()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var entries = PlatformSeed.Create().Select(e => e.Id == "epic"
            ? e with { Store = false, Domains = [], PriceOffers = false, PriceLookup = false } : e).ToArray();
        using var preview = await admin.PostAsJsonAsync("/api/platforms/preview", new { revision = 1, entries });
        preview.EnsureSuccessStatusCode();
        var token = (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        EndpointHost.Find(host.Games, new GameDetails { ExcludedStoreIds = ["epic"] });
        using var save = await admin.PutAsJsonAsync("/api/platforms", new { token });
        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);
        Assert.Contains("Keep the Storefront role for Epic Games Store", await save.Content.ReadAsStringAsync());
    }

    [Fact]
    public void RejectsUnsupportedIconsAndInconsistentAvailabilityGroups()
    {
        var entry = new PlatformEntry("handheld", "Portable") { Platform = true, Icon = "handheld" };
        var other = new PlatformEntry("console", "Home") { AvailabilityGroup = "portable", Icon = "console" };
        Assert.Throws<ArgumentException>(() => new PlatformMap([entry with { Icon = "https://example.org/icon.svg" }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([entry with { AvailabilityGroup = " " }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([entry, other]));
        _ = new PlatformMap([entry, other with { Icon = "handheld" }]);
    }

    [Fact]
    public void PlayniteManufacturerLabelsKeepEachConsoleGenerationSeparate()
    {
        var map = new PlatformMap(PlatformSeed.Create());
        foreach (var label in new[] { "Sony PlayStation 3", "Sony PlayStation 4", "Sony PlayStation 5",
            "Microsoft Xbox 360", "Microsoft Xbox One", "Microsoft Xbox Series" })
        {
            var name = label[(label.IndexOf(' ') + 1)..];
            if (name == "Xbox Series") name = "Xbox Series X/S";
            Assert.Equal(map.Resolve(name, "platform")!.Id, map.Resolve(label, "platform")!.Id);
        }
        Assert.Equal("xbox", map.Resolve("Microsoft Store", "store", "Microsoft Xbox One")?.Id);
        Assert.NotEqual(map.Id("Sony PlayStation 4"), map.Id("Sony PlayStation 5"));
        Assert.Null(map.Resolve("Microsoft Xbox 360, Microsoft Xbox One, Microsoft Xbox Series", "platform"));
    }

    [Fact]
    public void AliasesAreScopedAndConflictsAreRejectedAfterNormalization()
    {
        var sony = new PlatformEntry("sony", "Sony") { Platform = true, Source = true, Aliases = ["PS"] };
        var pc = new PlatformEntry("pc", "PC") { Platform = true };
        var other = new PlatformEntry("other", "Different") { Source = true, Rules = [new("source", "P.S.", "pc")] };
        var map = new PlatformMap([sony, pc, other]);
        Assert.Equal("sony", map.Resolve("P-S", "platform")?.Id);
        Assert.Equal("other", map.Resolve("PS", "source", "PC")?.Id);
        Assert.Equal("sony", map.Resolve("ps", "source")?.Id);
        var labels = PlatformUsage.Summarize(map, [
            PlatformUsage.Observe("source", "PS", "PC", "1", "Identified"),
            PlatformUsage.Observe("source", "PS", null, "2", "Check this edition"),
            PlatformUsage.Observe("source", "PS", "Unknown", "3", "Unknown platform")
        ]);
        Assert.False(labels.Single(item => item.Platform == "PC").Ambiguous);
        Assert.Equal(2, labels.Count(item => item.Ambiguous));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony, pc, other with { Aliases = ["P_S"] }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony, pc, other with { Rules = [new("source", "PS", "missing")] }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony with { Id = "$unsafe" }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony with { Id = "constructor" }]));
    }

    [Fact]
    public void AContextLabelRenameKeepsLegacyMatchesOnlyForThatRoleUntilExplicitlyRemoved()
    {
        var original = new PlatformEntry("seller", "Seller")
        {
            Store = true, Source = true, Group = "Web", StoreLabel = "Shop",
            System = true, SystemLabel = "System label"
        };
        var renamed = original with { Name = "New name", SystemLabel = null, StoreLabel = "Market" };
        var updated = PlatformsController.KeepPreviousNames(new PlatformMap([original]), [renamed]);
        var map = new PlatformMap(updated);
        Assert.Equal("seller", map.Resolve("Shop", "store")?.Id);
        Assert.Equal("seller", map.Resolve("System label", "system")?.Id);
        Assert.Null(map.Resolve("Shop", "source"));
        Assert.Equal("seller", map.Resolve("Seller", "source")?.Id);
        var removed = new PlatformMap(PlatformsController.KeepPreviousNames(map, [renamed]));
        Assert.Null(removed.Resolve("Shop", "store"));
        Assert.Null(removed.Resolve("System label", "system"));
        Assert.Null(removed.Resolve("Seller", "source"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartAndLabelScansDoNotRecreateRemovedAliasesOrAnEmptyRegistry(bool empty)
    {
        using var host = new EndpointHost();
        var documents = Mock.Get(host.Services.GetRequiredService<IMongoClient>()
            .GetDatabase("NH-Games").GetCollection<PlatformDocument>("platforms"));
        var entries = PlatformSeed.Create().Select(e => e.Id == "epic"
            ? e with { Aliases = e.Aliases.Where(alias => alias != "EGS").ToArray() } : e).ToArray();
        EndpointHost.Find(documents, new PlatformDocument("registry", 4, empty ? [] : entries, Collected: true));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var registry = ActivatorUtilities.CreateInstance<PlatformRegistry>(host.Services);
            await registry.StartAsync(default);
            try
            {
                using var csv = new MemoryStream("Name,Sources,Game Id\nTest,EGS,1\nTest,EGS,1\n"u8.ToArray());
                var export = PlayniteImportController.ReadCsv(csv, scanOnly: true);
                await host.Services.GetRequiredService<PlatformUsage>().Capture(export.Observations, default);
                var label = Assert.Single(PlatformUsage.Summarize(registry.Current, export.Observations));
                Assert.Null(label.EntryId);
                Assert.Equal(1, label.Games);
                Assert.Equal(empty ? 0 : entries.Length, registry.Current.Entries.Length);
            }
            finally { await registry.StopAsync(default); }
        }
        Assert.DoesNotContain(documents.Invocations, call => call.Method.Name is "InsertOneAsync" or "ReplaceOneAsync");
    }

    [Fact]
    public async Task AFailedReadNeverSeedsOrExposesDefaults()
    {
        using var host = new EndpointHost();
        var documents = Mock.Get(host.Services.GetRequiredService<IMongoClient>()
            .GetDatabase("NH-Games").GetCollection<PlatformDocument>("platforms"));
        documents.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<PlatformDocument>>(),
            It.IsAny<FindOptions<PlatformDocument, PlatformDocument>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MongoException("Database unavailable"));
        using var registry = ActivatorUtilities.CreateInstance<PlatformRegistry>(host.Services);
        await Assert.ThrowsAsync<MongoException>(() => registry.StartAsync(default));
        Assert.Throws<InvalidOperationException>(() => registry.Current);
        Assert.DoesNotContain(documents.Invocations, call => call.Method.Name == "InsertOneAsync");
    }

    [Fact]
    public async Task PreviewCountsChangesToProviderIdsAndMergeHintsAndProtectsReferencedEntries()
    {
        using var host = new EndpointHost();
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        var windows = new PlatformEntry("windows", "Desktop") { System = true };
        var seller = new PlatformEntry("seller", "Shop") { Store = true, Group = "Retail" };
        var before = new PlatformMap([windows, seller]);
        EndpointHost.Find(host.Games,
            new GameDetails { Name = "First", Platforms = new Platforms { Windows = true } },
            new GameDetails { Name = "Second", Storefronts = [new Storefront("Old name", "product", null, 1)
                { StoreId = seller.Id }] },
            new GameDetails { Name = "Third for OS" });
        var preview = await usage.Preview(before, new PlatformMap([
            windows with { SystemLabel = "Changed", MergeSuffixes = ["OS"] },
            seller with { Retired = true }
        ]), default);
        Assert.Equal(3, preview.Games);
        Assert.Equal(["First", "Second", "Third for OS"], preview.Examples);
        Assert.Equal(0, preview.Compatibility);
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([windows]), default));
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([seller]), default));
    }

    [Fact]
    public async Task ImpactAndDeletionIncludeRestorableReferencesWithoutExpandingStartupScans()
    {
        using var host = new EndpointHost();
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        var before = new PlatformMap([
            new("computer", "Desktop") { Platform = true, Aliases = ["PC"] },
            new("library", "Library") { Source = true, Aliases = ["Importer"] },
            new("vintage-os", "Vintage OS") { System = true },
            new("seller", "Shop") { Store = true, Group = "Retail" },
            new("legacy", "Legacy Shop") { Store = true, Group = "Retail" }
        ]);
        EndpointHost.Find(host.Games, new GameDetails
        {
            Name = "Restorable", PlatformName = "Handheld", LibrarySource = "Local", Storefronts = [],
            ManualFields = ["librarySource", "platformName", "platforms", "storefronts"],
            ProviderDefaults = BsonDocument.Parse("""
                { "librarySource": "Importer", "platformName": "PC", "platforms": { "vintage-os": true },
                  "storefronts": [{ "storeId": "seller", "name": "Removed spelling" },
                                  { "name": "Legacy Shop", "productId": "123" }] }
                """)
        });
        string[] SavedFields()
        {
            var read = host.Games.Invocations.Last(call => call.Method.Name == "FindAsync");
            var options = (FindOptions<GameDetails, GameDetails>)read.Arguments[1];
            return options.Projection.Render(EndpointHost.RenderArgs(host.Games)).Document.Names
                .Where(field => field.StartsWith("providerDefaults", StringComparison.Ordinal)).Order().ToArray();
        }
        var labels = await usage.Current(default);
        Assert.Empty(SavedFields());
        Assert.Equal(["Handheld", "Local"], labels.Select(item => item.Label).Order());
        foreach (var entry in before.Entries)
        {
            var retired = new PlatformMap(before.Entries.Select(e => e == entry ? e with { Retired = true } : e).ToArray());
            var impact = await usage.Preview(before, retired, default);
            Assert.Equal(1, impact.Games);
            Assert.Equal("Restorable", Assert.Single(impact.Examples));
            var removed = new PlatformMap(before.Entries.Where(e => e != entry).ToArray());
            var error = await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, removed, default));
            Assert.Contains(entry.Name, error.Message);
        }
        Assert.Equal(["providerDefaults.librarySource", "providerDefaults.platformName", "providerDefaults.platforms",
            "providerDefaults.storefronts.name", "providerDefaults.storefronts.productId",
            "providerDefaults.storefronts.providerPlatform", "providerDefaults.storefronts.providerSource",
            "providerDefaults.storefronts.storeId"], SavedFields());
    }

    [Fact]
    public async Task ImpactResolvesSavedSourcesOnBothTheCurrentAndRestoredPlatform()
    {
        using var host = new EndpointHost();
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        var pc = new PlatformEntry("pc", "Desktop") { Platform = true };
        var scoped = new PlatformEntry("desktop-store", "Desktop Library")
            { Source = true, Rules = [new("source", "Common", "pc")] };
        var source = new PlatformEntry("general", "Common") { Source = true };
        var unused = new PlatformEntry("other", "Other") { System = true };
        var before = new PlatformMap([pc, source, scoped, unused]);
        EndpointHost.Find(host.Games, new GameDetails
        {
            Name = "Original", PlatformName = "Handheld", ManualFields = ["librarySource", "platformName", "platforms"],
            ProviderDefaults = BsonDocument.Parse("""
                { "librarySource": "Common", "platformName": "Desktop", "platforms": { "other": false } }
                """)
        });
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([pc, scoped]), default));
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(before, new PlatformMap([pc, source]), default));
        var newRule = new PlatformMap([pc, source, scoped with { Rules = [] }]);
        var preview = await usage.Preview(before, newRule, default);
        Assert.Equal(1, preview.Compatibility);
        Assert.Equal(1, preview.Games);
    }

    [Fact]
    public async Task CustomSystemIdsAreUsedForLookupAndCannotDisappearWhileReferenced()
    {
        using var host = new EndpointHost();
        var system = new PlatformEntry("vintage-os", "Vintage") { System = true, SystemLabel = "Vintage OS" };
        var registry = host.Services.GetRequiredService<PlatformRegistry>();
        registry.Publish(new PlatformDocument("registry", 2, [system], Collected: true));
        var game = new GameDetails { Appid = 10, Name = "Emulated", Platforms = new Platforms
            { Extra = new() { [system.Id] = true } } };
        EndpointHost.Find(host.Games, game);
        var usage = host.Services.GetRequiredService<PlatformUsage>();
        await Assert.ThrowsAsync<ArgumentException>(() => usage.Preview(registry.Current, new PlatformMap([]), default));
        var filter = await SteamService.BuildListFilter(new GameListQuery { Platform = "Vintage OS" },
            host.Games.Object, registry.Current, new GameMergeState(), default);
        Assert.True(filter.Render(EndpointHost.RenderArgs(host.Games))["platforms.vintage-os"].AsBoolean);
        using var client = await host.ClientAsync(Actor.Bot);
        var result = await client.GetFromJsonAsync<JsonElement>("/api/game-lookup?appId=10");
        Assert.Equal(["Vintage OS"], result.GetProperty("platformLabels").Deserialize<string[]>()!);
    }

    [Fact]
    public void AnEmptyCollectionAndRemovedAliasSurviveRoundTrips()
    {
        MongoMapping.Register();
        var entries = PlatformSeed.Create().Select(e => e.Id == "epic"
            ? e with { Aliases = e.Aliases.Where(alias => alias != "EGS").ToArray() } : e).ToArray();
        var document = new PlatformDocument("registry", 2, entries, PlatformSeed.Create(), true);
        var map = new PlatformMap(BsonSerializer.Deserialize<PlatformDocument>(document.ToBsonDocument()).Entries);
        Assert.Null(map.Resolve("egs"));
        Assert.Equal("epic", map.Resolve("Epic")?.Id);
        var empty = new PlatformMap(BsonSerializer.Deserialize<PlatformDocument>(
            (document with { Entries = [] }).ToBsonDocument()).Entries);
        Assert.Empty(empty.Entries);
        Assert.Null(empty.Resolve("Steam"));
        Assert.False(empty.AllowsPrice("Windows"));
    }

    [Fact]
    public async Task PreviewRequiresTheCurrentRevisionAndRejectsAmbiguousNames()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var path = "/api/platforms/preview";
        var custom = new PlatformEntry("example", "New Example") { Source = true, Aliases = ["e.g.s"] };
        var entries = PlatformSeed.Create().Append(custom).ToArray();
        var invalid = await admin.PostAsJsonAsync(path, new { revision = 1, entries });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var draft = entries.SkipLast(1).Append(custom with { Aliases = ["example shop"] }).ToArray();
        using var response = await admin.PostAsJsonAsync(path, new { revision = 1, entries = draft });
        response.EnsureSuccessStatusCode();
        using var preview = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, preview.RootElement.GetProperty("compatibility").GetInt32());
        Assert.True(Guid.TryParse(preview.RootElement.GetProperty("token").GetString(), out _));
    }
}
