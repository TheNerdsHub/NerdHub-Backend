using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public sealed class GameMergeSuggestionTests
{
    private static readonly PlatformMap Platforms = new(PlatformSeed.Create());

    [Fact]
    public async Task ModFilterRunsBeforePagingAndOnlyProjectsReviewEvidence()
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Admin);
        var parent = new GameDetails { Name = "Orbit", Type = "game", Appid = 21 };
        var mod = new GameDetails { Name = "Low Gravity", Appid = 22, Type = "mod", FullGame = new() { AppId = 21 } };
        EndpointHost.Find(host.Games, parent, mod, Imported("Race", "Epic"), Imported("Race", "Xbox"));
        const string path = "/api/Games/merge-suggestions?pageSize=1";
        var page = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("modCount").GetInt32());
        Assert.False(page.GetProperty("items")[0].TryGetProperty("mod", out _));
        var filtered = await client.GetFromJsonAsync<JsonElement>(path + "&modsOnly=true&page=100");
        Assert.Equal(1, filtered.GetProperty("page").GetInt32());
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        var evidence = filtered.GetProperty("items")[0].GetProperty("mod");
        Assert.Equal("steam", evidence.GetProperty("evidence").GetString());
        Assert.Equal(parent.Id.ToString(), evidence.GetProperty("baseEdition").GetProperty("id").GetString());
        var read = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var options = (FindOptions<GameDetails, GameDetails>)read.Arguments[1];
        var fields = options.Projection.Render(EndpointHost.RenderArgs(host.Games)).Document!;
        foreach (var field in new[] { "type", "fullGame", "igdbId", "igdbParentId", "igdbType", "partyPlay.mod.name" })
            Assert.Equal(1, fields[field].AsInt32);
        Assert.False(fields.Contains("manualCover") || fields.Contains("shortDescription") || fields.Contains("partyPlay"));
        var partial = BsonSerializer.Deserialize<GameDetails>(BsonDocument.Parse("""{"partyPlay":{"mod":{"name":"Jump"}}}"""));
        Assert.Equal("Jump", partial.PartyPlay!.Mod!.Name);
    }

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

    [Fact]
    public void SteamParentOverridesTheNameStoreAndManualPreferenceAndTracksBothEditions()
    {
        var parent = new GameDetails { Name = "Deep Orbit", Type = "game", Appid = 21 };
        var mod = new GameDetails { Name = "Tides", Appid = 22, Type = "Mod", ManualFields = ["name"],
            FullGame = new() { AppId = 21, Name = "An earlier title" } };
        var namesake = new GameDetails { Name = mod.FullGame.Name, Appid = 23 };
        var games = new[] { mod, namesake, parent };
        var found = Assert.Single(GameMergeSuggestions.Find(games, new(), [], Platforms));
        Assert.Equal((mod.Id, parent.Id, GameMergeSuggestion.ModMatch), (found.Source.Id, found.Target.Id, found.Reason));
        Assert.Equal("steam", found.Mod!.Evidence);

        var canonical = Imported("Deep Orbit Deluxe", "Epic");
        var state = new GameMergeState { Parents = new() { [parent.Id.ToString()] = canonical.Id } };
        var group = games.Append(canonical).ToArray();
        found = Assert.Single(GameMergeSuggestions.Find(group, state, [], Platforms));
        Assert.Equal(canonical.Id, found.Target.Id);
        Assert.Equal(parent.Id, found.Mod!.BaseEdition.Id);
        Assert.Equal(mod.Id, found.Mod.Edition.Id);
        var dismissal = new GameMergeDismissal(GameMergeDismissal.Key(mod.Id, parent.Id), mod.Id, parent.Id);
        Assert.Empty(GameMergeSuggestions.Find(group, state, [dismissal], Platforms));
        state.Parents[mod.Id.ToString()] = canonical.Id;
        Assert.Empty(GameMergeSuggestions.Find(group, state, [], Platforms));
    }

    [Fact]
    public void AModWithTheSameNameAsItsParentIsNeverAnOrdinaryBulkMatch()
    {
        var game = new GameDetails { Name = "Twin Worlds", Appid = 200 };
        var mod = new GameDetails { Name = "Twin Worlds", Appid = 201, Type = "mod", FullGame = new() { AppId = 200 } };
        var found = Assert.Single(GameMergeSuggestions.Find([mod, game], new(), [], Platforms));
        Assert.Equal((mod.Id, game.Id, GameMergeSuggestion.ModMatch), (found.Source.Id, found.Target.Id, found.Reason));
    }

    [Fact]
    public void IgdbParentsUseTheirOwnIdSpaceAndMustResolveToOneEdition()
    {
        var game = new GameDetails { Name = "Valley", IgdbId = 200, IgdbType = "Main Game" };
        var other = new GameDetails { Name = "Mountains", Appid = 200 };
        var mod = new GameDetails { Name = "Flood", Type = "game", IgdbType = "Mod", IgdbId = 201, IgdbParentId = 200 };
        var found = Assert.Single(GameMergeSuggestions.Find([mod, game, other], new(), [], Platforms));
        Assert.Equal(game.Id, found.Target.Id);
        Assert.Equal(200, found.Mod!.BaseEdition.IgdbId);
        Assert.Equal("igdb", found.Mod.Evidence);
        other.IgdbId = 200;
        Assert.Empty(GameMergeSuggestions.Find([mod, game, other], new(), [], Platforms));
        mod.IgdbType = "DLC Addon";
        Assert.Empty(GameMergeSuggestions.Find([mod, game], new(), [], Platforms));
    }

    [Theory]
    [InlineData("Deep Orbit (Mod)")]
    [InlineData("Deep Orbit: Co-op Mod")]
    [InlineData("Deep Orbit Multiplayer Mod")]
    [InlineData("Jump Drive – Mod for Deep Orbit™")]
    [InlineData("Jump Drive (A Mod for Deep Orbit)")]
    public void ExplicitModTitlesMaySuggestAUniqueBaseFromTheSameSource(string name)
    {
        var parent = Imported("Deep Orbit", "Epic");
        var mod = Imported(name, "Epic");
        var found = Assert.Single(GameMergeSuggestions.Find([mod, parent], new(), [], Platforms));
        Assert.Equal((mod.Id, parent.Id, "title"), (found.Source.Id, found.Target.Id, found.Mod!.Evidence));
        var second = Imported("Deep Orbit PC", "Xbox");
        Assert.DoesNotContain(GameMergeSuggestions.Find([mod, parent, second], new(), [], Platforms),
            item => item.Mod != null);
    }

    [Fact]
    public void ModTitleKeepsTheFullBaseNameWhenItIncludesFor()
    {
        var parent = Imported("Need for Speed", "Steam");
        var mod = Imported("Effects – A Mod for Need for Speed", "Steam");
        var other = Imported("Speed", "Steam");
        var found = Assert.Single(GameMergeSuggestions.Find([mod, parent, other], new(), [], Platforms));
        Assert.Equal((mod.Id, parent.Id), (found.Source.Id, found.Target.Id));
    }

    [Fact]
    public void AnUntypedImportCanMatchAUniqueConfiguredModWithoutAModSuffix()
    {
        var parent = Imported("Deep Orbit", "Epic");
        parent.PartyPlay = new(2, 4, false, new PartyPlayMod(6, true) { Name = "Jump Drive" });
        var mod = Imported("Jump Drive", "Playnite");
        var result = Assert.Single(GameMergeSuggestions.Find([mod, parent], new(), [], Platforms));
        Assert.Equal((mod.Id, parent.Id, "partyPlay"), (result.Source.Id, result.Target.Id, result.Mod!.Evidence));
        var other = Imported("Near Orbit", "GOG");
        other.PartyPlay = parent.PartyPlay;
        Assert.Empty(GameMergeSuggestions.Find([mod, parent, other], new(), [], Platforms));
        mod.IgdbType = "Main Game";
        Assert.Empty(GameMergeSuggestions.Find([mod, parent], new(), [], Platforms));
    }

    [Fact]
    public void StrongerEvidencePreventsFallbackToANamesake()
    {
        var parent = new GameDetails { Name = "Deep Orbit", Appid = 201 };
        var mod = new GameDetails { Name = "Deep Orbit Mod", Appid = 202, Type = "mod",
            FullGame = new() { AppId = 999, Name = parent.Name } };
        Assert.Empty(GameMergeSuggestions.Find([parent, mod], new(), [], Platforms));
        mod.FullGame.AppId = 0;
        mod.Name = "Jump Drive";
        Assert.Equal("parentName", Assert.Single(GameMergeSuggestions.Find([parent, mod], new(), [], Platforms)).Mod!.Evidence);
        mod.FullGame = null;
        parent.PartyPlay = new(2, 4, false, new PartyPlayMod(6, true) { Name = "Jump Drive" });
        Assert.Equal("partyPlay", Assert.Single(GameMergeSuggestions.Find([parent, mod], new(), [], Platforms)).Mod!.Evidence);
        mod.Type = "game";
        Assert.Empty(GameMergeSuggestions.Find([parent, mod], new(), [], Platforms));
    }

    [Theory]
    [InlineData("dlc", "Orbit Mod", 22)]
    [InlineData("demo", "Orbit Mod", 22)]
    [InlineData("tool", "Orbit Mod", 22)]
    [InlineData("game", "Orbit Mod", 0)]
    [InlineData("game", "Orbit Standalone Mod", 22)]
    [InlineData("game", "Independent", 22)]
    [InlineData("mod", "Orbit Mod Tools", 22)]
    [InlineData(null, "Orbit 2 Mod", 0)]
    [InlineData(null, "Orbit Mod Support", 0)]
    public void OtherProductsAndLookalikesStaySeparate(string? type, string name, int parentId)
    {
        var parent = new GameDetails { Name = "Orbit", Appid = 22 };
        var other = new GameDetails { Name = name, Appid = 23, Type = type,
            FullGame = parentId > 0 ? new() { AppId = parentId, Name = parent.Name } : null };
        Assert.Empty(GameMergeSuggestions.Find([other, parent], new(), [], Platforms));
    }

    private static GameDetails Imported(string name, string source) =>
        new() { Name = name, LibrarySource = source, IsPlayniteImport = true };
}
