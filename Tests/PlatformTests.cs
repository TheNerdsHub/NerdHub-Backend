using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
    public void AliasesAreScopedAndConflictsAreRejectedAfterNormalization()
    {
        var sony = new PlatformEntry("sony", "Sony") { Platform = true, Source = true, Aliases = ["PS"] };
        var pc = new PlatformEntry("pc", "PC") { Platform = true };
        var other = new PlatformEntry("other", "Different") { Source = true, Rules = [new("source", "P.S.", "pc")] };
        var map = new PlatformMap([sony, pc, other]);
        Assert.Equal("sony", map.Resolve("P-S", "platform")?.Id);
        Assert.Equal("other", map.Resolve("PS", "source", "PC")?.Id);
        Assert.Equal("sony", map.Resolve("ps", "source")?.Id);
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony, pc, other with { Aliases = ["P_S"] }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony, pc, other with { Rules = [new("source", "PS", "missing")] }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony with { Id = "$unsafe" }]));
        Assert.Throws<ArgumentException>(() => new PlatformMap([sony with { Id = "constructor" }]));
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
