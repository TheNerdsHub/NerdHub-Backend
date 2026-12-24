using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

// Store the source group at the instant it was flattened. The destination's
// existing members stay untouched, including when the source is itself a group.
public sealed record MergeChange(long Revision, ObjectId Source, ObjectId Target, ObjectId[] PreviousAliases,
    DateTime At, string Actor, DateTime? UndoneAt = null, string? UndoneBy = null);

public sealed partial class GameMergeState
{
    public List<MergeChange> History { get; set; } = [];

    internal void Join(ObjectId source, ObjectId target, string actor, DateTime now)
    {
        var previous = Aliases(source).ToArray();
        History.Add(new(++Revision, source, target, previous, now, actor));
        if (History.Count > 100) History.RemoveRange(0, History.Count - 100);
        foreach (var alias in previous.Append(source)) Parents[alias.ToString()] = target;
    }

    internal bool CanUndo(MergeChange change) => change.UndoneAt is null &&
        Root(change.Target) == change.Target && Root(change.Source) == change.Target &&
        change.PreviousAliases.All(alias => Root(alias) == change.Target) &&
        !History.Any(later => later.Revision > change.Revision && later.UndoneAt is null &&
            (later.Source == change.Target || later.Target == change.Target));

    internal bool Undo(long revision, string actor, DateTime now)
    {
        var index = History.FindIndex(change => change.Revision == revision);
        if (index < 0 || !CanUndo(History[index])) return false;
        var change = History[index];
        Parents.Remove(change.Source.ToString());
        foreach (var alias in change.PreviousAliases) Parents[alias.ToString()] = change.Source;
        History[index] = change with { UndoneAt = now, UndoneBy = actor };
        Revision++;
        return true;
    }
}

public sealed partial class GameMerges
{
    internal async Task<GameMergeState> ReadHistory(CancellationToken token) =>
        await _state.Find(state => state.Id == "catalog").FirstOrDefaultAsync(token) ?? new();

    internal async Task<List<GameDetails>> Summaries(IEnumerable<ObjectId> ids, CancellationToken token) =>
        await _games.Find(Builders<GameDetails>.Filter.In(game => game.Id, ids.Distinct()))
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Name)
                .Include(game => game.Appid).Include(game => game.LibrarySource).Include(game => game.OwnedBy)
                .Include(game => game.PlatformName).Include(game => game.OwnerLinks).Include(game => game.ManualOwners)
                .Include(game => game.PlaytimeByUser)).ToListAsync(token);

    internal async Task<bool> Undo(long revision, long expected, string actor, CancellationToken token)
    {
        await _mutations.WaitAsync(token);
        try
        {
            var state = await ReadHistory(token);
            if (expected != state.Revision || !state.Undo(revision, actor, clock.GetUtcNow().UtcDateTime)) return false;
            var saved = await _state.ReplaceOneAsync(item => item.Id == state.Id && item.Revision == expected,
                state, cancellationToken: token);
            return saved.MatchedCount == 1;
        }
        finally { _mutations.Release(); }
    }
}
