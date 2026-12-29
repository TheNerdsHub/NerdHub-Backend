using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class GameEditorTests
{
    private static readonly PlatformMap Map = new(PlatformSeed.Create().Append(
        new PlatformEntry("amiga", "Amiga") { Platform = true, System = true }).ToArray());

    [Fact]
    public void ConfiguredSystemsRoundTripAsFlagsAndCombineWithoutEditingSiblings()
    {
        MongoMapping.Register();
        var fields = new BsonDocument();
        new GameDetailsEdit { Systems = ["linux", "amiga"] }.Metadata(fields, [], Map);
        var systems = BsonSerializer.Deserialize<Platforms>(fields["platforms"]["$literal"].AsBsonDocument);
        Assert.True(systems.Linux);
        Assert.True(systems.ToBsonDocument()["amiga"].AsBoolean);
        var sibling = new GameDetails { Platforms = systems };
        var main = new GameDetails { Platforms = new() { Windows = true } };
        GameMerges.ApplyVariants(main, [sibling]);
        var output = JsonSerializer.SerializeToElement(new GameDetailResponse(main), JsonDefaults.CreateResponseOptions());
        var supported = output.GetProperty("platforms");
        Assert.True(supported.GetProperty("amiga").GetBoolean());
        Assert.True(supported.GetProperty("windows").GetBoolean());
        Assert.False(supported.TryGetProperty("extra", out _));
        Assert.False(sibling.Platforms.Windows);
    }

    [Fact]
    public void NonSteamSelectionDoesNotBorrowTheMainSteamListingOrEditionArtwork()
    {
        var sibling = new GameDetails
        {
            Name = "Amiga release", HeaderImage = "/test.webp", PlatformName = "Amiga",
            Storefronts = [new("GOG", "42", "https://www.gog.com/game/title", 12)]
        };
        var root = new GameDetails { Name = "Main title", Appid = 3, IsFree = true, MatchedEdition = sibling };
        GameMerges.ApplyVariants(root, [sibling]);
        var result = new GameDetailResponse(GameOffers.Describe(root,
            new SteamStoreRegion(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), DateTime.UtcNow, Map));
        Assert.Equal(root.Name, result.Name);
        Assert.Equal(sibling.Id.ToString(), result.MatchedEditionId);
        Assert.Equal(sibling.HeaderImage, result.HeaderImage);
        Assert.Equal(sibling.PlatformName, result.PlatformName);
        Assert.Null(result.MatchedAppId);
        Assert.Null(result.SteamOffer);
        Assert.Null(result.BestOffer);
        Assert.Equal("GOG", Assert.Single(result.Listings!).Store.Name);
    }

    [Fact]
    public void AllSteamEditableFieldsUseAnAtomicConditionalAndOnlyManualOverridesKeepADefault()
    {
        MongoMapping.Register();
        var fields = SteamService.MetadataFields(new GameDetails
        {
            Name = "$Foo", HeaderImage = "https://cdn.steamstatic.com/app/foo.jpg",
            LibraryGameKey = "do-not-change", LibrarySource = "GOG", ManualCover = [0], ManualPortrait = [0],
            Notes = "Do not replace the notes", EditRevision = 5, IgdbId = 99
        });
        foreach (var key in GameFieldSync.Editable.Except(["platformName", "librarySource", "storefronts", "portraitImage"]))
        {
            Assert.Equal("$" + key, fields[key]["$cond"][2].AsString);
            Assert.Contains("manualFields", fields[key]["$cond"][0].ToString());
            Assert.Contains("manualFields", fields["providerDefaults." + key]["$cond"][0].ToString());
        }
        foreach (var field in new[] { "manualCover", "manualPortrait", "libraryGameKey", "librarySource",
            "notes", "igdbId", "editRevision", "partyPlay", "searchAliases", "PlaytimeByUser" })
            Assert.False(fields.Contains(field));
    }
}
