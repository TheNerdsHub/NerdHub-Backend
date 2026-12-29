using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public class GameOwnershipMergeTests
{
    private const string Alice = "76561198000000001";
    private const string Bob = "76561198000000002";

    private static GameDetails StoredGame() => new()
    {
        Appid = 220,
        OwnedBy = new() { SteamId = [Alice, Bob] },
        OwnerLinks = [new(Bob, "Epic")],
        PlaytimeByUser = new()
        {
            [Alice] = new() { PlaytimeForever = 600 },
            [Bob] = new() { PlaytimeForever = 120 }
        }
    };

    [Fact]
    public void MetadataRefreshLeavesIdentityOwnershipAndPlaytimeOutOfTheWrite()
    {
        var incoming = StoredGame();
        incoming.Name = "Updated title";
        var fields = SteamService.MetadataFields(incoming);
        Assert.Equal("Updated title", fields["name"]["$cond"][1]["$literal"].AsString);
        foreach (var local in new[] { "_id", "appid", "ownedBy", "ownerLinks", "PlaytimeByUser" })
            Assert.False(fields.Contains(local));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewAndOverriddenGamesMergeOnlyTheRequestedOwnersPlaytime(bool existing)
    {
        using var host = new EndpointHost();
        if (existing) EndpointHost.Find(host.Games, StoredGame());
        var write = Assert.Single(await Sync(host, 999, refresh: existing));
        var args = EndpointHost.RenderArgs(host.Games);
        Assert.True(write.IsUpsert);
        Assert.Equal(new BsonDocument("appid", 220), write.Filter.Render(args));
        var fields = write.Update.Render(args).AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal("Updated title", fields["name"]["$cond"][1]["$literal"].AsString);
        Assert.False(fields.Contains("_id"));
        Assert.False(fields.Contains("ownerLinks"));

        var owners = fields["ownedBy"]["$mergeObjects"];
        Assert.Equal("$ownedBy", owners[0].AsString);
        var ids = owners[1]["steamId"]["$setUnion"];
        Assert.Equal("$ownedBy.steamId", ids[0]["$ifNull"][0].AsString);
        Assert.Equal(new BsonArray { Alice }, ids[1].AsBsonArray);
        var playtime = fields["PlaytimeByUser"]["$mergeObjects"];
        Assert.Equal("$PlaytimeByUser", playtime[0].AsString);
        Assert.Equal(Alice, Assert.Single(playtime[1].AsBsonDocument.Names));
        var entry = playtime[1][Alice]["$mergeObjects"];
        Assert.Equal(999, entry[0]["$literal"]["playtime_forever"].AsInt32);
        Assert.Equal("$manualPlaytimeMinutes." + Alice, entry[1]["playtime_forever"]["$ifNull"][0].AsString);
    }

    [Fact]
    public async Task ImportAddsASteamCopyAlongsideAnEditorLinkEvenWithoutPlaytime()
    {
        using var host = new EndpointHost();
        var game = StoredGame();
        game.OwnedBy!.LibraryOwners = [new(Bob, "Steam")];
        game.OwnerLinks = [new(Alice, "Epic")];
        EndpointHost.Find(host.Games, game);

        var write = Assert.Single(await Sync(host, minutes: null));
        var fields = write.Update.Render(EndpointHost.RenderArgs(host.Games)).AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.False(write.IsUpsert);
        Assert.False(fields.Contains("PlaytimeByUser"));
        Assert.False(fields.Contains("ownerLinks"));
        var copies = fields["ownedBy"]["$mergeObjects"][1]["libraryOwners"]["$setUnion"];
        Assert.Equal("$ownedBy.libraryOwners", copies[0]["$map"]["input"]["$ifNull"][0].AsString);
        var added = Assert.Single(copies[1]["$literal"].AsBsonArray);
        Assert.Equal(new OwnerLink(Alice, "Steam").ToBsonDocument(), added.AsBsonDocument);

        game.OwnedBy.LibraryOwners.Add(new(Alice, "Steam"));
        Assert.Equal(["Epic", "Steam"], GameOwnershipMerge.Platforms([game])[Alice]);
        Assert.Empty(await Sync(host, minutes: null));
    }

    [Fact]
    public async Task ChangedPlaytimeTriggersAWriteWhileUnchangedOrManuallyOverriddenTimeDoesNot()
    {
        using var host = new EndpointHost();
        var game = StoredGame();
        EndpointHost.Find(host.Games, game);
        Assert.Empty(await Sync(host, 600));
        Assert.Single(await Sync(host, 700));
        game.ManualPlaytimeMinutes = new() { [Alice] = 600 };
        Assert.Empty(await Sync(host, 700));
    }

    [Fact]
    public async Task ImportSkipsGamesOutsideTheRequestedSelection()
    {
        using var host = new EndpointHost();
        Assert.Empty(await Sync(host, 100, selected: [440]));
        Assert.Single(host.SteamRequests);
    }

    private static async Task<List<UpdateOneModel<GameDetails>>> Sync(EndpointHost host, int? minutes,
        bool refresh = false, List<int>? selected = null)
    {
        host.SteamResponse = uri => new HttpResponseMessage
        {
            Content = uri.AbsolutePath.EndsWith("/appdetails", StringComparison.Ordinal)
                ? new StringContent("""{"220":{"success":true,"data":{"name":"Updated title","steam_appid":220}}}""")
                : JsonContent.Create(new { response = new
                    { game_count = 1, games = new[] { new { appid = 220, playtime_forever = minutes } } } })
        };
        var writes = new List<UpdateOneModel<GameDetails>>();
        host.Games.Setup(games => games.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
                It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<WriteModel<GameDetails>>, BulkWriteOptions, CancellationToken>(
                (models, _, _) => writes.AddRange(models.Cast<UpdateOneModel<GameDetails>>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, 1, 0, 0, 1, [], []));
        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SteamLibrarySync>();
        var result = await service.UpdateOwnedGamesAsync(Alice, refresh, selected, "test");
        Assert.Empty(result.FailedLibraries);
        Assert.Empty(result.FailedToFetchGameDetails);
        return writes;
    }
}
