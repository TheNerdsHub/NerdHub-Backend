using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class StorefrontOverlayTests
{
    private static readonly PlatformMap Map = new(PlatformSeed.Create());
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());

    [Fact]
    public void TheNativeDestinationSurvivesAnEmptyRegistryAndDoesNotCountAsAnExtraStore()
    {
        var steam = new Storefront("Steam", "550", "https://store.steampowered.com/app/550", 10) { StoreId = "steam" };
        var game = new GameDetails { Appid = 550, Storefronts = [steam] };
        Assert.True(StorePrices.MissingLinks(game, Map));
        var detail = GameOffers.Describe(game, Region, DateTime.UnixEpoch, new PlatformMap([]));
        var listing = Assert.Single(detail.Listings!);
        Assert.Equal("Steam", listing.Store.Source);
        Assert.Equal(steam.Url, listing.Store.Url);
        Assert.Equal("steam", listing.Store.StoreId);
        Assert.False(StorePrices.MissingLinks(new GameDetails { Storefronts = [steam] }, Map));
        game.Storefronts = [steam, new Storefront("GOG", null, "https://www.gog.com/game/example", 20)];
        Assert.False(StorePrices.MissingLinks(game, Map));
    }

    private static BsonDocument Defaults(params Storefront[] links)
    {
        MongoMapping.Register();
        return new("storefronts", new BsonArray(links.Select(link => link.ToBsonDocument())));
    }

    [Fact]
    public void AnExistingCorrectionWinsForJustThatSellerAndAutomaticRowsKeepRefreshing()
    {
        var corrected = new Storefront("GOG.com", null, "https://www.gog.com/game/corrected", 3);
        var provider = new Storefront("GOG", "234", "https://www.gog.com/game/provider", 1);
        var xbox = new Storefront("Xbox", null, "https://www.xbox.com/games/test", 1);
        var game = new GameDetails
        {
            PlatformName = "PC", ManualFields = ["storefronts"], Storefronts = [corrected],
            ProviderDefaults = Defaults(provider, provider with { ProductId = "789" }, xbox)
        };
        var links = Storefront.ForEdition(game, Map)!;
        Assert.Equal(["gog", "microsoft"], links.Select(row => row.StoreId));
        Assert.Equal(["Manual", "IGDB"], links.Select(row => row.Source));
        Assert.Equal(corrected.Url, links[0].Url);
        Assert.Null(links[0].ProductId);
        Assert.Equal(3, Storefront.ProviderLinks(game)!.Length);
        Assert.Same(corrected, Assert.Single(game.Storefronts));
        Assert.False(links[0].ToBsonDocument().Contains("source"));

        var updated = xbox with { Url = "https://www.xbox.com/games/new-product" };
        game.ProviderDefaults = Defaults(updated, new("PlayStation", null, "https://store.playstation.com/game", 101));
        var refreshed = Storefront.ForEdition(game, Map)!;
        Assert.Equal(["gog", "microsoft", "playstation"], refreshed.Select(row => row.StoreId));
        Assert.Equal(updated.Url, refreshed[1].Url);
        Assert.Equal(corrected.Url, refreshed[0].Url);
    }

    [Fact]
    public async Task ChangingAnotherStoreCanKeepAnExistingRetiredLinkButCannotAddOrChangeOne()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var registry = host.Services.GetRequiredService<PlatformRegistry>();
        registry.Publish(new PlatformDocument("registry", 2, Map.Entries.Select(store => store.Id == "gog"
            ? store with { Retired = true, StoreLabel = "GOG Archive" } : store).ToArray()));
        const string url = "https://www.gog.com/game/reference";
        var original = Storefront.Create(Map, "GOG.com", null, null, url)!;
        var game = new GameDetails
        {
            EditRevision = 7, ManualFields = ["storefronts"], Storefronts = [original],
            ProviderDefaults = Defaults(new Storefront("Nintendo", null, "https://nintendo.com/games/new", 4))
        };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var path = "/api/Games/by-id/" + game.Id + "/details";
        var edit = new GameDetailsEdit
        {
            ExpectedRevision = 7, ExcludedStoreIds = ["nintendo"],
            Storefronts = [new("GOG Archive", url), new("Xbox", "https://xbox.com/games/corrected")]
        };
        using var response = await admin.PostAsJsonAsync(path, edit);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(args);
        Assert.Equal(game.Id, filter["_id"].AsObjectId);
        Assert.Equal(game.EditRevision, filter["editRevision"].ToInt64());
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(args).AsBsonArray[0]["$set"];
        Assert.Equal(original.ToBsonDocument(), fields["storefronts"]["$literal"][0].AsBsonDocument);
        Assert.Equal("xbox", fields["storefronts"]["$literal"][1]["storeId"].AsString);
        Assert.Equal("nintendo", fields["excludedStoreIds"]["$literal"][0].AsString);

        edit.ExpectedRevision--;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path, edit)).StatusCode);
        edit.ExpectedRevision++;
        edit.Storefronts[0] = new("GOG", "https://www.gog.com/game/changed");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path, edit)).StatusCode);
        edit.Storefronts[0] = new("GOG", url);
        game.ManualFields = [];
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path, edit)).StatusCode);
        Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
    }

    [Fact]
    public void LegacyClearAllIsPreservedUntilAnEditorChoosesPerStoreExclusions()
    {
        var game = new GameDetails
        {
            ManualFields = ["storefronts"], Storefronts = [],
            ProviderDefaults = Defaults(new("GOG", "345", "https://gog.com/game/test", 2),
                new("Google Play", "app.test", "https://play.google.com/store/apps/details?id=app.test", 300))
        };
        Assert.True(Storefront.Cleared(game));
        Assert.Empty(Storefront.ForEdition(game, Map)!);
        game.ExcludedStoreIds = ["gog"];
        Assert.False(Storefront.Cleared(game));
        Assert.Equal("googleplay", Assert.Single(Storefront.ForEdition(game, Map)!).StoreId);
        game.ExcludedStoreIds = [];
        Assert.Equal(2, Storefront.ForEdition(game, Map)!.Length);
    }

    [Fact]
    public async Task LegacyDefaultsAreVisibleToTheEditorWithTheSameSellerAsAfterRestoring()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        const string site = "https://www.xbox.com/games/test";
        var game = new GameDetails
        {
            PlatformName = "PC", ManualFields = ["storefronts"], Storefronts = [],
            ProviderDefaults = Defaults(new Storefront("Xbox", null, site, 1))
        };
        EndpointHost.Aggregate(host.Games, game);
        var path = "/api/Games/by-id/" + game.Id;
        var editor = await admin.GetFromJsonAsync<JsonElement>(path + "/editor");
        Assert.True(editor.GetProperty("storeLinksCleared").GetBoolean());
        Assert.Equal("microsoft", editor.GetProperty("excludedStoreIds")[0].GetString());
        Assert.Empty(editor.GetProperty("edition").GetProperty("storefronts").EnumerateArray());
        var hidden = editor.GetProperty("defaults").GetProperty("storefronts")[0];
        Assert.Equal("microsoft", hidden.GetProperty("storeId").GetString());
        Assert.Equal("IGDB", hidden.GetProperty("source").GetString());
        Assert.Equal(site, hidden.GetProperty("url").GetString());
        EndpointHost.Find(host.Games, game);
        using var visitor = await host.ClientAsync(Actor.Anonymous);
        var detail = await visitor.GetStringAsync(path);
        Assert.DoesNotContain(site, detail);
        Assert.DoesNotContain("excludedStoreIds", detail);
    }

    [Fact]
    public void ADiscoveryBetweenOpeningAndSavingTheEditorKeepsNewProductsAndHonorsOldExclusions()
    {
        var old = new Storefront("Xbox", null, "https://xbox.com/games/old", 1);
        var game = new GameDetails
        {
            PlatformName = "PC", ManualFields = ["storefronts"], Storefronts = [],
            ProviderDefaults = Defaults(old), ExcludedStoreIds = ["microsoft"]
        };
        var hidden = new Storefront("Microsoft Store", "345", "https://microsoft.com/p/updated", 3);
        var newLink = new Storefront("Nintendo", "789", "https://nintendo.com/games/new", 4);
        Assert.Empty(Storefront.ForEdition(game, Map)!);
        Assert.Equal("nintendo", Assert.Single(Storefront.ForEdition(game, Map, [hidden, newLink])!).StoreId);
        Assert.Equal(old, Assert.Single(Storefront.ProviderLinks(game)!));
        game.ProviderDefaults = Defaults(hidden, newLink);
        var fields = new BsonDocument();
        var manual = new List<string>();
        new GameDetailsEdit
        {
            Storefronts = [new("Xbox", "https://xbox.com/games/console")], ExcludedStoreIds = ["microsoft"]
        }.Metadata(fields, manual, Map);
        GameFieldSync.Overrides(fields, manual);
        Assert.Equal("$providerDefaults.storefronts", fields["providerDefaults.storefronts"]["$cond"][1].AsString);
        game.Storefronts = [new("Xbox", null, "https://xbox.com/games/console", 1)];
        Assert.Equal(["xbox", "nintendo"], Storefront.ForEdition(game, Map)!.Select(row => row.StoreId));
    }

    [Fact]
    public void AWebsiteReplacesALinklessRowOnlyForDisplay()
    {
        var product = new Storefront("Microsoft Store", "ID-123", null, 1);
        var site = new Storefront("Xbox", null, "https://xbox.com/games/product", 2);
        var game = new GameDetails { PlatformName = "PC", Storefronts = [product, site] };
        Assert.Equal(site.Url, Assert.Single(Storefront.ForEdition(game, Map)!).Url);
        Assert.Equal(product.ProductId, Storefront.ProviderLinks(game)![0].ProductId);
    }

    [Fact]
    public void SuppressedProductsDoNotReappearAsOffersOrLeakSavedDefaults()
    {
        var product = new Storefront("GOG.com", "123", "https://www.gog.com/game/hidden", 2);
        var game = new GameDetails
        {
            Appid = 550, ManualFields = ["storefronts"], Storefronts = [], ExcludedStoreIds = ["gog", "steam"],
            ProviderDefaults = Defaults(product),
            UsPrices = new(DateTime.UnixEpoch, false, [new(product, new() { Currency = "USD", Final = 5 }, null)])
        };
        Assert.Equal("Steam", Assert.Single(GameOffers.Observations(game, Region, DateTime.UnixEpoch, Map)).Store);
        var detail = GameOffers.Describe(game, Region, DateTime.UnixEpoch, Map);
        Assert.Null(detail.BestOffer);
        Assert.Empty(detail.UsPrices!.Offers);
        Assert.Equal("Steam", Assert.Single(detail.Listings!).Store.Source);
        var json = JsonSerializer.Serialize(new GameDetailResponse(detail), JsonDefaults.CreateResponseOptions());
        Assert.DoesNotContain("hidden", json);
        Assert.DoesNotContain("excludedStoreIds", json);
        Assert.DoesNotContain("providerDefaults", json);
        Assert.Equal(product, Assert.Single(Storefront.ProviderLinks(game)!));
    }

    [Fact]
    public void CorrectingOneStoreDoesNotPinAnotherStoresActivePriceDestination()
    {
        var game = new GameDetails
        {
            ManualFields = ["storefronts"],
            Storefronts = [new("Xbox", null, "https://www.xbox.com/games/corrected", 1)],
            ProviderDefaults = Defaults(new Storefront("GOG", "345", "https://gog.com/game/test", 2)),
            UsPrices = new(DateTime.UnixEpoch, false,
                [new(new("GOG", null, "https://isthereanydeal.com/link/deal", 2), new() { Currency = "USD", Final = 5 }, null)])
        };
        var detail = GameOffers.Describe(game, Region, DateTime.UnixEpoch, Map);
        Assert.Equal("https://isthereanydeal.com/link/deal", detail.BestOffer!.Url);
        Assert.Equal(["IsThereAnyDeal", "Manual"], detail.Listings!.Select(row => row.Store.Source));
        Assert.Equal(["IGDB", "Manual"], Storefront.ForEdition(game, Map)!.Select(row => row.Source));
    }

    [Fact]
    public void ExclusionsAreValidatedTogetherWithManualLinksAndRemovedOnRestore()
    {
        var fields = new BsonDocument();
        var manual = new List<string>();
        var edit = new GameDetailsEdit
        {
            Storefronts = [new("GOG.com", "https://gog.com/game/test")], ExcludedStoreIds = ["nintendo"]
        };
        edit.Metadata(fields, manual, Map);
        GameFieldSync.Overrides(fields, manual);
        Assert.Equal(["storefronts"], manual);
        Assert.Equal("nintendo", fields["excludedStoreIds"]["$literal"][0].AsString);
        Assert.Equal("gog", fields["storefronts"]["$literal"][0]["storeId"].AsString);
        Assert.True(fields.Contains("providerDefaults.storefronts"));
        var restore = new BsonDocument();
        GameFieldSync.Overrides(restore, [], ["storefronts"]);
        Assert.Equal("$$REMOVE", restore["excludedStoreIds"].AsString);
        Assert.Equal("$$REMOVE", restore["providerDefaults.storefronts"].AsString);
        foreach (string[] invalid in new string[][] { ["gog"], ["missing"], ["windows"], ["xbox", "xbox"] })
        {
            edit.ExcludedStoreIds = invalid;
            Assert.Throws<InvalidDataException>(() => edit.Metadata(new(), [], Map));
        }
        edit.Storefronts = null;
        Assert.Throws<InvalidDataException>(() => edit.Metadata(new(), [], Map));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<StoreLinkEdit>(
            """{"name":"GOG","url":"https://gog.com/game/test","productId":"999"}""", JsonSerializerOptions.Web));
    }
}
