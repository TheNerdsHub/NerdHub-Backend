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

    // Capture the pre-editor owners on first write. Later edits can remove a
    // manual link without dropping the same person's imported copy or playtime.
    private static BsonDocument LibraryOwners => IfMissing("ownedBy.libraryOwners",
        new BsonDocument("$map", new BsonDocument
        {
            { "input", IfMissing("ownedBy.steamId", new BsonArray()) },
            { "in", new BsonDocument
                {
                    { "steamId", "$$this" },
                    { "platform", IfMissing("librarySource", new BsonDocument("$cond", new BsonArray
                        { new BsonDocument("$gt", new BsonArray { "$appid", 0 }), "Steam", BsonNull.Value })) }
                }
            }
        }));

    public static BsonDocument WithOwners(IEnumerable<string> owners, string? platform)
    {
        var links = owners.Select(id => new OwnerLink(id, platform)).ToList();
        return Ownership(IfMissing("ownedBy.steamId", new BsonArray()), links,
            new BsonDocument("$setUnion", new BsonArray { LibraryOwners, LinkDocuments(links) }));
    }

    public static BsonDocument WithEditorLinks(List<OwnerLink> links) =>
        Ownership(IfMissing("ownedBy.libraryOwners.steamId", IfMissing("ownedBy.steamId", new BsonArray())),
            links, LibraryOwners);

    public static BsonDocument LinkDocuments(IEnumerable<OwnerLink> links) =>
        Literal(new BsonArray(links.Select(link => link.ToBsonDocument())));

    private static BsonDocument Ownership(BsonDocument existing, List<OwnerLink> links, BsonDocument libraryOwners) =>
        new("$mergeObjects", new BsonArray
        {
            "$ownedBy",
            new BsonDocument
            {
                { "steamId", new BsonDocument("$setUnion", new BsonArray
                    { existing, new BsonArray(links.Select(link => link.SteamId)) }) },
                { "libraryOwners", libraryOwners }
            }
        });

    public static BsonDocument IsManual(string field) =>
        new("$in", new BsonArray { field, IfMissing("manualFields", new BsonArray()) });
}
