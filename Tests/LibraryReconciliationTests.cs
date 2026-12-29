using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Models.Steam;
using NerdHub.Services;

namespace NerdHub.Tests;

public class LibraryReconciliationTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, false, false, 0)]
    [InlineData(1, true, false, 10)]
    [InlineData(2, false, false, 10)]
    [InlineData(2, false, false, 10, 10)]
    [InlineData(1, false, false, 10, 10)]
    [InlineData(2, false, true, 10, 11)]
    public void OnlyCompleteResponsesCanReportMissing(int? count, bool filtered, bool expected, params int[] games)
    {
        var payload = new SteamOwnedGamesPayload
        {
            GameCount = count, Games = games.Select(id => new SteamOwnedGame { AppId = id }).ToList()
        };
        Assert.Equal(expected, LibraryReconciliation.Complete(payload, filtered));
    }

    [Fact]
    public void SharedSteamCopiesAreIndexedOncePerLibraryOwner()
    {
        var shared = new GameDetails { Appid = 1, OwnedBy = new() { SteamId = ["a", "b", "other"] } };
        var merged = new GameDetails
        {
            Appid = 2,
            OwnedBy = new()
            {
                SteamId = ["a", "b"], LibraryOwners = [new("a", "STEAM"), new("a", null), new("b", "GOG")]
            },
            OwnerLinks = [new("b", "Steam")]
        };
        var copies = LibraryReconciliation.SteamCopies([
            shared, merged,
            new() { Appid = 3, LibrarySource = "Epic", OwnedBy = new() { SteamId = ["a"] } },
            new() { Appid = 0, OwnedBy = new() { SteamId = ["b"] } }
        ], ["a", "b", "empty"]);
        Assert.Equal([shared.Id, merged.Id], copies["a"].Keys);
        Assert.Equal([shared.Id], copies["b"].Keys);
        Assert.Empty(copies["empty"]);
        Assert.False(copies.ContainsKey("other"));
    }

    [Theory]
    [InlineData("Complete", false, false, "Complete")]
    [InlineData("Complete", false, true, "Partial")]
    [InlineData("Complete", true, false, "Partial")]
    [InlineData("Filtered", false, false, "Filtered")]
    [InlineData("Filtered", true, false, "Partial")]
    [InlineData("Partial", false, false, "Partial")]
    [InlineData("Private", false, false, "Private")]
    [InlineData("Empty", false, false, "Empty")]
    [InlineData("Failed", false, false, "Failed")]
    public void OnlyCompleteSavedLibrariesReportMissingCopies(
        string status, bool failedLookup, bool failedWrite, string expected)
    {
        var kept = ObjectId.GenerateNewId();
        var missing = ObjectId.GenerateNewId();
        var added = ObjectId.GenerateNewId();
        var ignored = ObjectId.GenerateNewId();
        var before = new Dictionary<ObjectId, int> { [kept] = 1, [missing] = 2, [ignored] = 3 };
        var after = new Dictionary<ObjectId, int>(before) { [added] = 4, [ObjectId.GenerateNewId()] = 5 };
        if (failedWrite) after.Remove(added);
        var change = LibraryReconciliation.SteamChanges(status, [1, 4, 5], before, after,
            new HashSet<int> { 3, 5 }, new HashSet<int> { failedLookup ? 1 : 99 });
        Assert.Equal(expected, change.Status);
        if (expected == "Complete") Assert.Equal(missing, Assert.Single(change.Missing));
        else Assert.Empty(change.Missing);
        if (failedWrite || status is "Failed" or "Private" or "Empty") Assert.Empty(change.Added);
        else Assert.Equal(added, Assert.Single(change.Added));
    }

    [Fact]
    public void KeepLastGoodSnapshotUntilTheCopyReturns()
    {
        var lost = ObjectId.GenerateNewId();
        var added = ObjectId.GenerateNewId();
        var now = DateTime.UtcNow;
        var full = LibraryReconciliation.Next(null, "123", "Steam", now, "Complete", [added], [lost]);
        foreach (var status in new[] { "Private", "Empty", "Partial", "Failed", "Filtered" })
        {
            var later = LibraryReconciliation.Next(full, "123", "Steam", now.AddDays(1), status, [], [added]);
            Assert.Equal(now, later.LastComplete);
            Assert.Equal(lost, Assert.Single(later.Missing));
        }
        var reviewed = full with { Kept = [lost], Missing = [] };
        var unchanged = LibraryReconciliation.Next(reviewed, "123", "Steam", now, "Complete", [], [lost]);
        Assert.Empty(unchanged.Missing);
        var returned = LibraryReconciliation.Next(unchanged, "123", "Steam", now, "Complete", [], []);
        Assert.Empty(returned.Kept);
        Assert.Empty(LibraryReconciliation.Next(null, "123", "Playnite", now, "Imported", [], [lost]).Missing);
    }
}
