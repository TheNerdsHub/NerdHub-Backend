using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class BracketDrawTests
{
    [Fact]
    public void StandingsExcludeEmptySheetsAndShareTheRankOnTies()
    {
        var bracket = Draw(4);
        bracket.Winners = ["Team 1", "Team 3", null];
        var sheets = new BracketPicks[]
        {
            new() { Id = "a", DisplayName = "Alice", Winners = ["Team 1", "Team 3", null] },
            new() { Id = "b", DisplayName = "Bob", Winners = ["Team 1", "Team 3", "Team 1"] },
            new() { Id = "c", DisplayName = "Charlie", Winners = [null, null, null] },
            new() { Id = "d", Winners = [null, "Team 4", null] }
        };
        var results = BracketDraw.Score(bracket, sheets, "b");
        Assert.Equal([1, 1, 3], results.Select(row => row.Rank));
        Assert.Equal([2, 2, 0], results.Select(row => row.Points));
        Assert.Equal("Bob", Assert.Single(results, row => row.Mine).Name);
        bracket.Winners[1] = "Team 4";
        Assert.All(BracketDraw.Score(bracket, sheets, "b"), row => Assert.Equal(1, row.Rank));
    }

    private static Bracket Draw(int size) => new()
    {
        Size = size,
        Rounds = new string[BracketDraw.RoundCount(size)],
        Teams = Enumerable.Range(1, size).Select(i => $"Team {i}").ToArray(),
        Winners = new string?[size - 1]
    };

    [Fact]
    public void EverySizeFeedsAllEntrantsOnceAndAdvancesToOneFinal()
    {
        for (var size = 2; size <= 128; size++)
        {
            var bracket = Draw(size);
            var matches = BracketDraw.Matches(bracket, bracket.Winners);
            Assert.Equal(size - 1, matches.Count);
            Assert.Equal(bracket.Teams.Order(), matches.SelectMany(m => new[] { m.First, m.Second }).OfType<string>().Order());
            Assert.Equal(Enumerable.Range(1, size - 2),
                matches.SelectMany(m => new[] { m.FirstFrom, m.SecondFrom }).OfType<int>().Order());
            foreach (var match in matches)
            {
                var current = BracketDraw.Matches(bracket, bracket.Winners)[match.Number - 1];
                Assert.NotNull(current.First);
                Assert.NotNull(current.Second);
                bracket.Winners[match.Number - 1] = current.First;
            }
        }
    }

    [Fact]
    public void PicksAndResultsHaveIndependentPathsAndRejectInvalidSelections()
    {
        var bracket = Draw(4);
        string?[] picks = ["Team 1", "Team 4", "Team 4"];
        var change = new ChooseWinner(1, "Team 2", 0);
        Assert.False(BracketDraw.TryChoose(bracket, bracket.Winners, new(3, "Team 4", 0), false, out _, out _));
        Assert.False(BracketDraw.TryChoose(bracket, picks, new(1, "Team 4", 0), true, out _, out _));
        Assert.True(BracketDraw.TryChoose(bracket, picks, change, true, out var updated, out _));
        Assert.Equal("Team 4", updated.Last());
        Assert.True(BracketDraw.TryChoose(bracket, picks, change, false, out var corrected, out var cleared));
        Assert.Equal(1, cleared);
        Assert.Null(corrected.Last());
        Assert.Equal("Team 1", picks.First());
        Assert.All(bracket.Winners, Assert.Null);
    }

    [Fact]
    public void ChangingAPredictedChampionClearsOnlyItsDependentPicks()
    {
        var bracket = Draw(8);
        string?[] picks = ["Team 1", "Team 3", "Team 5", "Team 7", "Team 1", "Team 7", "Team 1"];
        Assert.True(BracketDraw.TryChoose(bracket, picks, new(1, "Team 2", 0), true, out var updated, out var cleared));
        Assert.Equal(2, cleared);
        Assert.Equal(new string?[] { "Team 2", "Team 3", "Team 5", "Team 7", null, "Team 7", null }, updated);
    }
}
