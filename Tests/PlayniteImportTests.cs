using System.Text;
using NerdHub.Controllers;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public sealed class PlayniteImportTests
{
    [Fact]
    public void CollectsEverySpellingBeforeSkippingOrDeduplicatingRows()
    {
        using var csv = Csv("""
            Name,Sources,Game Id,Platforms
            First,Steam,42,PC (Windows)
            Same,Steam,42,Windows
            Second,EGS,,PC
            Third,,2,Custom Console
            Fourth,Xbox,sku,PC (Windows)
            """);
        var parsed = PlayniteImportController.ReadCsv(csv);
        Assert.Equal(5, parsed.Rows);
        Assert.Equal(2, parsed.Games.Count);
        var map = new PlatformMap(PlatformSeed.Create());
        var labels = PlatformUsage.Summarize(map, parsed.Observations.Concat(parsed.Observations));
        Assert.Equal(8, labels.Length);
        Assert.Equal(2, Assert.Single(labels, l => l.Label == "PC (Windows)").Games);
        Assert.Equal("epic", Assert.Single(labels, l => l.Label == "EGS").EntryId);
        Assert.Null(Assert.Single(labels, l => l.Label == "Custom Console").EntryId);
        var edited = new PlatformMap(map.Entries.Select(e => e.Id == "epic"
            ? e with { Aliases = e.Aliases.Where(alias => alias != "EGS").ToArray() } : e).ToArray());
        Assert.Null(Assert.Single(PlatformUsage.Summarize(edited, parsed.Observations), l => l.Label == "EGS").EntryId);
        Assert.Equal("Xbox", parsed.Games.Last().Identity.Source);
        Assert.Equal("PC (Windows)", parsed.Games.Last().Platform);
    }

    [Fact]
    public async Task LabelScanAcceptsOlderExportsWithoutAnAccountOrPlaytimeAndDoesNotWriteGames()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("true"), "scanOnly" },
            { new StringContent("Name,Sources,Time Played\nUnknown,Archive,14h\n"), "file", "review.csv" }
        };
        using var result = await admin.PostAsync("/api/Games/playnite", form);
        result.EnsureSuccessStatusCode();
        Assert.Contains("\"sources\":1", await result.Content.ReadAsStringAsync());
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name is "BulkWriteAsync" or "UpdateOneAsync");
        Assert.DoesNotContain(host.Mappings.Invocations, call => call.Method.Name == "FindAsync");
    }

    [Fact]
    public void ReadsExporterColumnsAndDeduplicatesBySourceAndGameId()
    {
        using var csv = Csv("""
            Name,Sources,Game Id,Platforms
            "Title, The",Steam,00042,PC
            Same title,GOG,42,PC
            Same title,Epic,42,PC
            Duplicate,gog,42,PC
            Missing ID,GOG,,PC
            """);

        var import = PlayniteImportController.ReadCsv(csv);
        var games = import.Games;

        Assert.Equal(1, import.DuplicateRows);
        Assert.Equal(1, import.MissingIdentityRows);
        Assert.Equal(3, games.Count);
        Assert.Equal("Title, The", games[0].Name);
        Assert.Equal(42, games[0].Identity.AppId);
        Assert.Null(games[1].Identity.AppId);
        Assert.NotEqual(games[1].Identity.Key, games[2].Identity.Key);
        Assert.Equal("PC", games[1].Platform);
    }

    [Fact]
    public void ConvertsPlaytimeToMinutesAndKeepsTheLargestTotalForRepeatedIds()
    {
        using var csv = Csv("""
            Name,Sources,Game Id,Time Played
            A game,GOG,42,5401
            Duplicate,GOG,42,6000
            Another game,GOG,43,
            Unplayed game,GOG,44,0
            """);

        var import = PlayniteImportController.ReadCsv(csv);
        var games = import.Games;

        Assert.Equal(1, import.DuplicateRows);
        Assert.Equal(100, games[0].PlaytimeMinutes);
        Assert.Null(games[1].PlaytimeMinutes);
        Assert.Equal(0, games[2].PlaytimeMinutes);
    }

    [Fact]
    public void SuggestsPunctuationAndTypoMatchesWithoutMatchingDifferentSequelNumbers()
    {
        var index = new PlayniteDuplicateIndex();
        index.Add("Portal 2", "Steam", "PC", 620, null);
        index.Add("The Long Journey", "GOG", "PC", null, "gog-42");

        Assert.Equal("Portal 2", Assert.Single(index.Find("PORTAL: 2")).Name);
        Assert.Equal("The Long Journey", Assert.Single(index.Find("The Long Jorney")).Name);
        Assert.Equal("The Long Journey", Assert.Single(index.Find("The Long Jounrey")).Name);
        Assert.Empty(index.Find("Portal 3"));
        Assert.True(index.ContainsIdentity(LibraryGame.From("Steam", "620")));
    }

    [Theory]
    [InlineData("Name,Sources\nA game,GOG")]
    [InlineData("Name,Sources,Game Id\nA game,Steam,not-an-app-id")]
    [InlineData("Name,Sources,Game Id\nA game,GOG")]
    [InlineData("Name,Sources,Game Id,Time Played\nA game,GOG,42,-60")]
    public void RejectsUnusableExportsBeforeWriting(string content)
    {
        using var csv = Csv(content);
        Assert.Throws<InvalidDataException>(() => PlayniteImportController.ReadCsv(csv));
    }

    private static MemoryStream Csv(string content) => new(Encoding.UTF8.GetBytes(content));
}
