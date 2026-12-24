using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

/// <summary>
/// Regression tests for the two data-loss bugs: a details refresh used to drop playtime,
/// and an override run used to drop every owner not named in the request.
/// </summary>
public class GameOwnershipMergeTests
{
    private const string Alice = "76561198000000001";
    private const string Bob = "76561198000000002";

    private static GameDetails StoredGameOwnedByBoth() => new()
    {
        Appid = 220,
        Name = "Half-Life 2",
        OwnedBy = new OwnedBy { SteamId = [Alice, Bob] },
        PlaytimeByUser = new Dictionary<string, UserPlaytimeData>
        {
            [Alice] = new() { PlaytimeForever = 600, RtimeLastPlayed = 1700000000 },
            [Bob] = new() { PlaytimeForever = 120, RtimeLastPlayed = 1600000000 }
        }
    };

    /// <summary>Bug #2: update-game-info wiped PlaytimeByUser for every user.</summary>
    [Fact]
    public void RefreshingMetadataKeepsPlaytimeAndOwnership()
    {
        var stored = StoredGameOwnedByBoth();
        var refreshed = new GameDetails { Appid = 220, Name = "Half-Life 2 (updated)" };

        var merged = GameOwnershipMerge.PreserveLocalState(refreshed, stored);

        Assert.Equal("Half-Life 2 (updated)", merged.Name);
        Assert.Equal([Alice, Bob], merged.OwnedBy!.SteamId);
        Assert.Equal(600, merged.PlaytimeByUser![Alice].PlaytimeForever);
        Assert.Equal(120, merged.PlaytimeByUser[Bob].PlaytimeForever);
    }

    /// <summary>
    /// _id is immutable. Freshly-mapped Steam metadata arrives with a newly generated
    /// identity, so a refresh that did not carry the stored one across would be rejected
    /// by the server on replace.
    /// </summary>
    [Fact]
    public void RefreshingMetadataKeepsTheStoredIdentity()
    {
        var stored = StoredGameOwnedByBoth();
        var refreshed = new GameDetails { Appid = 220, Name = "Half-Life 2" };

        Assert.NotEqual(stored.Id, refreshed.Id); // distinct before the merge

        var merged = GameOwnershipMerge.PreserveLocalState(refreshed, stored);

        Assert.Equal(stored.Id, merged.Id);
    }

    [Fact]
    public void RefreshingAGameThatIsNotStoredYetKeepsTheFetchedData()
    {
        var refreshed = new GameDetails { Appid = 220, Name = "Half-Life 2" };

        var merged = GameOwnershipMerge.PreserveLocalState(refreshed, existing: null);

        Assert.Equal(220, merged.Appid);
        Assert.Equal("Half-Life 2", merged.Name);
    }

    /// <summary>
    /// Bug #3: an override run for Alice alone rebuilt ownedBy from scratch and erased Bob.
    /// </summary>
    [Fact]
    public void OverrideRunForOneUserDoesNotEraseOtherOwners()
    {
        var stored = StoredGameOwnedByBoth();
        var refreshed = new GameDetails { Appid = 220, Name = "Half-Life 2" };

        // Simulates the override path: fresh metadata, then apply only Alice's ownership.
        GameOwnershipMerge.PreserveLocalState(refreshed, stored);
        GameOwnershipMerge.ApplyOwnership(
            refreshed,
            appId: 220,
            ownedGamesBySteamId: new Dictionary<string, List<int>> { [Alice] = [220] },
            playtimeBySteamId: new Dictionary<string, Dictionary<int, UserPlaytimeData>>
            {
                [Alice] = new() { [220] = new UserPlaytimeData { PlaytimeForever = 999 } }
            });

        Assert.Contains(Bob, refreshed.OwnedBy!.SteamId!);
        Assert.Equal(120, refreshed.PlaytimeByUser![Bob].PlaytimeForever);
        Assert.Equal(999, refreshed.PlaytimeByUser[Alice].PlaytimeForever);
    }

