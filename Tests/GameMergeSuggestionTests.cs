using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public sealed class GameMergeSuggestionTests
{
    private static readonly PlatformMap Platforms = new(PlatformSeed.Create());

    [Fact]
    public void FindsPlatformVariantsAndRelatedStoreNamesWithoutCombiningSequels()
    {
        var steam = new GameDetails { Name = "Battlefield 2042", Appid = 1517290 };
        var xbox = Imported("Battlefield 2042 Xbox Series X|S", "Xbox");
        var otherYear = Imported("Battlefield 2043", "Xbox");
        var airMech = new GameDetails { Name = "AirMech", Appid = 206500 };
        var arena = Imported("AirMech Arena", "Xbox");
        var remake = Imported("AirMech Remastered", "Xbox");
        var matches = GameMergeSuggestions.Find([steam, xbox, otherYear, airMech, arena, remake], new(), [], Platforms);

        Assert.Collection(matches,
            match =>
            {
                Assert.Equal(xbox.Id, match.Source.Id);
                Assert.Equal(steam.Id, match.Target.Id);
                Assert.Equal(GameMergeSuggestion.Platform, match.Reason);
            },
            match =>
            {
                Assert.Equal(arena.Id, match.Source.Id);
                Assert.Equal(airMech.Id, match.Target.Id);
                Assert.Equal(GameMergeSuggestion.Similar, match.Reason);
            });
    }

    [Fact]
    public void PrefersManualEntryAndRemembersDismissalWhenEditionJoinsAGroup()
    {
        var manual = new GameDetails { Name = "AirMech" };
        var xbox = Imported("AirMech Arena", "Xbox");
        var another = Imported("AIRMECH ARENA™", "Epic");
        var state = new GameMergeState { Parents = new() { [xbox.Id.ToString()] = manual.Id } };

        var found = Assert.Single(GameMergeSuggestions.Find([manual, xbox, another], state, [], Platforms));
        Assert.Equal(manual.Id, found.Target.Id);
        Assert.Equal(another.Id, found.Source.Id);
        Assert.Equal(GameMergeSuggestion.Exact, found.Reason);

        var dismissed = new GameMergeDismissal(GameMergeDismissal.Key(xbox.Id, another.Id), xbox.Id, another.Id);
        Assert.Empty(GameMergeSuggestions.Find([manual, xbox, another], state, [dismissed], Platforms));
    }

    private static GameDetails Imported(string name, string source) =>
        new() { Name = name, LibrarySource = source, IsPlayniteImport = true };
}
