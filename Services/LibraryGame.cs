using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

internal sealed record LibraryGame(string Source, int? AppId, string? Key)
{
    public static LibraryGame From(string source, string gameId)
    {
        source = source.Trim();
        gameId = gameId.Trim();
        if (source.Length is < 1 or > 80 || gameId.Length is < 1 or > 250)
            throw new ArgumentException("Enter a source and a game ID.");

        if (source.Equals("Steam", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(gameId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId <= 0)
                throw new ArgumentException("A Steam game ID must be a positive app ID.");
            return new LibraryGame("Steam", appId, null);
        }

        var normalized = source.ToUpperInvariant();
        return new LibraryGame(source, null, FormattableString.Invariant($"{normalized.Length}:{normalized}:{gameId}"));
    }

    public FilterDefinition<GameDetails> Filter => AppId is int appId
        ? Builders<GameDetails>.Filter.Eq(game => game.Appid, appId)
        : Builders<GameDetails>.Filter.Eq(game => game.LibraryGameKey, Key);

    public static BsonDocument Literal(BsonValue value) => new("$literal", value);

    public static BsonDocument IfMissing(string field, BsonValue value) =>
        new("$ifNull", new BsonArray { "$" + field, value });

    public static BsonDocument WithOwners(IEnumerable<string> owners) =>
        new("$mergeObjects", new BsonArray
        {
            "$ownedBy",
            new BsonDocument("steamId", new BsonDocument("$setUnion", new BsonArray
            {
                IfMissing("ownedBy.steamId", new BsonArray()), new BsonArray(owners)
            }))
        });

    public static BsonDocument IsManual(string field) =>
        new("$in", new BsonArray { field, IfMissing("manualFields", new BsonArray()) });
}
