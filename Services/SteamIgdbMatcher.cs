using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

internal sealed record SteamIgdbChange(string GameId, string Name, int AppId, string Status, long[] IgdbIds);
internal sealed record SteamIgdbResult(int Checked, int Linked, int Ambiguous, int Duplicates, int Unmatched,
    int Failed, string[] FailedGameIds, SteamIgdbChange[] Changes);

/// <summary>Attach availability to a Steam edition without changing its metadata provider.
/// A title, website, or search rank is never enough to create a match.</summary>
internal sealed class SteamIgdbMatcher(IMongoClient mongo, IgdbClient igdb, PlatformRegistry platforms,
    ManualGameBlacklist mutations, TimeProvider clock, ILogger<SteamIgdbMatcher> logger)
{
    private readonly IMongoCollection<GameDetails> _games =
        mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly IMongoCollection<BlacklistedAppId> _blocked =
        mongo.GetDatabase("NH-Games").GetCollection<BlacklistedAppId>("appBlacklist");
    private static readonly FilterDefinitionBuilder<GameDetails> Filter = Builders<GameDetails>.Filter;

    // Include merged children. Each edition keeps its own provider identity.
    internal static FilterDefinition<GameDetails> Candidates(HashSet<int> blocked, bool includeConflicts = false)
    {
        var missing = Filter.Eq(g => g.IgdbId, null);
        if (includeConflicts) missing |= Filter.Ne(g => g.SteamIgdbConflictAt, null);
        var eligible = Filter.Gt(g => g.Appid, 0) & missing & Filter.In(g => g.Type, [null, "game"]);
        if (blocked.Count > 0) eligible &= Filter.Nin(g => g.Appid, blocked.Select(id => (int?)id));
        return eligible;
    }

    // Repeated library imports should not retry unresolved decisions. A later
    // import can retry a missing product after a week. Admin scans bypass this.
    internal static FilterDefinition<GameDetails> AutomaticDue(DateTime now) =>
        Filter.Eq(g => g.SteamIgdbCheckedAt, null) | (Filter.Eq(g => g.SteamIgdbStatus, "unmatched")
            & Filter.Lt(g => g.SteamIgdbCheckedAt, now.AddDays(-7)));

    internal static string Evidence(IgdbGame match, int appId)
    {
        var expected = appId.ToString(CultureInfo.InvariantCulture);
        bool exact = false, other = false;
        void CheckUrl(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "store.steampowered.com") return;
            if (uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["app", var id, ..] &&
                uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _) && id != expected) other = true;
        }
        foreach (var row in match.ExternalGames ?? [])
        {
            if (row == null || row.Game != null && row.Game != match.Id) continue;
            if (string.Equals(row.Source?.Name, "Steam", StringComparison.OrdinalIgnoreCase))
            {
                if (row.Uid == expected) exact = true;
                else if (!string.IsNullOrWhiteSpace(row.Uid)) other = true;
            }
            CheckUrl(row.Url);
        }
        foreach (var site in match.Websites ?? []) CheckUrl(site?.Url);
        // A listing of several Steam products does not tell us which edition
        // was intended. The admin can choose one containing this exact app.
        if (other) return exact ? "unverified" : "conflict";
        return exact ? "exact" : "unverified";
    }

    internal static BsonDocument SupplementFields(IgdbGame match, DateTimeOffset now, PlatformMap map, string status)
    {
        var fields = IgdbDiscovery.Fields(match, now, map);
        fields["steamIgdbStatus"] = status;
        fields["steamIgdbCheckedAt"] = now.UtcDateTime;
        fields["steamIgdbCandidates"] = "$$REMOVE";
        fields["steamIgdbConflictAt"] = "$$REMOVE";
        return fields;
    }

    private static bool SupportedType(IgdbGame match) => PlatformMap.Key(match.GameType?.Type)
        is "maingame" or "edition" or "port" or "remake" or "remaster";

    // When linking in the other direction use only an actual provider ID.
    // A manually entered URL or a Steam owner is never identity evidence.
    internal static bool ConflictingProduct(GameDetails game, int appId)
    {
        if (game.IgdbId is not > 0 || game.Appid == appId) return false;
        var other = false;
        foreach (var row in Storefront.ProviderLinks(game) ?? [])
        {
            if (row.StoreId != "steam" || !int.TryParse(row.ProductId, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var id) || id <= 0) continue;
            if (id == appId) return false;
            other = true;
        }
        return other;
    }

    // Preserve the last good discovery when the evidence behind an automatic
    // association disappears. A reviewed link can legitimately lack a Steam
    // product but must never start following a different one.
    internal static bool RequiresReview(GameDetails game, IgdbGame match)
    {
        if (game.Appid is not > 0) return false;
        var evidence = Evidence(match, game.Appid.Value);
        return evidence == "conflict" || game.SteamIgdbStatus == "automatic" && (evidence != "exact" || !SupportedType(match))
            || game.SteamIgdbConflictAt.HasValue && evidence != "exact";
    }

    private sealed record Decision(GameDetails Edition, string Status, long[] Ids, IgdbGame? Match = null);

    // Reverse lookups and game details are independent requests. Corroborate
    // the app ID on the exact game before accepting any platform or seller.
    private async Task<Decision[]> Lookup(GameDetails[] batch, CancellationToken token)
    {
        var matches = await igdb.SteamGameIds(batch.Select(row => row.Appid!.Value), token);
        var singles = matches.Values.Where(ids => ids.Length == 1).Select(ids => ids[0]).ToArray();
        var requested = singles.Distinct().ToArray();
        var games = (await igdb.Stores(requested, token)).ToDictionary(game => game.Id);
        var shared = singles.GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return batch.Select<GameDetails, Decision>(game =>
        {
            var appId = game.Appid!.Value;
            if (!matches.TryGetValue(appId, out var ids)) return new(game, "unmatched", []);
            if (ids.Length != 1) return new(game, "ambiguous", ids);
            if (shared.Contains(ids[0])) return new(game, "duplicate", ids);
            if (!games.TryGetValue(ids[0], out var match)) return new(game, "failed", ids);
            if (Evidence(match, appId) != "exact" || !SupportedType(match))
                return new(game, "ambiguous", ids);
            return new(game, "linked", ids, match);
        }).ToArray();
    }

    private static UpdateOneModel<GameDetails> Write(Decision item, PlatformMap map, DateTimeOffset now, string marker)
    {
        var edition = item.Edition;
        // The edition and the review state must still be the ones we looked up.
        var guard = Filter.Eq(g => g.Id, edition.Id) & Filter.Eq(g => g.Appid, edition.Appid)
            & Filter.Eq(g => g.IgdbId, null) & Filter.In(g => g.Type, [null, "game"])
            & Filter.Eq(g => g.SteamIgdbCheckedAt, edition.SteamIgdbCheckedAt);
        BsonDocument fields;
        if (item.Match is { } match)
        {
            guard &= GameFieldSync.Revision(edition.EditRevision);
            fields = SupplementFields(match, now, map, "automatic");
            fields["editRevision"] = GameFieldSync.NextRevision();
        }
        else
        {
            fields = new BsonDocument
            {
                { "steamIgdbCheckedAt", now.UtcDateTime }, { "steamIgdbStatus", item.Status },
                { "steamIgdbCandidates", item.Ids.Length == 0 ? "$$REMOVE" : LibraryGame.Literal(new BsonArray(item.Ids)) }
            };
        }
        fields["steamIgdbWriteId"] = marker;
        return new(guard, new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) }));
    }

    private async Task<Decision[]> Save(Decision[] decisions, CancellationToken token)
    {
        // Serialize only the local checks and writes with other admin identity
        // changes. No outbound provider requests are made under this lock.
        await mutations.Mutations.WaitAsync(token);
        try
        {
            var possible = decisions.Where(item => item.Match != null).Select(item => (long?)item.Match!.Id).ToArray();
            var assigned = possible.Length == 0 ? [] : (await _games.Find(Filter.In(g => g.IgdbId, possible))
                .Project(g => g.IgdbId).ToListAsync(token)).ToHashSet();
            var appIds = decisions.Select(item => item.Edition.Appid!.Value);
            var blocked = (await _blocked.Find(Builders<BlacklistedAppId>.Filter.In(row => row.AppId, appIds))
                .Project(row => row.AppId).ToListAsync(token)).ToHashSet();
            var final = decisions.Where(item => !blocked.Contains(item.Edition.Appid!.Value))
                .Select(item => item.Match != null && assigned.Contains(item.Match.Id)
                    ? item with { Status = "duplicate", Match = null } : item).ToArray();
            var marker = Guid.NewGuid().ToString("N");
            var now = clock.GetUtcNow();
            var map = platforms.Current;
            var writes = final.Where(item => item.Status != "failed")
                .Select(item => Write(item, map, now, marker)).ToArray();
            if (writes.Length == 0) return final;
            var result = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
            if (result.MatchedCount == writes.Length) return final;
            var confirmed = (await _games.Find(Filter.Eq("steamIgdbWriteId", marker) &
                Filter.In(g => g.Id, final.Select(item => item.Edition.Id))).Project(g => g.Id).ToListAsync(token)).ToHashSet();
            return final.Select(item => confirmed.Contains(item.Edition.Id)
                ? item : item with { Status = "failed" }).ToArray();
        }
        finally { mutations.Mutations.Release(); }
    }

    internal async Task<SteamIgdbResult> Run(UpdateJob job, HashSet<int> blocked, IProgressTracker progress,
        CancellationToken token)
    {
        if (!igdb.Enabled) throw new InvalidOperationException("Configure IGDB before matching Steam games.");
        var filter = Candidates(blocked);
        if (job.GameIds != null) filter &= Filter.In(g => g.Id, job.GameIds.Select(ObjectId.Parse));
        if (job.AppIds != null)
            filter &= Filter.In(g => g.Appid, job.AppIds.Select(id => (int?)id)) & AutomaticDue(clock.GetUtcNow().UtcDateTime);
        var total = checked((int)await _games.CountDocumentsAsync(filter, cancellationToken: token));
        var query = _games.Find(filter).SortBy(g => g.Id).Project<GameDetails>(Builders<GameDetails>.Projection
            .Include(g => g.Name).Include(g => g.Appid).Include(g => g.EditRevision).Include(g => g.SteamIgdbCheckedAt));
        var failures = new List<string>();
        var review = new List<SteamIgdbChange>();
        var links = new List<SteamIgdbChange>();
        var missing = new List<SteamIgdbChange>();
        int scanned = 0, linked = 0, ambiguous = 0, duplicates = 0, unmatched = 0;
        void Report() => progress.SetProgress(job.Id, Math.Min(99, 99 * scanned / Math.Max(1, total)),
            "Matching Steam games to IGDB", $"Checked {scanned} of {total} Steam games. Linked {linked}.",
            scanned, total, "IGDB");
        Report();
        await foreach (var batch in query.Read(100, token))
        {
            Decision[] results;
            try { results = await Save(await Lookup(batch, token), token); }
            catch (Exception error) when (!token.IsCancellationRequested && error is IgdbUnavailableException or MongoException)
            {
                logger.LogWarning(error, "Could not confirm IGDB matches for {Count} Steam editions.", batch.Length);
                results = batch.Select(game => new Decision(game, "failed", [])).ToArray();
            }
            foreach (var item in results)
            {
                var game = item.Edition;
                switch (item.Status)
                {
                    case "linked": linked++; break;
                    case "ambiguous": ambiguous++; break;
                    case "duplicate": duplicates++; break;
                    case "unmatched": unmatched++; break;
                    default: failures.Add(game.Id.ToString()); break;
                }
                var sample = item.Status switch { "linked" => links, "unmatched" => missing, _ => review };
                if (sample.Count < 100)
                    sample.Add(new(game.Id.ToString(), game.Name ?? "Untitled game", game.Appid!.Value, item.Status, item.Ids));
            }
            scanned += batch.Length;
            Report();
        }
        return new(linked + ambiguous + duplicates + unmatched + failures.Count, linked, ambiguous, duplicates,
            unmatched, failures.Count, [.. failures], [.. review.Concat(links).Concat(missing).Take(100)]);
    }
}
