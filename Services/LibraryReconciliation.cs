using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Models.Steam;

namespace NerdHub.Services;

public sealed class LibraryReconciliation(IMongoClient client)
{
    internal IMongoCollection<LibraryReview> Reviews { get; } =
        client.GetDatabase("NH-Games").GetCollection<LibraryReview>("libraryReviews");
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    internal static bool Complete(SteamOwnedGamesPayload? library, bool filtered) =>
        !filtered && library is { GameCount: > 0, Games.Count: > 0 } && library.GameCount == library.Games.Count &&
        library.Games.All(entry => entry?.AppId is > 0) &&
        library.Games.DistinctBy(entry => entry.AppId).Count() == library.GameCount;

    internal async Task<GameDetails[]> Owned(string[] accounts, CancellationToken token,
        IEnumerable<int>? appIds = null, IReadOnlyCollection<LibraryGame>? imported = null)
    {
        if (accounts.Length == 0) return [];
        var filter = Builders<GameDetails>.Filter.AnyIn("ownedBy.steamId", accounts);
        var fields = Builders<GameDetails>.Filter;
        if (appIds != null) filter &= fields.In(game => game.Appid, appIds.Select(id => (int?)id));
        if (imported is not null)
            filter &= fields.In(game => game.Appid, imported.Select(game => game.AppId).Where(id => id != null))
                | fields.In(game => game.LibraryGameKey, imported.Select(game => game.Key).Where(key => key != null));
        return (await _games.Find(filter).Project<GameDetails>(Builders<GameDetails>.Projection
            .Include(game => game.Appid).Include(game => game.LibrarySource).Include(game => game.LibraryGameKey)
            .Include(game => game.PlatformName).Include(game => game.OwnedBy)).ToListAsync(token)).ToArray();
    }

    // Index each snapshot once. A merged edition can carry several links for the same account.
    internal static Dictionary<string, Dictionary<ObjectId, int>> SteamCopies(
        IEnumerable<GameDetails> games, IEnumerable<string> accounts)
    {
        var copies = accounts.ToDictionary(account => account, _ => new Dictionary<ObjectId, int>());
        foreach (var game in games)
        {
            if (game.Appid is not > 0) continue;
            foreach (var link in GameOwnershipMerge.LibraryLinks(game))
                if (link.SteamId is not null && copies.TryGetValue(link.SteamId, out var owned) &&
                    GameOwnershipMerge.IsSteam(link))
                    owned[game.Id] = game.Appid.Value;
        }
        return copies;
    }

    internal static (string Status, ObjectId[] Added, ObjectId[] Missing) SteamChanges(string status,
        HashSet<int> seen, Dictionary<ObjectId, int> before, Dictionary<ObjectId, int> after,
        IReadOnlySet<int> blacklist, IReadOnlySet<int> failed)
    {
        if (status is "Failed" or "Private" or "Empty") return (status, [], []);

        var saved = 0;
        var added = new List<ObjectId>();
        foreach (var (id, appId) in after)
        {
            if (!seen.Contains(appId) || blacklist.Contains(appId)) continue;
            saved++;
            if (!before.ContainsKey(id)) added.Add(id);
        }
        if (saved != seen.Count(id => !blacklist.Contains(id)) || seen.Any(failed.Contains)) status = "Partial";
        var missing = status == "Complete"
            ? before.Where(item => !seen.Contains(item.Value) && !blacklist.Contains(item.Value))
                .Select(item => item.Key).ToArray()
            : [];
        return (status, added.ToArray(), missing);
    }

    internal static LibraryReview Next(LibraryReview? prior, string owner, string source, DateTime at,
        string status, IEnumerable<ObjectId> added, IEnumerable<ObjectId> missing)
    {
        var complete = source == "Steam" && status == "Complete";
        var success = complete || status is "Imported" or "Filtered";
        var absent = complete ? missing.Distinct().ToArray() : prior?.Missing ?? [];
        var kept = complete ? (prior?.Kept ?? []).Intersect(absent).ToArray() : prior?.Kept ?? [];
        return new LibraryReview
        {
            Id = source + "-" + owner, Source = source, SteamId = owner, CheckedAt = at,
            Revision = (prior?.Revision ?? 0) + 1, Status = status,
            LastSuccess = success ? at : prior?.LastSuccess,
            LastComplete = complete ? at : prior?.LastComplete,
            Added = success || status == "Partial" ? added.Distinct().ToArray() : prior?.Added ?? [],
            Missing = absent.Except(kept).ToArray(), Kept = kept
        };
    }

    internal async Task Record(string owner, string source, DateTime at, string status,
        ObjectId[] added, ObjectId[] missing, CancellationToken token)
    {
        var id = source + "-" + owner;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var prior = await Reviews.Find(row => row.Id == id).FirstOrDefaultAsync(token);
            if (prior?.CheckedAt > at) return;
            var next = Next(prior, owner, source, at, status, added, missing);
            if (prior is null)
            {
                try { await Reviews.InsertOneAsync(next, cancellationToken: token); return; }
                catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
                { continue; }
            }
            var write = await Reviews.ReplaceOneAsync(row => row.Id == id && row.Revision == prior.Revision,
                next, cancellationToken: token);
            if (write.MatchedCount == 1) return;
        }
        throw new InvalidOperationException("The account changed while saving its library review.");
    }

    internal async Task Playnite(string owner, DateTime started, GameDetails[] prior,
        IReadOnlyCollection<LibraryGame> imported, CancellationToken token)
    {
        if (imported.Count == 0) return;
        var keys = imported.Select(identity => (identity.AppId, identity.Key)).ToHashSet();
        bool Included(GameDetails game) =>
            keys.Contains((game.Appid, null)) || keys.Contains((null, game.LibraryGameKey));
        var before = prior.Where(Included).Select(game => game.Id).ToHashSet();
        var added = (await Owned([owner], token, imported: imported)).Where(game => Included(game) && !before.Contains(game.Id))
            .Select(game => game.Id).ToArray();
        await Record(owner, "Playnite", started, "Imported", added, [], token);
    }
}
