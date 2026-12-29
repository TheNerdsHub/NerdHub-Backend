using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed partial class GameMerges(IMongoClient client, SteamStoreRegion region, TimeProvider clock, PlatformRegistry platforms)
{
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly IMongoCollection<GameMergeState> _state =
        client.GetDatabase("NH-Games").GetCollection<GameMergeState>("gameMerges");
    private static readonly ProjectionDefinition<GameDetails> WithoutCover =
        GameFieldSync.PublicFields;
    private readonly SemaphoreSlim _mutations = new(1);

    internal async Task<GameMergeState> Read(CancellationToken token) =>
        await _state.Find(state => state.Id == "catalog")
            .Project<GameMergeState>(Builders<GameMergeState>.Projection.Exclude(state => state.History))
            .FirstOrDefaultAsync(token) ?? new GameMergeState();

    internal async Task<MergeResult> Merge(ObjectId source, ObjectId target, CancellationToken token,
        string actor = "Metadata review", long? expectedRevision = null)
    {
        await _mutations.WaitAsync(token);
        try { return await SaveMerge(source, target, actor, expectedRevision, token); }
        finally { _mutations.Release(); }
    }

    internal async Task<MergeResult> Edit(ObjectId id, FilterDefinition<GameDetails> expected,
        UpdateDefinition<GameDetails> update, CancellationToken token, ObjectId? expectedRoot = null,
        IEnumerable<string>? compatibleEditions = null)
    {
        await _mutations.WaitAsync(token);
        try
        {
            // Without an explicit root callers can only edit the title. Edition-specific
            // edits must still refer to the same merged title at commit time.
            var state = await Read(token);
            var root = state.Root(id);
            if (root != (expectedRoot ?? id) || compatibleEditions?.Any(key =>
                    !ObjectId.TryParse(key, out var edition) || state.Root(edition) != root) == true)
                return MergeResult.Stale;
            var byId = Builders<GameDetails>.Filter.Eq(game => game.Id, id);
            var saved = await _games.UpdateOneAsync(byId & expected, update, cancellationToken: token);
            if (saved.MatchedCount == 1) return MergeResult.Saved;
            return await _games.CountDocumentsAsync(byId, cancellationToken: token) == 0
                ? MergeResult.Missing : MergeResult.Stale;
        }
        finally { _mutations.Release(); }
    }

    internal async Task<MergeResult> Delete(FilterDefinition<GameDetails> filter, CancellationToken token)
    {
        await _mutations.WaitAsync(token);
        try
        {
            var state = await Read(token);
            if (state.Parents.Count > 0)
            {
                var candidates = state.Parents.Keys.Select(ObjectId.Parse).Concat(state.Parents.Values).Distinct();
                var member = Builders<GameDetails>.Filter.In(game => game.Id, candidates);
                if (await _games.Find(filter & member).AnyAsync(token)) return MergeResult.Stale;
                filter &= !member;
            }
            var deleted = await _games.DeleteOneAsync(filter, token);
            return deleted.DeletedCount == 1 ? MergeResult.Saved : MergeResult.Missing;
        }
        finally { _mutations.Release(); }
    }

    private async Task<MergeResult> SaveMerge(ObjectId source, ObjectId target, string actor, long? expectedRevision, CancellationToken token)
    {
        while (true)
        {
            var state = await ReadHistory(token);
            if (expectedRevision.HasValue && state.Revision != expectedRevision) return MergeResult.Stale;
            if (state.Root(source) == target && state.Root(target) == target) return MergeResult.Saved;
            if (state.Root(source) != source || state.Root(target) != target) return MergeResult.Stale;

            var ids = new[] { source, target };
            var filter = Builders<GameDetails>.Filter.In(game => game.Id, ids);
            if (await _games.CountDocumentsAsync(filter, cancellationToken: token) != ids.Length)
                return MergeResult.Missing;

            var before = state.Revision;
            state.Join(source, target, actor, clock.GetUtcNow().UtcDateTime);

            // One compare-and-swap commits the whole group. Imports continue to update
            // individual variants, so merges never move or copy a store's identity.
            try
            {
                var saved = await _state.ReplaceOneAsync(item => item.Id == state.Id && item.Revision == before,
                    state, new ReplaceOptions { IsUpsert = before == 0 }, token);
                if (saved.MatchedCount == 1 || saved.UpsertedId is not null) return MergeResult.Saved;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another request created the registry. Recheck both roots.
            }
        }
    }

    // Sort and page ordinary games together with one row per merged title.
    // Only games in a merge participate in the grouping step.
    internal IAggregateFluent<GameDetails> Catalog(GameMergeState state, HashSet<ObjectId>? matchedGroups = null,
        int? selectedAppId = null, bool includePlaytime = false)
    {
        var rows = _games.Aggregate();
        if (state.Parents.Count == 0) return rows;

        var members = state.Parents.Select(pair => (Id: ObjectId.Parse(pair.Key), Root: pair.Value)).ToArray();
        var allIds = members.Select(pair => pair.Id).Concat(members.Select(pair => pair.Root).Distinct());
        rows = rows.Match(Builders<GameDetails>.Filter.Nin(game => game.Id, allIds));
        var aliases = matchedGroups is null ? members : members.Where(pair => matchedGroups.Contains(pair.Root)).ToArray();
        if (aliases.Length == 0) return rows;

        return rows.AppendStage<GameDetails>(new BsonDocument("$unionWith", new BsonDocument
        {
            { "coll", "games" }, { "pipeline", MergedTitles(aliases, selectedAppId, includePlaytime) }
        }));
    }

    internal static BsonDocument EditionPlaytime() => BsonDocument.Parse("""
        { "$add": [
            { "$sum": { "$map": {
                "input": { "$objectToArray": { "$ifNull": ["$PlaytimeByUser", {}] } },
                "in": "$$this.v.playtime_forever"
            } } },
            { "$sum": "$manualOwners.playtimeMinutes" }
        ] }
        """);

    private static BsonArray MergedTitles((ObjectId Id, ObjectId Root)[] aliases, int? selectedAppId, bool includePlaytime)
    {
        // The first array indexes each edition, the second gives its canonical title.
        // Group projected copies in one indexed read, including matches on alias names.
        var group = aliases.Concat(aliases.Select(pair => pair.Root).Distinct().Select(id => (Id: id, Root: id))).ToArray();
        var ids = new BsonArray(group.Select(member => member.Id));
        var roots = new BsonArray(group.Select(member => member.Root));
        var rootId = new BsonDocument("$arrayElemAt", new BsonArray
        {
            roots, new BsonDocument("$indexOfArray", new BsonArray { ids, "$_id" })
        });

        // Keep cover data, long descriptions and history out of the accumulator. Discord
        // resolves a selected group against the original edition before display.
        static BsonDocument Fields(params string[] keys) =>
            new(keys.Select(key => new BsonElement(key, "$" + key)));

        var primary = Fields("_id", "appid", "name", "shortDescription", "headerImage", "platformName",
            "librarySource", "ownedBy", "manualOwners", "genres", "categories", "platforms", "partyPlay",
            "editRevision", "LastModifiedTime", "priceOverview", "priceObservation", "isFree", "usPrices", "excludedStoreIds");
        primary["headerImage"] = GameFieldSync.HeaderUrl;
        var secondary = Fields("_id", "appid", "name", "manualOwners", "genres", "categories", "platforms");
        secondary.Add("ownedBy", new BsonDocument("steamId", "$ownedBy.steamId"));
        if (selectedAppId.HasValue)
            secondary.AddRange(Fields("priceOverview", "priceObservation", "isFree", "usPrices", "excludedStoreIds", "partyPlay"));

        var isPrimary = new BsonDocument("$eq", new BsonArray { "$_id", "$titleId" });
        var accumulator = new BsonDocument
        {
            { "_id", "$titleId" },
            { "kept", new BsonDocument("$mergeObjects", new BsonDocument("$cond",
                new BsonArray { isPrimary, primary, BsonNull.Value })) },
            { "variants", new BsonDocument("$push", new BsonDocument("$cond",
                new BsonArray { isPrimary, "$$REMOVE", secondary })) }
        };
        var combinedFields = new BsonDocument("variants", "$variants");
        if (includePlaytime)
        {
            accumulator.Add("mergedPlaytime", new BsonDocument("$sum", EditionPlaytime()));
            combinedFields.Add("mergedPlaytime", "$mergedPlaytime");
        }
        var merged = new BsonArray
        {
            new BsonDocument("$match", new BsonDocument("_id", new BsonDocument("$in", ids))),
            new BsonDocument("$sort", new BsonDocument("_id", 1)),
            new BsonDocument("$set", new BsonDocument("titleId", rootId)),
            new BsonDocument("$group", accumulator),
            new BsonDocument("$match", new BsonDocument("kept._id", new BsonDocument("$exists", true))),
            new BsonDocument("$replaceWith", new BsonDocument("$mergeObjects", new BsonArray
            {
                "$kept", combinedFields
            })),
            new BsonDocument("$set", new BsonDocument
            {
                { "ownedBy.steamId", UnionVariants("ownedBy.steamId") },
                { "manualOwnerNames", UnionNames() },
                { "genres", UnionVariants("genres") },
                { "categories", UnionVariants("categories") },
                { "platforms", UnionSystems() }
            })
        };
        // An exact alias App ID has one matching group. Keep its price, links and
        // achievements together instead of advertising a different edition's deal.
        if (selectedAppId is int appId)
        {
            merged.Add(new BsonDocument("$set", new BsonDocument("selected", new BsonDocument("$first",
                new BsonDocument("$filter", new BsonDocument
                {
                    { "input", "$variants" },
                    { "cond", new BsonDocument("$eq", new BsonArray { "$$this.appid", appId }) }
                })))));
            merged.Add(new BsonDocument("$set", new BsonDocument
            {
                { "matchedAppId", "$selected.appid" }, { "priceOverview", "$selected.priceOverview" },
                { "priceObservation", "$selected.priceObservation" }, { "isFree", "$selected.isFree" },
                { "usPrices", "$selected.usPrices" }, { "excludedStoreIds", "$selected.excludedStoreIds" },
                { "partyPlay", "$selected.partyPlay" }
            }));
        }
        return merged;
    }

    // Combine registry-defined system IDs as well as the Steam flags. Filtering
    // first prevents a false flag on a later edition from erasing a true one.
    private static BsonDocument UnionSystems() => BsonDocument.Parse("""
        { "$arrayToObject": { "$filter": {
            "input": { "$reduce": {
                "input": "$variants",
                "initialValue": { "$objectToArray": { "$ifNull": ["$platforms", {}] } },
                "in": { "$concatArrays": [
                    "$$value", { "$objectToArray": { "$ifNull": ["$$this.platforms", {}] } }
                ] }
            } },
            "cond": { "$eq": ["$$this.v", true] }
        } } }
        """);

    // Keep the same spelling as game detail. Visit the title first and its
    // editions in ID order before collapsing case-insensitive duplicates.
    private static BsonDocument UnionNames() => new("$reduce", new BsonDocument
    {
        { "input", UnionVariants("manualOwners.name", preserveOrder: true) },
        { "initialValue", new BsonArray() },
        { "in", new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$in", new BsonArray
                {
                    new BsonDocument("$toLower", "$$this"), new BsonDocument("$map", new BsonDocument
                        { { "input", "$$value" }, { "in", new BsonDocument("$toLower", "$$this") } })
                }),
                "$$value", new BsonDocument("$concatArrays", new BsonArray { "$$value", new BsonArray { "$$this" } })
            }) }
    });

    private static BsonDocument UnionVariants(string field, bool preserveOrder = false) =>
        new("$reduce", new BsonDocument
        {
            { "input", "$variants" },
            { "initialValue", LibraryGame.IfMissing(field, new BsonArray()) },
            { "in", new BsonDocument(preserveOrder ? "$concatArrays" : "$setUnion", new BsonArray
                {
                    "$$value", new BsonDocument("$ifNull", new BsonArray { "$$this." + field, new BsonArray() })
                }) }
        });

    internal async Task<GameDetails> Combine(GameDetails requested, GameMergeState state, CancellationToken token)
    {
        // A title card summarizes all editions. A detail page describes the selected
        // edition, so capture its supported systems before ApplyVariants unions them.
        var map = platforms.Current;
        var availability = new CatalogAvailability(map, region);
        requested.Availability = availability.Describe(requested);
        var root = state.Root(requested.Id);
        var aliases = state.Aliases(root).ToArray();
        if (aliases.Length == 0)
        {
            requested.OwnerPlatforms = GameOwnershipMerge.Platforms([requested]);
            return GameOffers.Describe(requested, region, clock.GetUtcNow().UtcDateTime, map);
        }

        var ids = aliases.Append(root).Where(id => id != requested.Id);
        var games = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Id, ids))
            .Project<GameDetails>(WithoutCover).ToListAsync(token);
        foreach (var edition in games) edition.Availability = availability.Describe(edition);
        games.Add(requested);
        var canonical = games.FirstOrDefault(game => game.Id == root) ?? requested;
        if (canonical != requested) canonical.MatchedEdition = requested;
        ApplyVariants(canonical, games.Where(game => game != canonical).OrderBy(game => game.Id).ToArray());
        return GameOffers.Describe(canonical, region, clock.GetUtcNow().UtcDateTime, map);
    }

    internal async Task CombinePage(List<GameDetails> page, GameMergeState state, CancellationToken token)
    {
        var ids = page.Select(item => item.Id).ToHashSet();
        var aliases = state.Parents.Where(pair => ids.Contains(pair.Value))
            .Select(pair => ObjectId.Parse(pair.Key)).ToArray();
        if (aliases.Length == 0) return;
        var variants = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Id, aliases))
            .Project<GameDetails>(SteamService.ListProjection).ToListAsync(token);
        var groups = variants.ToLookup(game => state.Root(game.Id));
        foreach (var game in page)
            if (groups.Contains(game.Id)) ApplyVariants(game, groups[game.Id].OrderBy(variant => variant.Id).ToList());
    }

    internal static void ApplyVariants(GameDetails canonical, IReadOnlyList<GameDetails> aliases)
    {
        var editions = aliases.Prepend(canonical).ToArray();
        // Keep each edition's ownership source before combining the account IDs.
        canonical.OwnerPlatforms = GameOwnershipMerge.Platforms(editions);
        canonical.Editions = editions.Select(game => new GameEdition(
            game.Id, game.Appid, game.Name, game.PlatformName, game.LibrarySource)
        {
            IgdbId = game.IgdbId, ItadId = game.ItadId, Availability = game.Availability,
            PartyPlay = game.PartyPlay?.Normalized(), EditRevision = game.EditRevision
        }).ToArray();
        canonical.Genres = editions.SelectMany(game => game.Genres ?? []).DistinctBy(tag => tag.Description).ToList();
        canonical.Categories = editions.SelectMany(game => game.Categories ?? []).DistinctBy(tag => tag.Description).ToList();
        var extra = editions.SelectMany(game => game.Platforms?.Extra ?? [])
            .Where(item => item.Value is true).DistinctBy(item => item.Key).ToDictionary();
        canonical.Platforms = new Platforms
        {
            Extra = extra.Count > 0 ? extra : null,
            Windows = editions.Any(game => game.Platforms?.Windows == true),
            Linux = editions.Any(game => game.Platforms?.Linux == true),
            Mac = editions.Any(game => game.Platforms?.Mac == true)
        };
        canonical.OwnedBy ??= new OwnedBy();
        canonical.OwnedBy.SteamId = editions.SelectMany(game => game.OwnedBy?.SteamId ?? [])
            .Distinct(StringComparer.Ordinal).ToList();
        canonical.PlaytimeByUser = editions.SelectMany(game => game.PlaytimeByUser ?? [])
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => SumPlaytime(group.Select(entry => entry.Value)),
                StringComparer.Ordinal);
        canonical.EditableManualOwners = canonical.ManualOwners ?? [];
        canonical.ManualOwners = editions.SelectMany(game => game.ManualOwners ?? [])
            .GroupBy(owner => owner.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ManualGameOwner(group.Key, group.All(owner => owner.PlaytimeMinutes is null)
                ? null : SumMinutes(group.Select(owner => owner.PlaytimeMinutes ?? 0)))).ToList();
    }

    internal static UserPlaytimeData SumPlaytime(IEnumerable<UserPlaytimeData> entries)
    {
        var times = entries.ToArray();
        return new UserPlaytimeData
        {
            PlaytimeForever = SumMinutes(times.Select(time => time.PlaytimeForever)),
            PlaytimeWindowsForever = SumMinutes(times.Select(time => time.PlaytimeWindowsForever)),
            PlaytimeMacForever = SumMinutes(times.Select(time => time.PlaytimeMacForever)),
            PlaytimeLinuxForever = SumMinutes(times.Select(time => time.PlaytimeLinuxForever)),
            PlaytimeDeckForever = SumMinutes(times.Select(time => time.PlaytimeDeckForever)),
            PlaytimeDisconnected = SumMinutes(times.Select(time => time.PlaytimeDisconnected)),
            RtimeLastPlayed = times.Max(time => time.RtimeLastPlayed)
        };
    }

    private static int SumMinutes(IEnumerable<int> entries) =>
        (int)Math.Clamp(entries.Sum(value => (long)value), 0, int.MaxValue);

    internal enum MergeResult { Saved, Missing, Stale }
}

public sealed partial class GameMergeState
{
    [BsonId] public string Id { get; set; } = "catalog";
    public long Revision { get; set; }
    public Dictionary<string, ObjectId> Parents { get; set; } = [];

    public ObjectId Root(ObjectId id) => Parents.GetValueOrDefault(id.ToString(), id);
    public IEnumerable<ObjectId> Aliases(ObjectId id) =>
        Parents.Where(entry => entry.Value == id).Select(entry => ObjectId.Parse(entry.Key));
    public bool Contains(ObjectId id) => Root(id) != id || Parents.ContainsValue(id);
    public FilterDefinition<GameDetails> Roots => Parents.Count == 0 ? Builders<GameDetails>.Filter.Empty :
        Builders<GameDetails>.Filter.Nin(game => game.Id, Parents.Keys.Select(ObjectId.Parse));
}
