using System.Text.Json;
using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Tests;

/// <summary>
/// The API has two contracts it cannot silently break: the JSON the frontend and Discord
/// bot already consume, and the BSON element names already written in Mongo. Both were
/// captured from the pre-migration code and are pinned here.
/// </summary>
[Collection("mongo-mapping")]
public class WireContractTests
{
    /// <summary>
    /// The exact options MVC is configured with, not a hand-rolled copy — see JsonDefaults.
    /// </summary>
    private static readonly JsonSerializerOptions ResponseOptions = JsonDefaults.CreateResponseOptions();

    [Theory]
    [InlineData("The &quot;Perpetual Testing Initiative&quot;", "The \"Perpetual Testing Initiative\"")]
    [InlineData("Hide &amp; seek", "Hide & seek")]
    [InlineData("&#39;A&#39; &amp;lt;", "'A' &lt;")]
    public void SummariesDecodeOnceForDetailsAndCardsWithoutChangingStoredHtmlOrNotes(string input, string expected)
    {
        var game = new GameDetails { ShortDescription = input, DetailedDescription = input, Notes = input };
        var card = new CatalogCard { ShortDescription = input };
        var details = JsonSerializer.SerializeToElement(new GameDetailResponse(game, includeOwners: true), ResponseOptions);
        Assert.Equal(expected, details.GetProperty("shortDescription").GetString());
        Assert.Equal(expected, JsonSerializer.SerializeToElement(card, ResponseOptions).GetProperty("shortDescription").GetString());
        Assert.Equal(input, details.GetProperty("notes").GetString());
        Assert.Equal(input, details.GetProperty("detailedDescription").GetString());
        Assert.Equal(input, game.ToBsonDocument()["shortDescription"].AsString);
    }

    [Fact]
    public void ServedJsonMatchesTheContractTheFrontendConsumes()
    {
        var json = JsonSerializer.Serialize(new GameDetailResponse(ContractSnapshots.SampleGameFromFixture(), includeOwners: true), ResponseOptions);
        var actual = ContractSnapshots.JsonKeyPaths(json);
        var expected = ContractSnapshots.ReadSnapshot("json-contract.snapshot.txt");

        Assert.True(
            expected.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            "The served JSON contract changed.\n" + ContractSnapshots.Describe(expected, actual));
    }

    [Fact]
    public void PersistedBsonElementNamesAreUnchanged()
    {
        var document = ContractSnapshots.SampleGameFromFixture().ToBsonDocument();
        var actual = ContractSnapshots.BsonElementPaths(document);
        var expected = ContractSnapshots.ReadSnapshot("bson-contract.snapshot.txt");

        Assert.True(
            expected.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            "The persisted BSON contract changed — existing documents would be orphaned.\n"
            + ContractSnapshots.Describe(expected, actual));
    }

    /// <summary>
    /// A game's identity is its own ObjectId; the Steam app id is an ordinary attribute
    /// backed by a unique index, so lookups by app id resolve through that index.
    /// </summary>
    [Fact]
    public void AppIdFilterTargetsTheUniqueAppIdIndex()
    {
        var filter = MongoDB.Driver.Builders<GameDetails>.Filter.Eq(g => g.Appid, 440);
        var rendered = filter.Render(new MongoDB.Driver.RenderArgs<GameDetails>(
            MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<GameDetails>(),
            MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry));

        Assert.Equal("{ \"appid\" : 440 }", rendered.ToJson());
    }

    [Fact]
    public void IdentityIsAnObjectIdAndAppIdIsAnOrdinaryField()
    {
        var document = ContractSnapshots.SampleGameFromFixture().ToBsonDocument();

        Assert.Equal(BsonType.ObjectId, document["_id"].BsonType);
        Assert.Equal(220, document["appid"].AsInt32); // Half-Life 2, per the fixture
    }

    /// <summary>
    /// Every instance must get its own identity. A shared default would make the second
    /// insert in a batch collide on the primary key.
    /// </summary>
    [Fact]
    public void EachNewGameGetsItsOwnIdentity()
    {
        var first = new GameDetails { Appid = 220 };
        var second = new GameDetails { Appid = 440 };

        Assert.NotEqual(ObjectId.Empty, first.Id);
        Assert.NotEqual(first.Id, second.Id);
    }

    /// <summary>
    /// A game with no Steam presence is valid — this is the case the whole identity change
    /// exists to support.
    /// <para>
    /// The appid element must be <b>absent</b>, not null. The unique index on appid is
    /// sparse, and a sparse index skips missing fields but still indexes explicit nulls —
    /// so storing null here would allow only one Steam-less game to exist, and the second
    /// insert would fail with a duplicate-key error. Verified against a real server.
    /// </para>
    /// </summary>
    [Fact]
    public void AGameWithNoSteamAppIdOmitsTheFieldEntirely()
    {
        var game = new GameDetails { Appid = null, Name = "Some Epic Exclusive" };

        var document = game.ToBsonDocument();

        Assert.Equal(BsonType.ObjectId, document["_id"].BsonType);
        Assert.False(document.Contains("appid"),
            "appid must be omitted rather than null, or the sparse unique index rejects "
            + "the second game that has no Steam id.");
    }

    /// <summary>
    /// Pre-migration documents keyed by an int _id are NOT readable by this model. That is
    /// deliberate: it fails loudly at the first read instead of quietly half-working, so
    /// the collection migration cannot be skipped by accident.
    /// </summary>
    [Fact]
    public void LegacyIntKeyedDocumentsAreRejected()
    {
        var legacy = new BsonDocument
        {
            { "_id", 440 },
            { "appid", 440 },
            { "name", "Half-Life 2" }
        };

        Assert.Throws<FormatException>(() =>
            MongoDB.Bson.Serialization.BsonSerializer.Deserialize<GameDetails>(legacy));
    }

    /// <summary>Steam adds fields over time; unknown elements must not break reads.</summary>
    [Fact]
    public void UnknownElementsAreIgnored()
    {
        var document = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "appid", 440 },
            { "name", "Team Fortress 2" },
            { "someFieldSteamAddedLater", "ignored" }
        };

        var game = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<GameDetails>(document);

        Assert.Equal(440, game.Appid);
        Assert.Equal("Team Fortress 2", game.Name);
    }

    /// <summary>
    /// rtime_last_played widened from int to long for 2038. Documents already store it
    /// as Int32, so the widening has to be readable.
    /// </summary>
    [Fact]
    public void PlaytimeReadsInt32TimestampsFromExistingDocuments()
    {
        var legacy = new BsonDocument
        {
            { "playtime_forever", 1234 },
            { "rtime_last_played", 1700000000 } // Int32 in existing data
        };

        var playtime = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<UserPlaytimeData>(legacy);

        Assert.Equal(1234, playtime.PlaytimeForever);
        Assert.Equal(1700000000L, playtime.RtimeLastPlayed);
    }
}
