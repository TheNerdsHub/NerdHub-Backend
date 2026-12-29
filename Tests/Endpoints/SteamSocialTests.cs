using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamSocialTests : IDisposable
{
    private readonly EndpointHost _host = new();
    private const string First = "76561198000000001";
    private const string Second = "76561198000000002";

    [Fact]
    public async Task AchievementSchemaAndPlayerProgressUseTheServerKeyAndShareTheSchemaCache()
    {
        EndpointHost.Find<GameDetails, int?>(_host.Games, 620);
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 620,
            OwnedBy = new OwnedBy { SteamId = [First, Second, "76561198000000003"], LibraryOwners = [new(First, "Steam")] },
            OwnerLinks = [new(First, "steam"), new(Second, "Steam Store"), new("76561198000000003", "Epic")]
        });
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = First, Username = "Zoe" },
            new UserMapping { SteamId = Second, Username = "Alex" });
        _host.SteamResponse = uri => uri.AbsolutePath.Contains("GetSchemaForGame") ? Json("""
            {"game":{"gameName":"Portal 2","availableGameStats":{"achievements":[
                {"name":"FIRST","displayName":"First task","hidden":0,"icon":"https://example.test/icon.png"},
                {"name":"SECRET","displayName":"A secret","hidden":1}
            ]}}}
            """) : QueryHelpers.ParseQuery(uri.Query)["steamid"] == First ? Json("""
            {"playerstats":{"success":true,"achievements":[
                {"apiname":"FIRST","achieved":1,"unlocktime":1700000000},
                {"apiname":"SECRET","achieved":0,"unlocktime":0}
            ]}}
            """) : new(HttpStatusCode.Forbidden);

        using var guest = await _host.ClientAsync(Actor.Anonymous);
        var schema = await guest.GetFromJsonAsync<SteamAchievement[]>("/api/steam/games/620/achievements");
        Assert.Collection(schema!, first => Assert.Equal("FIRST", first.Id), second => Assert.True(second.Hidden));
        using var denied = await guest.GetAsync("/api/steam/games/620/achievement-progress");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var member = await _host.ClientAsync(Actor.Member);
        var players = await member.GetFromJsonAsync<SteamAchievementProgress[]>("/api/steam/games/620/achievement-progress");
        Assert.Collection(players!, hidden =>
        {
            Assert.Equal("unavailable", hidden.Status);
            Assert.Empty(hidden.Unlocks);
        }, visible =>
        {
            Assert.Equal("synced", visible.Status);
            var achievement = Assert.Single(visible.Unlocks);
            Assert.Equal("FIRST", achievement.Id);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime, achievement.UnlockedAt);
        });

        Assert.Equal(3, _host.SteamRequests.Count);
        var filter = (FilterDefinition<UserMapping>)_host.Mappings.Invocations.Single(i => i.Method.Name == "FindAsync").Arguments[0];
        var accounts = filter.Render(EndpointHost.RenderArgs(_host.Mappings))["steamId"]["$in"].AsBsonArray;
        Assert.Equal(new BsonArray { First, Second }, accounts);
        Assert.All(_host.SteamRequests, url => Assert.Equal("fixture-key",
            QueryHelpers.ParseQuery(new Uri(url).Query)["key"].ToString()));
    }

    [Fact]
    public async Task ReviewedAliasesApplyToEditorLinksOnlyAndFollowRegistryChanges()
    {
        const string third = "76561198000000003";
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 620,
            OwnedBy = new() { SteamId = [First, Second, third], LibraryOwners = [new(First, "PC library")] },
            OwnerLinks = [new(Second, "PC library"), new(third, "Valve")]
        });
        await using var scope = _host.Services.CreateAsyncScope();
        var social = scope.ServiceProvider.GetRequiredService<SteamSocialService>();
        var registry = scope.ServiceProvider.GetRequiredService<PlatformRegistry>();
        Assert.Empty((await social.GetSteamOwnersAsync(620, default))!);

        var entries = registry.Current.Entries.Select(entry => entry.Id == "steam"
            ? entry with { Name = "Valve", Aliases = ["PC library"] } : entry).ToArray();
        registry.Publish(new PlatformDocument("registry", 2, entries));
        Assert.Equal([Second, third], Assert.IsType<string[]>(await social.GetSteamOwnersAsync(620, default)));
    }

    [Fact]
    public async Task RawSteamLinksUseTheLegacyMatchOnlyWhenNoMappingExists()
    {
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 620, OwnedBy = new() { SteamId = [First, Second], LibraryOwners = [new(First, "Steam")] },
            OwnerLinks = [new(Second, "steam")]
        });
        await using var scope = _host.Services.CreateAsyncScope();
        var social = scope.ServiceProvider.GetRequiredService<SteamSocialService>();
        var registry = scope.ServiceProvider.GetRequiredService<PlatformRegistry>();
        registry.Publish(new PlatformDocument("registry", 2, []));
        Assert.Equal([First, Second], Assert.IsType<string[]>(await social.GetSteamOwnersAsync(620, default)));
        registry.Publish(new PlatformDocument("registry", 3, [new("other", "Steam") { Source = true }]));
        Assert.Equal([First], Assert.IsType<string[]>(await social.GetSteamOwnersAsync(620, default)));
    }

    [Fact]
    public async Task OnlyTheRequestedSteamEditionContributesOwners()
    {
        GameDetails[] editions =
        [
            new() { Appid = 620, OwnerLinks = [new(First, "Steam Store")] },
            new() { Appid = 621, OwnerLinks = [new(Second, "Steam Store")] }
        ];
        _host.Games.Setup(collection => collection.FindAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<FindOptions<GameDetails, GameDetails>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<GameDetails> filter, FindOptions<GameDetails, GameDetails> _, CancellationToken _) =>
            {
                var appId = filter.Render(EndpointHost.RenderArgs(_host.Games))["appid"].AsInt32;
                return EndpointHost.Cursor(editions.Where(game => game.Appid == appId).ToArray());
            });
        await using var scope = _host.Services.CreateAsyncScope();
        var social = scope.ServiceProvider.GetRequiredService<SteamSocialService>();
        Assert.Equal([Second], Assert.IsType<string[]>(await social.GetSteamOwnersAsync(621, default)));
        Assert.Equal([First], Assert.IsType<string[]>(await social.GetSteamOwnersAsync(620, default)));
        Assert.Null(await social.GetSteamOwnersAsync(622, default));
    }

    [Fact]
    public async Task GameWithNoSteamOwnersDoesNotFetchProgressForOtherLinkedAccounts()
    {
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 620, LibrarySource = "GOG", OwnedBy = new OwnedBy { SteamId = [First] }
        });
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = Second, Username = "Alex" });
        using var member = await _host.ClientAsync(Actor.Member);
        var players = await member.GetFromJsonAsync<SteamAchievementProgress[]>("/api/steam/games/620/achievement-progress");
        Assert.Empty(players!);
        Assert.Empty(_host.SteamRequests);
    }

    [Theory]
    [InlineData("{}", "unavailable", false)]
    [InlineData("{\"items\":[]}", "synced", true)]
    [InlineData("{\"items\":[{\"appid\":620,\"priority\":7,\"date_added\":1700000000}]}", "synced", true)]
    [InlineData("{\"items\":[{\"appid\":620,\"priority\":18},{\"appid\":620,\"priority\":7}]}", "synced", true)]
    public async Task WishlistSyncOnlyReplacesItemsWhenSteamReturnsAnExplicitList(string steamPayload,
        string expectedStatus, bool replacesItems)
    {
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = First, Username = "Zoe" },
            new UserMapping { Username = "Quote contributor", DiscordId = "100000000000000004" });
        _host.SteamResponse = uri => uri.AbsolutePath.Contains("GetWishlist")
            ? Json("{\"response\":" + steamPayload + "}")
            : Json("""{"response":{"store_items":[{"appid":620,"name":"Portal 2"}]}}""");
        BsonDocument? written = null;
        _host.Wishlists.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<SteamWishlist>>(),
            It.IsAny<UpdateDefinition<SteamWishlist>>(), It.Is<UpdateOptions>(options => options.IsUpsert),
            It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<SteamWishlist>, UpdateDefinition<SteamWishlist>, UpdateOptions, CancellationToken>(
                (_, update, _, _) => written = update.Render(EndpointHost.RenderArgs(_host.Wishlists)).AsBsonDocument)
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        await using var scope = _host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<SteamSocialService>().SyncWishlistsAsync("wishlist-test", default);

        Assert.NotNull(written);
        Assert.Equal(steamPayload.Contains("620") ? 1 : 0, result.Items);
        var changes = written["$set"].AsBsonDocument;
        Assert.Equal(expectedStatus, changes["status"].AsString);
        Assert.Equal(replacesItems, changes.Contains("items"));
        if (steamPayload.Contains("620"))
        {
            var item = Assert.Single(changes["items"].AsBsonArray).AsBsonDocument;
            Assert.Equal("Portal 2", item["name"].AsString);
            Assert.Equal(7, item["priority"].AsInt32);
        }
        var request = Assert.Single(_host.SteamRequests, url => url.Contains("GetWishlist"));
        Assert.Equal(First, QueryHelpers.ParseQuery(new Uri(request).Query)["steamid"].ToString());
        Assert.Equal("fixture-key", QueryHelpers.ParseQuery(new Uri(request).Query)["key"].ToString());
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    public void Dispose() => _host.Dispose();
}
