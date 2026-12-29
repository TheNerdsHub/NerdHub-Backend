using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>All provider writes and human edits compare against the stored document inside
/// a single Mongo update. A manually cleared value is still an override. Keep a second copy
/// of a value only while overridden, so a restore never needs a live provider.</summary>
internal static class GameFieldSync
{
    internal static readonly string[] Editable =
    [
        "name", "platformName", "librarySource", "shortDescription", "detailedDescription", "aboutTheGame",
        "developers", "publishers", "releaseDate", "genres", "categories", "platforms", "pcRequirements",
        "macRequirements", "linuxRequirements", "supportedLanguages", "controllerSupport", "website",
        "storefronts", "headerImage", "portraitImage"
    ];

    internal static readonly ProjectionDefinition<GameDetails> PublicFields = DetailFields();

    internal static FilterDefinition<GameDetails> Revision(long value)
    {
        var filters = Builders<GameDetails>.Filter;
        var exact = filters.Eq(item => item.EditRevision, value);
        return value == 0 ? exact | filters.Exists(item => item.EditRevision, false) : exact;
    }

    internal static BsonDocument NextRevision() =>
        new("$add", new BsonArray { LibraryGame.IfMissing("editRevision", 0L), 1L });

    private static ProjectionDefinition<GameDetails> DetailFields()
    {
        // A computed URL needs an inclusion projection. Use mapped names (including
        // LastModifiedTime and PlaytimeByUser) and never materialize the image bytes.
        MongoMapping.Register();
        var fields = BsonClassMap.LookupClassMap(typeof(GameDetails)).AllMemberMaps
            .Where(member => member.MemberName is not (nameof(GameDetails.ManualCover) or
                nameof(GameDetails.ManualPortrait) or nameof(GameDetails.ProviderDefaults) or nameof(GameDetails.FieldSources) or
                nameof(GameDetails.ItadProducts) or nameof(GameDetails.SteamIgdbStatus) or nameof(GameDetails.SteamIgdbCandidates) or
                nameof(GameDetails.SteamIgdbCheckedAt) or nameof(GameDetails.SteamIgdbConflictAt)));
        // A corrected seller overlays the automatic links. Load only those
        // provider rows, without any of the other saved defaults.
        return new BsonDocument(fields.Select(member => new BsonElement(member.ElementName, 1)))
            { ["headerImage"] = HeaderUrl, ["providerDefaults.storefronts"] = 1 };
    }

    internal static BsonDocument When(BsonValue test, BsonValue yes, BsonValue no) =>
        new("$cond", new BsonArray { test, yes, no });

    internal static BsonDocument Empty(string field) =>
        new("$eq", new BsonArray { LibraryGame.IfMissing(field, ""), "" });

    // Older manual uploads can predate both the header URL and the override list.
    // Infer their status on the server, without reading the binary into the app.
    internal static BsonDocument HasUpload =>
        new("$eq", new BsonArray { new BsonDocument("$type", "$manualCover"), "binData" });

    internal static BsonDocument HeaderUrl => When(
        new BsonDocument("$and", new BsonArray { Empty("headerImage"), HasUpload }),
        new BsonDocument("$concat", new BsonArray
            { "/api/Games/by-id/", new BsonDocument("$toString", "$_id"), "/cover" }),
        "$headerImage");

    internal static BsonDocument ManualNames =>
        new("$setUnion", new BsonArray { LibraryGame.IfMissing("manualFields", new BsonArray()),
            When(HasUpload, new BsonArray { "headerImage" }, new BsonArray()) });

    private static BsonDocument IsManual(string field) => new("$in", new BsonArray
        { field, field == "headerImage" ? ManualNames : LibraryGame.IfMissing("manualFields", new BsonArray()) });

    internal static void Provider(BsonDocument fields, string field, BsonValue value, string provider,
        BsonValue? replace = null, BsonValue? eligible = null, string? slot = null)
    {
        var manual = IsManual(slot ?? field);
        var allowed = eligible ?? BsonBoolean.True;
        var active = new BsonDocument("$and", new BsonArray
            { allowed, new BsonDocument("$not", new BsonArray { manual }), replace ?? BsonBoolean.True });
        var shadow = new BsonDocument("$and", new BsonArray { allowed, manual });
        fields[field] = When(active, value, "$" + field);
        fields["providerDefaults." + field] = When(shadow, value, "$providerDefaults." + field);
        if (slot == null)
            fields["fieldSources." + field] = When(new BsonDocument("$or", new BsonArray { active, shadow }),
                provider, "$fieldSources." + field);
    }

    // Exact list of persistence properties that move as a unit with an editable slot.
    private static IEnumerable<string> Related(string name)
    {
        yield return name;
        if (name == "headerImage") yield return "headerArt";
        if (name == "portraitImage") yield return "portraitArt";
    }

    internal static void Overrides(BsonDocument fields, IEnumerable<string> changes, string[]? restore = null)
    {
        var edited = changes.Distinct().ToArray();
        if (edited.Length == 0 && restore is not { Length: > 0 }) return;
        foreach (var name in edited)
        {
            foreach (var field in Related(name))
                fields["providerDefaults." + field] = When(IsManual(name),
                    "$providerDefaults." + field, LibraryGame.IfMissing(field, BsonNull.Value));
        }
        BsonValue next = new BsonDocument("$setUnion", new BsonArray
            { ManualNames, new BsonArray(edited) });
        if (restore is { Length: > 0 })
        {
            foreach (var name in restore)
            {
                foreach (var field in Related(name))
                {
                    fields[field] = LibraryGame.IfMissing("providerDefaults." + field, "$$REMOVE");
                    fields["providerDefaults." + field] = "$$REMOVE";
                }
                if (name == "headerImage") fields["manualCover"] = "$$REMOVE";
                if (name == "portraitImage") fields["manualPortrait"] = "$$REMOVE";
                if (name == "storefronts") fields["excludedStoreIds"] = "$$REMOVE";
            }
            next = new BsonDocument("$setDifference", new BsonArray { next, new BsonArray(restore) });
        }
        fields["manualFields"] = next;
    }

    internal static FilterDefinition<GameDetails> CanRestore(string[]? names)
    {
        var f = Builders<GameDetails>.Filter;
        if (names is not { Length: > 0 }) return f.Empty;
        FilterDefinition<GameDetails> allowed = new BsonDocument("$expr",
            new BsonDocument("$setIsSubset", new BsonArray { new BsonArray(names), ManualNames }));
        // Some legacy store edits have no provider record yet. Clearing the
        // overrides still allows the next discovery to populate those links.
        foreach (var name in names)
            if (name != "storefronts") allowed &= f.Exists("providerDefaults." + name);
        if (names.Contains("name")) allowed &= f.Type("providerDefaults.name", BsonType.String)
            & f.Ne("providerDefaults.name", "");
        return allowed;
    }
}
