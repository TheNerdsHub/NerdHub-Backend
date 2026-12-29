using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

[Collection("mongo-mapping")]
public sealed class CatalogAvailabilityTests
{
    private static readonly PlatformMap Registry = new(PlatformSeed.Create());
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());
    private static Storefront Link(string name) =>
        Storefront.Create(Registry, name, null, null, "https://shop.example.com/game")!;

    [Fact]
    public void LinkedStoresAndMatchedPlatformsShareOneFamilyPerGeneration()
    {
        var game = new GameDetails
        {
            PlatformName = "PC (Windows)", LibrarySource = "Xbox", ManualFields = ["storefronts"],
            IgdbPlatforms = ["PC (Microsoft Windows)", "PlayStation 4", "PS5", "Nintendo Switch", "iOS"],
            Storefronts = [Link("Microsoft"), Link("PlayStation"), Link("Nintendo"), Link("Google Play"), Link("Apple App Store")]
        };
        var availability = new CatalogAvailability(Registry, Region).Describe(game);
        Assert.Equal(["PC", "PlayStation", "Nintendo", "Android", "iOS"], availability.Platforms);
        Assert.Equal(["Microsoft Store", "PlayStation", "Nintendo", "Google Play", "App Store"], availability.Stores);
    }

    [Fact]
    public void NativeSteamAndSupportedSystemsRespectTheRegistryWithoutInferringStoresFromOwnership()
    {
        var map = new PlatformMap([.. Registry.Entries, new("custom", "Amiga") { System = true, CardLabel = "Classic", Order = 400 }]);
        var index = new CatalogAvailability(map, Region);
        var game = new GameDetails
        {
            Appid = 12, PlatformName = "GOG", OwnerLinks = [new("person", "PS5")],
            Platforms = new() { Windows = true, Mac = true, Extra = new() { ["custom"] = true } },
            IgdbPlatforms = ["Unmapped platform", "unmapped platform"],
            Storefronts = [Link("Steam Store"), new("GOG", "123", null, 5), new("Xbox", null, "http://shop.example.org/", 1)]
        };
        var result = index.Describe(game);
        Assert.Equal(["PC", "Mac", "Classic", "Unmapped platform"], result.Platforms);
        Assert.Equal(["Steam"], result.Stores);
        var sourceOnly = index.Describe(new() { LibrarySource = "Steam", OwnerLinks = game.OwnerLinks });
        Assert.Empty(sourceOnly.Platforms);
        Assert.Empty(sourceOnly.Stores);
    }

    [Fact]
    public void RegionalProductLinksOutliveDiscountsWithoutAddingPlatforms()
    {
        var price = new PriceOverview { Currency = "USD", Final = 1000 };
        var game = new GameDetails
        {
            ExcludedStoreIds = ["xbox"],
            UsPrices = new(DateTime.UnixEpoch, true,
            [
                new(Link("Humble Store"), price, DateTime.UnixEpoch),
                new(Link("Xbox"), price, null),
                new(Link("GOG"), new() { Currency = "CAD", Final = 500 }, null),
                new(Link("Steam") with { Url = null }, price, null)
            ])
        };
        var availability = new CatalogAvailability(Registry, Region).Describe(game);
        Assert.Equal(["Humble Bundle"], availability.Stores);
        Assert.Empty(availability.Platforms);
        var canada = new SteamStoreRegion(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Steam:StoreCountry"] = "ca", ["Steam:StoreCurrency"] = "CAD" }).Build());
        Assert.Empty(new CatalogAvailability(Registry, canada).Describe(game).Stores);
    }

    [Fact]
    public void PriceSelectionTracksRegistryChangesAndKeepsProviderLabelsLiteral()
    {
        var initial = CatalogPriceSelection.For(Registry);
        Assert.Same(initial, CatalogPriceSelection.For(Registry));
        var revised = new PlatformMap(Registry.Entries.Select(entry => entry.Id == "gog"
            ? entry with { Aliases = [.. entry.Aliases, "$New.Store"] } : entry).ToArray());
        var stage = CatalogPriceSelection.For(revised);
        Assert.NotSame(initial, stage);
        var criteria = stage["$set"]["offer"]["$arrayElemAt"][0]["$filter"]["cond"]["$and"].AsBsonArray;
        var seller = criteria.Last()["$cond"][1]["$not"][0]["$in"][0]["$let"]["in"]["$ifNull"];
        Assert.Equal("microsoft", seller[0]["$getField"]["input"]["$literal"]["windows:xbox"].AsString);
        Assert.Equal("gog", seller[1]["$getField"]["input"]["$literal"]["gogcom"].AsString);
        Assert.Equal("gog", seller[1]["$getField"]["input"]["$literal"]["$newstore"].AsString);
        Assert.Equal("$$item.store.storeId", seller[2].AsString);
    }

    [Fact]
    public async Task EditedLinksOverlayDiscoveryAndSuppressionsDoNotRemoveIndependentPlatformEvidence()
    {
        using var host = new EndpointHost();
        _ = host.Services;
        var game = new GameDetails
        {
            ManualFields = ["storefronts"], ExcludedStoreIds = ["googleplay"],
            IgdbPlatforms = ["Android"], Storefronts = [Link("Xbox")],
            ProviderDefaults = new("storefronts", new BsonArray
                { Link("Nintendo").ToBsonDocument(), Link("Google Play").ToBsonDocument() })
        };
        EndpointHost.Find(host.Games, game);
        var index = await CatalogAvailability.Load(host.Games.Object, Registry, Region, default);
        Assert.Equal(["Xbox", "Nintendo"], index.AvailableFrom);
        Assert.Equal(["Xbox", "Nintendo", "Android"], index.AvailableOn);
        Assert.Empty(index.OwnedOn);
    }

    [Fact]
    public async Task AScopedCopySourceRemainsIndependentOfTheSellerOnTheSamePlatform()
    {
        using var host = new EndpointHost();
        var entries = Registry.Entries.Select(entry => entry.Id == "playstation"
            ? entry with { Rules = [.. entry.Rules, new("source", "Xbox", "windows")] } : entry).ToArray();
        var game = new GameDetails
        {
            PlatformName = "PC", LibrarySource = "Xbox", OwnedBy = new() { SteamId = ["player"] },
            Storefronts = [Link("Xbox")]
        };
        EndpointHost.Find(host.Games, game);
        var index = await CatalogAvailability.Load(host.Games.Object, new PlatformMap(entries), Region, default);
        Assert.Equal(["Microsoft Store"], index.AvailableFrom);
        Assert.Equal(["PC"], index.AvailableOn);
        Assert.Equal(["PlayStation"], index.OwnedOn);
    }

    [Fact]
    public async Task MergedTitlesUnionAvailableAndOwnedLabelsButDetailKeepsItsEdition()
    {
        using var host = new EndpointHost();
        var primary = new GameDetails
        {
            PlatformName = "PC", Platforms = new() { Windows = true }, LibrarySource = "Xbox",
            OwnedBy = new() { SteamId = ["owner"] }, Storefronts = [Link("GOG")]
        };
        var secondary = new GameDetails
        {
            Platforms = new() { Linux = true }, Storefronts = [Link("Nintendo")],
            OwnedBy = new() { SteamId = ["editor"], LibraryOwners = [] }, OwnerLinks = [new("editor", "PS5")]
        };
        var other = new GameDetails { PlatformName = "Mac", ManualOwners = [new("Guest", null)] };
        EndpointHost.Find(host.Games, primary, secondary, other);
        var index = await CatalogAvailability.Load(host.Games.Object, Registry, Region, default);
        Assert.Equal(["PC", "Mac", "PlayStation"], index.OwnedOn);
        var state = new GameMergeState();
        state.Join(secondary.Id, primary.Id, "Test", DateTime.UtcNow);
        var matching = new CatalogQuery
        {
            AvailableOn = ["obscure", "pc"], AvailableFrom = ["Nintendo"], OwnedOn = ["PlayStation", "Mac"]
        };
        Assert.Equal(primary.Id, Assert.Single(index.Matching(matching, state)));
        Assert.Empty(index.Matching(new() { OwnedOn = ["Nintendo"] }, state));
        var card = new CatalogCard { Id = primary.Id };
        index.Apply([card], state);
        Assert.Equal(["PC", "Linux", "Nintendo"], card.Availability!.Platforms);
        Assert.Equal(["GOG", "Nintendo"], card.Availability.Stores);

        var merges = host.Services.GetRequiredService<GameMerges>();
        EndpointHost.Find(host.Games, secondary);
        var detail = new GameDetailResponse(await merges.Combine(primary, state, default));
        Assert.Equal(["PC"], detail.Availability!.Platforms);
        Assert.Equal(["GOG"], detail.Availability.Stores);
        Assert.Equal(detail.Availability, detail.Editions![0].Availability);
        Assert.Equal(["Linux", "Nintendo"], detail.Editions[1].Availability!.Platforms);
        EndpointHost.Find(host.Games, primary);
        var alternate = new GameDetailResponse(await merges.Combine(secondary, state, default));
        Assert.Equal(["Linux", "Nintendo"], alternate.Availability!.Platforms);
        Assert.Equal(["Nintendo"], alternate.Availability.Stores);
        Assert.True(state.Undo(1, "Test", DateTime.UtcNow));
        Assert.Empty(index.Matching(matching, state));
    }

    [Fact]
    public async Task PublicCardsAndFeaturedLoadOnlyThePageAndReuseTheFacetIndexUntilAWrite()
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Anonymous);
        var game = new GameDetails { Appid = 42, OwnerLinks = [new("owner", "Private platform")] };
        EndpointHost.Find(host.Games, game);
        EndpointHost.Aggregate(host.Games, new CatalogCard { Id = game.Id, Appid = game.Appid });
        var page = await client.GetFromJsonAsync<JsonElement>("/api/catalog?includeTotal=false");
        Assert.Equal("Steam", page.GetProperty("items")[0].GetProperty("availability").GetProperty("stores")[0].GetString());
        Assert.DoesNotContain("Private platform", page.GetRawText());
        var read = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)read.Arguments[0]).Render(args);
        Assert.Equal(game.Id, Assert.Single(filter["_id"]["$in"].AsBsonArray).AsObjectId);
        var fields = ((FindOptions<GameDetails, GameDetails>)read.Arguments[1]).Projection.Render(args).Document;
        Assert.True(fields.Contains("providerDefaults.storefronts"));
        Assert.True(fields.Contains("excludedStoreIds"));
        Assert.False(fields.Contains("ownerLinks"));
        Assert.False(fields.Contains("manualCover"));

        var facets = await client.GetFromJsonAsync<JsonElement>("/api/catalog/filters");
        Assert.False(facets.TryGetProperty("ownedOn", out _));
        var featured = await client.GetFromJsonAsync<JsonElement>("/api/catalog/featured");
        Assert.Equal("PC", featured[0].GetProperty("availability").GetProperty("platforms")[0].GetString());
        Assert.Equal(2, host.Games.Invocations.Count(call => call.Method.Name == "FindAsync"));
        var registry = host.Services.GetRequiredService<PlatformRegistry>();
        registry.Publish(new("registry", registry.Current.Revision + 1,
            registry.Current.Entries.Select(e => e.Id == "steam" ? e with { AvailabilityGroup = "Desktop" } : e).ToArray()));
        var fresh = await client.GetFromJsonAsync<JsonElement>("/api/catalog/filters");
        Assert.Equal("Desktop", fresh.GetProperty("availableOn")[0].GetString());
        Assert.Equal(3, host.Games.Invocations.Count(call => call.Method.Name == "FindAsync"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FiltersShareTheOwnersPermissionAndKeepPublicAndPrivateFacetsSeparate(bool login)
    {
        using var host = new EndpointHost(login);
        using var guest = await host.ClientAsync(Actor.Anonymous);
        using var member = await host.ClientAsync(login ? Actor.Member : Actor.Anonymous);
        using var bot = await host.ClientAsync(Actor.Bot);
        var game = new GameDetails { Appid = 100, OwnerLinks = [new("person", "Xbox")] };
        var other = new GameDetails { Appid = 101, LibrarySource = "Xbox" };
        EndpointHost.Find(host.Games, game, other);
        foreach (var browser in new[] { guest, member, bot, guest })
        {
            var allowed = browser == member || !login && browser == guest;
            var result = await browser.GetFromJsonAsync<JsonElement>("/api/catalog/filters");
            Assert.Equal("PC", result.GetProperty("availableOn")[0].GetString());
            Assert.Equal("Steam", result.GetProperty("availableFrom")[0].GetString());
            Assert.Equal(allowed, result.TryGetProperty("ownedOn", out var values));
            if (allowed) Assert.Equal("Xbox", values[0].GetString());
            else
                foreach (var key in new[] { "ownedOn", "OWNEDON", "ownedOn[0]" })
                    Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/catalog?" + key + "=Xbox")).StatusCode);
        }
        using var response = await member.GetAsync("/api/catalog?availableOn=Other&availableOn=PC&availableFrom=Steam&ownedOn=Xbox");
        response.EnsureSuccessStatusCode();
        var query = Assert.Single(host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
        var stages = ((PipelineDefinition<GameDetails, CatalogCard>)query.Arguments[0])
            .Render(EndpointHost.RenderArgs(host.Games)).Documents;
        var ids = stages.Single(s => s.Contains("$match"))["$match"]["_id"]["$in"].AsBsonArray;
        Assert.Equal(game.Id, Assert.Single(ids).AsObjectId);
        Assert.Contains("$excludedStoreIds", stages.Single(s => s.GetValue("$set", BsonNull.Value)
            is BsonDocument set && set.Contains("offer")).ToString());
        var projection = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var fields = ((FindOptions<GameDetails, GameDetails>)projection.Arguments[1]).Projection
            .Render(EndpointHost.RenderArgs(host.Games) with { RenderForFind = true }).Document;
        Assert.True(fields.Contains("ownedBy.libraryOwners.platform"));
        Assert.True(fields.Contains("ownerLinks.platform"));
        Assert.Equal(1, fields["manualOwners"]["$slice"].AsInt32);
        Assert.Equal(1, fields["ownedBy.steamId"]["$slice"].AsInt32);
        Assert.Equal(2, host.Games.Invocations.Count(call => call.Method.Name == "CountDocumentsAsync"));
    }
}
