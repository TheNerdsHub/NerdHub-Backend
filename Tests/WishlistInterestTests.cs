using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public sealed class WishlistInterestTests
{
    private static readonly DateTime Now = new(2026, 1, 2, 1, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task LinkedWishlistsCountOnceWithThePrimaryLabelAndOldestContributingSync()
    {
        using var host = new EndpointHost();
        var alternate = new UserMapping { SteamId = "2", PrimarySteamId = "1", Username = "Alternate" };
        EndpointHost.Find(host.Mappings,
            new UserMapping { SteamId = "1", PrimarySteamId = "1", Username = "Primary", Nickname = "Player" }, alternate);
        EndpointHost.Find(host.Wishlists,
            new SteamWishlist { SteamId = "1", Status = "synced", SyncedAt = Now, Items = [new(42, null, 1, null)] },
            new SteamWishlist { SteamId = "2", Status = "synced", SyncedAt = Now.AddDays(-2),
                Items = [new(42, "Both", 1, null), new(42, "Duplicate", 2, null), new(43, "Alt only", 3, null)] });

        using var member = await host.ClientAsync(Actor.Member);
        var deals = await member.GetFromJsonAsync<WishlistDealsPage>("/api/wishlist-deals");
        Assert.Equal(["Alt only", "Both"], deals!.Items.Select(item => item.Name));
        Assert.All(deals.Items, item =>
        {
            Assert.Equal(["Player"], item.Interested);
            Assert.Equal(Now.AddDays(-2), item.SyncedAt);
        });
        var shared = await member.GetFromJsonAsync<WishlistDealsPage>("/api/wishlist-deals?shared=true");
        Assert.Equal(0, shared!.Total);

        alternate.PrimarySteamId = null;
        var unlinked = await member.GetFromJsonAsync<WishlistDealsPage>("/api/wishlist-deals?shared=true");
        var both = Assert.Single(unlinked!.Items);
        Assert.Equal(42, both.AppId);
        Assert.Equal(["Alternate", "Player"], both.Interested);
    }

    [Fact]
    public async Task DifferentPeopleWithTheSameNicknameCountSeparatelyAndFiltersKeepGlobalStoreChoices()
    {
        using var host = new EndpointHost();
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = "1", Username = "Alice", Nickname = "Sam" },
            new UserMapping { SteamId = "2", Username = "Bert", Nickname = "Sam" });
        EndpointHost.Find(host.Wishlists,
            new SteamWishlist { SteamId = "1", Status = "synced", SyncedAt = Now, Items = Enumerable.Range(1, 27)
                .Reverse().Select(id => new SteamWishlistItem(id, id == 27 ? "Zulu" : "Alpha", id, null)).ToArray() },
            new SteamWishlist { SteamId = "2", Status = "synced", SyncedAt = null, Items = [new(27, "Zulu", 1, null)] });
        EndpointHost.Find(host.Games, new GameDetails { Appid = 1, Name = "Alpha" });

        using var member = await host.ClientAsync(Actor.Member);
        var shared = await member.GetFromJsonAsync<WishlistDealsPage>("/api/wishlist-deals?shared=true&search=%20zUlU%20");
        var game = Assert.Single(shared!.Items);
        Assert.Equal(["Sam", "Sam"], game.Interested);
        Assert.Equal(Now, game.SyncedAt);
        Assert.Contains("Steam", shared.Stores);
        var page = await member.GetFromJsonAsync<WishlistDealsPage>("/api/wishlist-deals?page=2");
        Assert.Equal(27, page!.Total);
        Assert.Equal([24, 25, 26], page.Items.Select(item => item.AppId));
    }

    [Fact]
    public async Task AlertQuerySelectsOnlySyncedAccountsWithTargetsAndProjectsEveryMatchingItem()
    {
        using var host = new EndpointHost();
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = "1", Username = "Player" });
        EndpointHost.Find(host.Wishlists, new SteamWishlist { SteamId = "1", Status = "synced",
            Items = [new(42, "Test", 1, null)] });
        using var scope = host.Services.CreateScope();
        var deals = scope.ServiceProvider.GetRequiredService<WishlistDeals>();
        Assert.Empty(await deals.Load([], default));
        Assert.Single(await deals.Load([42, 99], default));

        var read = Assert.Single(host.Wishlists.Invocations, call => call.Method.Name == "FindAsync");
        var args = EndpointHost.RenderArgs(host.Wishlists) with { RenderForFind = true };
        var filter = ((FilterDefinition<SteamWishlist>)read.Arguments[0]).Render(args);
        Assert.Equal("synced", filter["status"].AsString);
        Assert.Equal(new BsonArray { "1" }, filter["_id"]["$in"].AsBsonArray);
        var targets = new BsonArray { 42, 99 };
        Assert.Equal(targets, filter["items"]["$elemMatch"]["appId"]["$in"].AsBsonArray);
        var options = (FindOptions<SteamWishlist, SteamWishlist>)read.Arguments[1];
        var fields = options.Projection.Render(args).Document!;
        Assert.Equal(1, fields["_id"].AsInt32);
        Assert.Equal(1, fields["syncedAt"].AsInt32);
        var subset = fields["items"]["$filter"];
        Assert.Equal("$items", subset["input"].AsString);
        var condition = subset["cond"]["$in"].AsBsonArray;
        Assert.Equal("$$" + subset["as"].AsString + ".appId", condition[0].AsString);
        Assert.Equal(targets, condition[1].AsBsonArray);

        var games = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var gameOptions = (FindOptions<GameDetails, GameDetails>)games.Arguments[1];
        var gameFields = gameOptions.Projection.Render(EndpointHost.RenderArgs(host.Games)).Document!;
        foreach (var prefix in new[] { "partyPlay", "partyPlay.additionalModes" })
        {
            Assert.Equal(1, gameFields[prefix + ".minPlayers"].AsInt32);
            Assert.Equal(1, gameFields[prefix + ".maxPlayers"].AsInt32);
            Assert.Equal(1, gameFields[prefix + ".stores"].AsInt32);
        }
    }
}