    [Fact]
    public void AddsANewOwnerWithoutDisturbingExistingOnes()
    {
        var game = new GameDetails
        {
            Appid = 220,
            OwnedBy = new OwnedBy { SteamId = [Alice] },
            PlaytimeByUser = new Dictionary<string, UserPlaytimeData>
            {
                [Alice] = new() { PlaytimeForever = 600 }
            }
        };

        var changed = GameOwnershipMerge.ApplyOwnership(
            game, 220,
            new Dictionary<string, List<int>> { [Bob] = [220] },
            new Dictionary<string, Dictionary<int, UserPlaytimeData>>
            {
                [Bob] = new() { [220] = new UserPlaytimeData { PlaytimeForever = 5 } }
            });

        Assert.True(changed);
        Assert.Equal([Alice, Bob], game.OwnedBy!.SteamId);
        Assert.Equal(600, game.PlaytimeByUser![Alice].PlaytimeForever);
    }

    [Fact]
    public void SteamSyncAddsAStoreForAnExistingLinkedOwnerOnlyOnce()
    {
        var game = new GameDetails
        {
            Appid = 220,
            OwnedBy = new OwnedBy { SteamId = [Alice, Bob], LibraryOwners = [new(Alice, "Steam")] },
            OwnerLinks = [new(Bob, "Epic")]
        };
        var steam = new Dictionary<string, List<int>> { [Bob] = [220] };
        var times = new Dictionary<string, Dictionary<int, UserPlaytimeData>>();

        var refreshed = GameOwnershipMerge.PreserveLocalState(new GameDetails { Appid = 220 }, game);
        Assert.True(GameOwnershipMerge.ApplyOwnership(refreshed, 220, steam, times));
        Assert.False(GameOwnershipMerge.ApplyOwnership(refreshed, 220, steam, times));
        Assert.Equal([Alice, Bob], refreshed.OwnedBy!.SteamId);
        var platforms = GameOwnershipMerge.Platforms([refreshed]);
        Assert.Equal(["Steam"], platforms[Alice]);
        Assert.Equal(["Epic", "Steam"], platforms[Bob]);
    }

    [Fact]
    public void UsersWhoDoNotOwnTheGameAreNotAdded()
    {
        var game = new GameDetails { Appid = 220 };

        var changed = GameOwnershipMerge.ApplyOwnership(
            game, 220,
            new Dictionary<string, List<int>> { [Alice] = [440, 570] },
            new Dictionary<string, Dictionary<int, UserPlaytimeData>>());

        Assert.False(changed);
        Assert.Empty(game.OwnedBy!.SteamId!);
    }

    /// <summary>
    /// The old code flagged every game as changed on every run, rewriting the whole
    /// collection each time even when nothing had actually moved.
    /// </summary>
    [Fact]
    public void UnchangedPlaytimeIsNotReportedAsAChange()
    {
        var game = StoredGameOwnedByBoth();

        var changed = GameOwnershipMerge.ApplyOwnership(
            game, 220,
            new Dictionary<string, List<int>> { [Alice] = [220] },
            new Dictionary<string, Dictionary<int, UserPlaytimeData>>
            {
                [Alice] = new() { [220] = new UserPlaytimeData { PlaytimeForever = 600, RtimeLastPlayed = 1700000000 } }
            });

        Assert.False(changed);
    }

    [Fact]
    public void IncreasedPlaytimeIsReportedAsAChange()
    {
        var game = StoredGameOwnedByBoth();

        var changed = GameOwnershipMerge.ApplyOwnership(
            game, 220,
            new Dictionary<string, List<int>> { [Alice] = [220] },
            new Dictionary<string, Dictionary<int, UserPlaytimeData>>
            {
                [Alice] = new() { [220] = new UserPlaytimeData { PlaytimeForever = 700, RtimeLastPlayed = 1700000001 } }
            });

        Assert.True(changed);
        Assert.Equal(700, game.PlaytimeByUser![Alice].PlaytimeForever);
    }

    [Fact]
    public void HandlesGamesWithNoOwnershipRecordedYet()
    {
        var game = new GameDetails { Appid = 220, OwnedBy = null, PlaytimeByUser = null };

        var changed = GameOwnershipMerge.ApplyOwnership(
            game, 220,
            new Dictionary<string, List<int>> { [Alice] = [220] },
            new Dictionary<string, Dictionary<int, UserPlaytimeData>>
            {
                [Alice] = new() { [220] = new UserPlaytimeData { PlaytimeForever = 10 } }
            });

        Assert.True(changed);
        Assert.Equal([Alice], game.OwnedBy!.SteamId);
        Assert.Equal(10, game.PlaytimeByUser![Alice].PlaytimeForever);
    }
}
