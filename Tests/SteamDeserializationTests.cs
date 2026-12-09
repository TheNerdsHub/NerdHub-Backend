using System.Text.Json;
using NerdHub.Models.Steam;

namespace NerdHub.Tests;

/// <summary>
/// Steam's payloads are not internally consistent about scalar types. Newtonsoft coerced
/// these silently; System.Text.Json does not, so the coercions are explicit and tested.
/// </summary>
public class SteamDeserializationTests
{
    private static readonly JsonSerializerOptions Options = ContractSnapshots.SteamOptions;

    [Fact]
    public void ParsesTheRealAppDetailsFixture()
    {
        var raw = ContractSnapshots.ReadFixture("appdetails.json");
        var envelopes = JsonSerializer.Deserialize<Dictionary<string, SteamAppDetailsEnvelope>>(raw, Options)!;

        var app = Assert.Single(envelopes).Value;
        Assert.True(app.Success);
        Assert.Equal(220, app.Data!.SteamAppId);
        Assert.Equal("Half-Life 2", app.Data.Name);
    }

    [Fact]
    public void ParsesTheRealOwnedGamesFixture()
    {
        var raw = ContractSnapshots.ReadFixture("ownedgames.json");
        var response = JsonSerializer.Deserialize<SteamOwnedGamesResponse>(raw, Options)!;

        Assert.Equal(467, response.Response!.GameCount);
        Assert.Equal(467, response.Response.Games.Count);
        Assert.All(response.Response.Games, g => Assert.NotNull(g.AppId));
    }

    /// <summary>
    /// categories[].id is a number, genres[].id is a string — in the same document.
    /// Both must land as strings, because that is what the API has always served.
    /// </summary>
    [Theory]
    [InlineData("""{"id": 2, "description": "Single-player"}""", "2")]
    [InlineData("""{"id": "2", "description": "Single-player"}""", "2")]
    public void CoercesCategoryIdFromEitherJsonType(string json, string expected)
    {
        var category = JsonSerializer.Deserialize<SteamCategory>(json, Options)!;
        Assert.Equal(expected, category.Id);
    }

    [Fact]
    public void CoercesNumericRequiredAgeToString()
    {
        var app = JsonSerializer.Deserialize<SteamAppDetails>("""{"required_age": 0}""", Options)!;
        Assert.Equal("0", app.RequiredAge);
    }

    [Fact]
    public void CoercesNumericContentDescriptorIdsToStrings()
    {
        var descriptors = JsonSerializer.Deserialize<SteamContentDescriptors>(
            """{"ids": [2, 5], "notes": "note"}""", Options)!;

        Assert.Equal(["2", "5"], descriptors.Ids);
    }

    /// <summary>Steam sends this as the string "false", not a JSON boolean.</summary>
    [Theory]
    [InlineData("\"false\"", false)]
    [InlineData("\"true\"", true)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void CoercesStringBooleans(string literal, bool expected)
    {
        var group = JsonSerializer.Deserialize<SteamPackageGroup>(
            $$"""{"is_recurring_subscription": {{literal}}}""", Options)!;

        Assert.Equal(expected, group.IsRecurringSubscription);
    }

    /// <summary>
    /// Steam sends an empty array instead of an object when a platform is unsupported.
    /// </summary>
    [Fact]
    public void TreatsArrayShapedRequirementsAsAbsent()
    {
        var app = JsonSerializer.Deserialize<SteamAppDetails>(
            """{"pc_requirements": {"minimum": "Windows"}, "mac_requirements": []}""", Options)!;

        Assert.Equal("Windows", app.PcRequirements!.Minimum);
        Assert.Null(app.MacRequirements);
    }

    [Fact]
    public void MapsSteamPayloadOntoTheDomainModel()
    {
        var game = ContractSnapshots.SampleGameFromFixture();

        Assert.Equal(220, game.Appid);
        Assert.Equal("Half-Life 2", game.Name);
        Assert.Equal("2", game.Categories![0].CategoryId);
        Assert.Equal("1", game.Genres![0].GenreId);
        Assert.NotNull(game.Screenshots![0].PathThumbnail);
        Assert.False(game.PackageGroups![0].IsRecurringSubscription);
        Assert.Equal("0", game.PackageGroups[0].DisplayType);
        Assert.Equal(999m, game.PriceOverview!.Initial);
    }
}
