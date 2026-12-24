using MongoDB.Bson;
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
