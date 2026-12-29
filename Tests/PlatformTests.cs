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
        Assert.Equal(["battlenet", "discord", "epic", "gog", "meta", "nintendo", "playstation", "plex", "steam", "xbox"],
            map.Entries.Where(e => e.ShowOnProfile).Select(e => e.Id).Order());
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
