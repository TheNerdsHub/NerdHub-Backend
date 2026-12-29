using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Queue enrichment only after the Steam import has committed. The worker
/// repeats the eligibility checks because a queued edition can change before pickup.</summary>
public sealed class SteamIgdbQueue(IMongoClient mongo, IgdbClient igdb, UpdateJobs jobs, TimeProvider clock,
    ILogger<SteamIgdbQueue> logger)
{
    internal const int BatchSize = 200;
    private readonly IMongoCollection<GameDetails> _games =
        mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    internal async Task AfterCommit(IEnumerable<int> appIds, CancellationToken token, HashSet<int>? blocked = null)
    {
        if (!igdb.Enabled) return;
        var candidates = SteamIgdbMatcher.Candidates(blocked ?? []) &
            SteamIgdbMatcher.AutomaticDue(clock.GetUtcNow().UtcDateTime);
        foreach (var batch in appIds.Where(id => id > 0).Distinct().Order().Chunk(BatchSize))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var requested = Builders<GameDetails>.Filter.In(game => game.Appid, batch.Select(id => (int?)id));
                var due = await _games.Find(candidates & requested).Project(game => game.Appid).ToListAsync(token);
                var ids = due.OfType<int>().Distinct().Order().ToList();
                if (ids.Count > 0)
                    await jobs.EnqueueAsync(new UpdateJob { Kind = UpdateJobKind.SteamIgdb, AppIds = ids }, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // An enrichment failure must not report a committed Steam write as failed.
                logger.LogWarning(error, "Could not queue IGDB matching for a batch of {Count} Steam games.", batch.Length);
            }
        }
    }
}
