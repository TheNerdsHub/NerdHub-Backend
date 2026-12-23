using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed class GameMerges(IMongoClient client)
{
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly IMongoCollection<GameMergeState> _state =
        client.GetDatabase("NH-Games").GetCollection<GameMergeState>("gameMerges");
    private static readonly ProjectionDefinition<GameDetails> WithoutCover =
        Builders<GameDetails>.Projection.Exclude(game => game.ManualCover);
    private readonly SemaphoreSlim _mutations = new(1);

    internal async Task<GameMergeState> Read(CancellationToken token) =>
        await _state.Find(state => state.Id == "catalog").FirstOrDefaultAsync(token) ?? new GameMergeState();

    internal async Task<MergeResult> Merge(ObjectId source, ObjectId target, CancellationToken token)
    {
        await _mutations.WaitAsync(token);
        try { return await SaveMerge(source, target, token); }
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

    private async Task<MergeResult> SaveMerge(ObjectId source, ObjectId target, CancellationToken token)
    {
        while (true)
        {
            var state = await Read(token);
            if (state.Root(source) == target && state.Root(target) == target) return MergeResult.Saved;
            if (state.Root(source) != source || state.Root(target) != target) return MergeResult.Stale;

            var ids = new[] { source, target };
            var filter = Builders<GameDetails>.Filter.In(game => game.Id, ids);
            if (await _games.CountDocumentsAsync(filter, cancellationToken: token) != ids.Length)
                return MergeResult.Missing;

            var before = state.Revision++;
            foreach (var alias in state.Aliases(source).Append(source).ToArray())
                state.Parents[alias.ToString()] = target;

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

    internal async Task<GameDetails> Combine(GameDetails requested, GameMergeState state, CancellationToken token)
    {
        var root = state.Root(requested.Id);
        var aliases = state.Aliases(root).ToArray();
        if (aliases.Length == 0) return requested;

        var ids = aliases.Append(root).Where(id => id != requested.Id);
        var games = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Id, ids))
            .Project<GameDetails>(WithoutCover).ToListAsync(token);
        games.Add(requested);
        var canonical = games.FirstOrDefault(game => game.Id == root) ?? requested;
        ApplyVariants(canonical, games.Where(game => game != canonical).OrderBy(game => game.Id).ToArray());
        return canonical;
    }

    internal static void ApplyVariants(GameDetails canonical, IReadOnlyList<GameDetails> aliases)
    {
        var editions = aliases.Prepend(canonical).ToArray();
        canonical.Editions = editions.Select(game => new GameEdition(
            game.Id, game.Appid, game.Name, game.PlatformName, game.LibrarySource) { IgdbId = game.IgdbId, ItadId = game.ItadId }).ToArray();
        canonical.OwnedBy ??= new OwnedBy();
        canonical.OwnedBy.SteamId = editions.SelectMany(game => game.OwnedBy?.SteamId ?? [])
            .Distinct(StringComparer.Ordinal).ToList();
        canonical.PlaytimeByUser = editions.SelectMany(game => game.PlaytimeByUser ?? [])
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => SumPlaytime(group.Select(entry => entry.Value)),
                StringComparer.Ordinal);
        canonical.ManualOwners = editions.SelectMany(game => game.ManualOwners ?? [])
            .GroupBy(owner => owner.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ManualGameOwner(group.Key, group.All(owner => owner.PlaytimeMinutes is null)
                ? null : SumMinutes(group.Select(owner => owner.PlaytimeMinutes ?? 0)))).ToList();
    }

    private static UserPlaytimeData SumPlaytime(IEnumerable<UserPlaytimeData> entries)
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

public sealed class GameMergeState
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
