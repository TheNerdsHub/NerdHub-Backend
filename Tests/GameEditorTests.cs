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
            Notes = "Do not replace the notes", EditRevision = 5, IgdbId = 99, IgdbType = "Mod", IgdbParentId = 45,
            IgdbPlatforms = ["Nintendo Switch"], ExcludedStoreIds = ["epic"], StorefrontsCheckedAt = DateTime.UnixEpoch,
            Storefronts = [new("GOG", null, "https://www.gog.com/game/fixture", 1)]
        });
        foreach (var key in GameFieldSync.Editable.Except(["platformName", "librarySource", "storefronts", "portraitImage"]))
        {
            Assert.Equal("$" + key, fields[key]["$cond"][2].AsString);
            Assert.Contains("manualFields", fields[key]["$cond"][0].ToString());
            Assert.Contains("manualFields", fields["providerDefaults." + key]["$cond"][0].ToString());
        }
        foreach (var field in new[] { "manualCover", "manualPortrait", "libraryGameKey", "librarySource",
            "notes", "igdbId", "igdbParentId", "igdbType", "editRevision", "partyPlay", "searchAliases", "PlaytimeByUser",
            "igdbPlatforms", "excludedStoreIds", "storefrontsCheckedAt", "storefronts" })
            Assert.False(fields.Contains(field));
    }

    [Fact]
    public void IgdbMetadataRemembersModRelationshipsAndDropsStaleEvidenceWhenRelinked()
    {
        MongoMapping.Register();
        var match = JsonSerializer.Deserialize<IgdbGame>(
            """{"id":42,"name":"Mountain","game_type":{"type":"Mod"},"parent_game":7,"platforms":[{"name":"Android"}]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var fields = GameMetadataController.MetadataFields(match, DateTimeOffset.UnixEpoch, Map);
        Assert.Equal("Mod", fields["igdbType"]["$literal"].AsString);
        Assert.Equal(7, fields["igdbParentId"].AsInt64);
        Assert.Equal("Android", fields["igdbPlatforms"]["$literal"][0].AsString);
        var later = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var relink = GameMetadataController.MetadataFields(match with { Id = 7, GameType = null, Platforms = null },
            later, Map, true);
        Assert.Equal(later.UtcDateTime, relink["storefrontsCheckedAt"].ToUniversalTime());
        Assert.Empty(relink["igdbPlatforms"]["$literal"].AsBsonArray);
        Assert.Equal("$$REMOVE", relink["igdbType"].AsString);
        Assert.Equal("$$REMOVE", relink["igdbParentId"].AsString);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IgdbArtworkRecordsTheSupplyingGameForBothSlotsAndTheirRestorableDefaults(bool relink)
    {
        var match = JsonSerializer.Deserialize<IgdbGame>("""
            {"id":42,"name":"Sky","cover":{"image_id":"co123","width":600,"height":900},
             "artworks":[{"image_id":"ar123","width":920,"height":430}]}
            """, JsonSerializerOptions.Web)!;
        var fields = GameMetadataController.MetadataFields(match, DateTimeOffset.UnixEpoch, Map, relink);
        foreach (var (slot, imageId) in new[] { ("headerArt", "ar123"), ("portraitArt", "co123") })
        {
            var active = fields[slot]["$cond"][1]["$literal"].AsBsonDocument;
            Assert.Equal(active, fields["providerDefaults." + slot]["$cond"][1]["$literal"].AsBsonDocument);
            var credit = BsonSerializer.Deserialize<ImageCredit>(active);
            Assert.Equal(imageId, credit.ImageId);
            Assert.Equal(match.Id, credit.IgdbId);
            Assert.Equal(match.Id, JsonSerializer.SerializeToElement(credit, JsonSerializerOptions.Web).GetProperty("igdbId").GetInt64());
        }
    }

    [Fact]
    public void AChangedMatchDoesNotSupplyAMissingArtworkOriginOrChangePublicCredits()
    {
        var stored = new BsonDocument
        {
            { "igdbId", 42L },
            { "headerArt", new BsonDocument { { "source", "IGDB artwork" }, { "imageId", "ar123" }, { "width", 920 }, { "height", 430 } } },
            { "portraitArt", new ImageCredit("IGDB cover", "co123", 600, 900) { IgdbId = 7 }.ToBsonDocument() }
        };
        var game = BsonSerializer.Deserialize<GameDetails>(stored);
        Assert.Null(game.HeaderArt!.IgdbId);
        Assert.False(game.HeaderArt.ToBsonDocument().Contains("igdbId"));
        Assert.False(JsonSerializer.SerializeToElement(game.HeaderArt, JsonSerializerOptions.Web).TryGetProperty("igdbId", out _));
        Assert.Equal(7, game.PortraitArt!.IgdbId);
        var detail = new GameDetailResponse(game);
        Assert.Null(detail.HeaderCredit);
        Assert.Null(detail.PortraitCredit);
    }
}
