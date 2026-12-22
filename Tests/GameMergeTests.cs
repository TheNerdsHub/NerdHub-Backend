using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public sealed class GameMergeTests
{
    [Fact]
    public void CombiningEditionsKeepsPlaytimeWithTheAccountThatRecordedIt()
    {
        const string first = "76561198000000001";
        const string second = "76561198000000002";
        var primary = new GameDetails
        {
            Name = "AirMech",
            Appid = 123,
            OwnedBy = new OwnedBy { SteamId = [first] },
            PlaytimeByUser = new() { [first] = new() { PlaytimeForever = 15, RtimeLastPlayed = 100 } },
            ManualOwners = [new("Local player", 5)]
        };
        var xbox = new GameDetails
        {
            Name = "AirMech Arena",
            PlatformName = "Xbox",
            OwnedBy = new OwnedBy { SteamId = [first, second] },
            PlaytimeByUser = new()
            {
                [first] = new() { PlaytimeForever = 25, RtimeLastPlayed = 200 },
                [second] = new() { PlaytimeForever = 80, RtimeLastPlayed = 150 }
            },
            ManualOwners = [new("local player", 10), new("Untracked", null)]
        };

        GameMerges.ApplyVariants(primary, [xbox]);

        Assert.Equal("AirMech", primary.Name);
        Assert.Equal(123, primary.Appid);
        Assert.Equal([first, second], primary.OwnedBy!.SteamId);
        Assert.Equal(40, primary.PlaytimeByUser![first].PlaytimeForever);
        Assert.Equal(200, primary.PlaytimeByUser[first].RtimeLastPlayed);
        Assert.Equal(80, primary.PlaytimeByUser[second].PlaytimeForever);
        Assert.Equal(135, primary.TotalPlaytimeMinutes);
        Assert.Equal([primary.Id, xbox.Id], primary.Editions!.Select(edition => edition.Id));
        Assert.Equal(25, xbox.PlaytimeByUser![first].PlaytimeForever);
    }
}
