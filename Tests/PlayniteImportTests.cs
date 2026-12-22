using System.Text;
using NerdHub.Controllers;

namespace NerdHub.Tests;

public sealed class PlayniteImportTests
{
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

        var (games, skipped) = PlayniteImportController.ReadCsv(csv);

        Assert.Equal(2, skipped);
        Assert.Equal(3, games.Count);
        Assert.Equal("Title, The", games[0].Name);
        Assert.Equal(42, games[0].Identity.AppId);
        Assert.Null(games[1].Identity.AppId);
        Assert.NotEqual(games[1].Identity.Key, games[2].Identity.Key);
        Assert.Equal("PC", games[1].Platform);
    }

    [Theory]
    [InlineData("Name,Sources\nA game,GOG")]
    [InlineData("Name,Sources,Game Id\nA game,Steam,not-an-app-id")]
    [InlineData("Name,Sources,Game Id\nA game,GOG")]
    public void RejectsUnusableExportsBeforeWriting(string content)
    {
        using var csv = Csv(content);
        Assert.Throws<InvalidDataException>(() => PlayniteImportController.ReadCsv(csv));
    }

    private static MemoryStream Csv(string content) => new(Encoding.UTF8.GetBytes(content));
}
