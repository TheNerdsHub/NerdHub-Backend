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

    // Match GameOwnershipMerge.LibraryLinks against the document before this $set.
    // Older copies are bare account IDs or links whose platform was left null.
    private static BsonDocument LibraryOwners
    {
        get
        {
            var source = new BsonDocument("$trim", new BsonDocument("input", IfMissing("librarySource", "")));
            // Null would keep following future label changes. An empty string records an unknown platform.
            var fallback = GameFieldSync.When(new BsonDocument("$ne", new BsonArray { source, "" }), "$librarySource",
                GameFieldSync.When(new BsonDocument("$gt", new BsonArray { "$appid", 0 }), "Steam", IfMissing("platformName", "")));
            return new BsonDocument("$map", new BsonDocument
            {
                { "input", IfMissing("ownedBy.libraryOwners", IfMissing("ownedBy.steamId", new BsonArray())) },
                { "in", new BsonDocument
                    {
                        { "steamId", new BsonDocument("$ifNull", new BsonArray { "$$this.steamId", "$$this" }) },
                        { "platform", new BsonDocument("$ifNull", new BsonArray { "$$this.platform", fallback }) }
                    }
                }
            });
        }
    }

    internal static void PreserveCopies(BsonDocument fields)
    {
        // Explicit ownership writes below already capture the original library copies.
        if (fields.Contains("ownedBy") || !(fields.Contains("librarySource") || fields.Contains("platformName")
            || fields.Contains("appid"))) return;
        fields["ownedBy"] = GameFieldSync.When(new BsonDocument("$isArray", "$ownedBy.steamId"),
            new BsonDocument("$mergeObjects", new BsonArray { "$ownedBy", new BsonDocument("libraryOwners", LibraryOwners) }),
            "$ownedBy");
    }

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
}
