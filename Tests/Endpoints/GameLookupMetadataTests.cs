using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

[Collection("mongo-mapping")]
public sealed class GameLookupMetadataTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BotReceivesCountsAndLinkedAccountLabelsWithoutPrivateOwnerDetails(bool oidc)
    {
        const string owner = "76561198000000001";
        const string unknown = "76561198000000002";
        using var host = new EndpointHost(oidc);
        var title = new GameDetails
        {
            Appid = 42, Name = "Co-op game", OwnedBy = new() { SteamId = [owner, unknown], EpicId = "private-epic-id" },
            ManualOwners = [new("Private owner", 12)], OwnerLinks = [new(owner, "Steam")],
            PlaytimeByUser = new() { [owner] = new() { PlaytimeForever = 45 } }
        };
        EndpointHost.Find(host.Games, title);
        EndpointHost.Aggregate(host.Games, title);
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = owner, Username = "Public label" });
        using var bot = await host.ClientAsync(Actor.Bot);
        using var browser = await host.ClientAsync(oidc ? Actor.Admin : Actor.Anonymous);
        foreach (var path in new[] { "/api/game-lookup?appId=42", "/api/game-lookup?name=Co-op", "/api/game-lookup/random" })
        {
            var response = await bot.GetFromJsonAsync<JsonElement>(path);
            var game = response.GetProperty("game");
            Assert.Equal(3, game.GetProperty("ownerCount").GetInt32());
            Assert.Equal(owner, game.GetProperty("ownedBy").GetProperty("steamId")[0].GetString());
            Assert.Equal("Public label", response.GetProperty("ownerLabels").GetProperty(owner).GetString());
            Assert.DoesNotContain(unknown, response.GetRawText());
            Assert.DoesNotContain("private-epic-id", response.GetRawText());
            Assert.DoesNotContain("Private owner", response.GetRawText());
            foreach (var key in new[] { "manualOwners", "editableManualOwners", "ownerLinks", "ownerPlatforms",
                         "playtimeByUser", "lastPlayedDate", "lastPlayedDateFormatted", "totalPlaytimeMinutes", "totalPlaytimeFormatted" })
                Assert.False(game.TryGetProperty(key, out _), key);

            var original = (await browser.GetFromJsonAsync<JsonElement>(path)).GetProperty("game");
            Assert.Contains(unknown, original.GetProperty("ownedBy").GetRawText());
            Assert.Equal("Private owner", original.GetProperty("manualOwners")[0].GetProperty("name").GetString());
            Assert.Equal(45, original.GetProperty("playtimeByUser").GetProperty(owner).GetProperty("playtime_forever").GetInt32());
        }
    }

    [Fact]
    public async Task PlatformSearchDistinguishesGenerationsFromFamiliesAndPrivateCopies()
    {
        using var host = new EndpointHost();
        var map = new PlatformMap(PlatformSeed.Create());
        Storefront Link(string store, string? platform = null) =>
            Storefront.Create(map, store, platform, "123", "https://example.org/product")!;
        var match = new GameDetails
        {
            Appid = 42, IgdbPlatforms = ["PS5", "PlayStation 5", "Unknown Deck"],
            Platforms = new() { Linux = true },
            Storefronts = [Link("Xbox", "Xbox Series X|S"), Link("Nintendo")],
            ExcludedStoreIds = ["nintendo"]
        };
        var fourth = new GameDetails { PlatformName = "Sony PlayStation 4" };
        var generic = new GameDetails
        {
            ManualFields = ["storefronts"], Storefronts = [Link("PlayStation"), Link("Google Play")]
        };
        var privateCopy = new GameDetails
        {
            OwnerLinks = [new("person", "PS5")], LibrarySource = "Xbox",
            UsPrices = new(DateTime.UnixEpoch, true,
                [new(Link("PlayStation"), new() { Currency = "USD", Final = 499 }, null)])
        };
        EndpointHost.Find(host.Games, match, fourth, generic, privateCopy);
        var region = new SteamStoreRegion(new ConfigurationBuilder().Build());
        var index = await CatalogAvailability.Load(host.Games.Object, map, region, default);
        Assert.Equal([match.Id, fourth.Id, generic.Id], index.PlatformEditions(" PS "));
        Assert.Equal([match.Id], index.PlatformEditions("ps-5"));
        Assert.Equal([fourth.Id], index.PlatformEditions("PS4"));
        Assert.Equal([match.Id], index.PlatformEditions("Xbox Series X|S"));
        Assert.Equal([match.Id], index.PlatformEditions("PC"));
        Assert.Equal([match.Id], index.PlatformEditions("P.C."));
        Assert.Equal([match.Id], index.PlatformEditions("linux"));
        Assert.Equal([match.Id], index.PlatformEditions("unknown deck"));
        Assert.Equal([generic.Id], index.PlatformEditions("Android"));
        Assert.Empty(index.PlatformEditions("Windows"));
        Assert.Empty(index.PlatformEditions("Nintendo"));
        Assert.Empty(index.PlatformEditions("Steam"));
        Assert.Empty(index.PlatformEditions("not a platform"));
    }

    [Fact]
    public async Task RandomSharesThePublicAvailabilityIndexAndRespectsRegistryChanges()
    {
        using var host = new EndpointHost();
        using var bot = await host.ClientAsync(Actor.Bot);
        var game = new GameDetails
        {
            Appid = 100, IgdbId = 12, IgdbPlatforms = ["PS5"], OwnerLinks = [new("person", "Xbox")]
        };
        EndpointHost.Find(host.Games, game);
        EndpointHost.Aggregate(host.Games, game);
        const string random = "/api/game-lookup/random";
        await bot.GetFromJsonAsync<JsonElement>(random);
        await bot.GetFromJsonAsync<JsonElement>(random + "?genre=Adventure");
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filters = await bot.GetFromJsonAsync<JsonElement>("/api/catalog/filters");
        var distinctReads = host.Games.Invocations.Count(call => call.Method.Name == "DistinctAsync");
        Assert.False(filters.TryGetProperty("ownedOn", out _));
        var result = await bot.GetFromJsonAsync<JsonElement>(random + "?platform=PlayStation");
        Assert.Equal(12, result.GetProperty("game").GetProperty("igdbId").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await bot.GetAsync(random + "?platform=Xbox")).StatusCode);
        Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var registry = host.Services.GetRequiredService<PlatformRegistry>();
        registry.Publish(new("registry", registry.Current.Revision + 1, registry.Current.Entries.Select(e =>
            e.Id == "ps5" ? e with { AvailabilityGroup = "Fifth Gen" } : e).ToArray()));
        Assert.Equal(HttpStatusCode.NotFound, (await bot.GetAsync(random + "?platform=PlayStation")).StatusCode);
        var revised = await bot.GetFromJsonAsync<JsonElement>(random + "?platform=Fifth%20Gen");
        Assert.Contains("Fifth Gen", revised.GetProperty("game").GetProperty("availability")
            .GetProperty("platforms").Deserialize<string[]>()!);
        Assert.Equal(2, host.Games.Invocations.Count(call => call.Method.Name == "FindAsync"));
        Assert.Equal(distinctReads, host.Games.Invocations.Count(call => call.Method.Name == "DistinctAsync"));
    }

    [Theory]
    [InlineData("?name=port")]
    [InlineData("/random?genre=Adventure&platform=PS5")]
    [InlineData("/random?platform=PS5")]
    public async Task MatchingAnAlternateEditionKeepsItsMetadataAndGivesEachTitleOnePlace(string query)
    {
        using var host = new EndpointHost();
        using var bot = await host.ClientAsync(Actor.Bot);
        var byName = query.StartsWith('?');
        var root = new GameDetails
        {
            Name = "Desktop", Appid = 54, IgdbId = 55, PlatformName = "Windows",
            ManualOwners = [new("Root private owner", 42)]
        };
        var selected = new GameDetails
        {
            Name = "Handheld", IgdbId = 66, IgdbPlatforms = ["PlayStation 5"], ManualOwners = [new("Portable private owner", 7)],
            SearchAliases = ["Portable"], EditRevision = 7, Genres = [new() { Description = "Adventure" }]
        };
        var alternate = new GameDetails { Name = "Other", SearchAliases = ["Portable deluxe"], IgdbPlatforms = ["PS5"] };
        var state = new GameMergeState();
        state.Parents.Add(selected.Id.ToString(), root.Id);
        state.Parents.Add(alternate.Id.ToString(), root.Id);
        var merges = host.Services.GetRequiredService<IMongoClient>().GetDatabase("NH-Games")
            .GetCollection<GameMergeState>("gameMerges");
        EndpointHost.Find(Mock.Get(merges), state);
        if (byName || query.Contains("genre="))
            EndpointHost.Find<GameDetails, ObjectId>(host.Games, alternate.Id, selected.Id);
        EndpointHost.Aggregate(host.Games, selected);
        var reads = host.Games.SetupSequence(collection => collection.FindAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<FindOptions<GameDetails, GameDetails>>(), It.IsAny<CancellationToken>()));
        if (byName)
            reads.ReturnsAsync(EndpointHost.Cursor<GameDetails>([])).ReturnsAsync(EndpointHost.Cursor<GameDetails>([]));
        else
            reads.ReturnsAsync(EndpointHost.Cursor([root, selected, alternate]));
        reads.ReturnsAsync(EndpointHost.Cursor([root, alternate]));

        var lookup = await bot.GetFromJsonAsync<JsonElement>("/api/game-lookup" + query);
        Assert.Equal(["PlayStation"], lookup.GetProperty("platformLabels").Deserialize<string[]>()!);
        var game = lookup.GetProperty("game");
        Assert.Equal(2, game.GetProperty("ownerCount").GetInt32());
        Assert.DoesNotContain("private owner", lookup.GetRawText());
        Assert.False(game.TryGetProperty("editableManualOwners", out _));
        Assert.False(game.TryGetProperty("manualOwners", out _));
        Assert.Equal(root.Id.ToString(), game.GetProperty("id").GetString());
        Assert.Equal(selected.Id.ToString(), game.GetProperty("matchedEditionId").GetString());
        Assert.Equal(66, game.GetProperty("igdbId").GetInt64());
        Assert.False(game.TryGetProperty("searchAliases", out _));
        Assert.False(game.TryGetProperty("steamOffer", out _));
        Assert.Equal(["PlayStation"], game.GetProperty("availability").GetProperty("platforms").Deserialize<string[]>()!);
        var call = Assert.Single(host.Games.Invocations, item => item.Method.Name == "AggregateAsync");
        var stages = ((PipelineDefinition<GameDetails, GameDetails>)call.Arguments[0])
            .Render(EndpointHost.RenderArgs(host.Games)).Documents;
        var match = stages.Single(stage => stage.Contains("$match"))["$match"];
        Assert.Equal(alternate.Id, Assert.Single(match["_id"]["$nin"].AsBsonArray).AsObjectId);
        if (byName) Assert.Equal("port", match["$or"][1]["searchAliases"].AsBsonRegularExpression.Pattern);
        else Assert.Equal([selected.Id, alternate.Id], match["_id"]["$in"].AsBsonArray.Select(id => id.AsObjectId));
        var fields = stages.Single(stage => stage.Contains("$project"))["$project"].AsBsonDocument;
        foreach (var key in new[] { "igdbId", "igdbPlatforms", "itadId", "editRevision" }) Assert.True(fields.Contains(key));
        Assert.False(fields.Contains("searchAliases"));
    }
}
