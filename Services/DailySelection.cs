using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed class DailySelection(IMongoClient client, TimeProvider clock)
{
    private readonly IMongoCollection<DailyRotation> _rotations =
        client.GetDatabase("NH-Quotes").GetCollection<DailyRotation>("dailyRotations");
    private readonly IMongoCollection<Quote> _quotes =
        client.GetDatabase("NH-Quotes").GetCollection<Quote>("quotes");

    public async Task<Quote?> Get(string? guild, FilterDefinition<Quote> active, CancellationToken token)
    {
        var key = guild is null ? "website" : $"guild:{guild}";
        Task<Quote> FindActive(string id) =>
            _quotes.Find(active & Builders<Quote>.Filter.Eq(q => q.Id, id)).FirstOrDefaultAsync(token);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var day = clock.GetUtcNow().UtcDateTime.Date;
            // The common path needs just the current ID. Always read the actual quote
            // again so edits, archival and deletion are reflected immediately.
            var pick = await _rotations.Find(r => r.Id == key)
                .Project<DailyRotation>(Builders<DailyRotation>.Projection.Exclude(r => r.Served))
                .FirstOrDefaultAsync(token);
            if (pick != null && pick.Day >= day && await FindActive(pick.Current) is { } current)
                return current;

            if (pick != null)
            {
                var revision = pick.Revision;
                pick = await _rotations.Find(r => r.Id == key && r.Revision == revision).FirstOrDefaultAsync(token);
                if (pick == null) continue; // Another request advanced the rotation.
            }

            var ids = await _quotes.Find(active).Project(q => q.Id).ToListAsync(token);
            var next = Draw(key, day, pick, ids.OfType<string>());
            if (next == null) return null;
            try
            {
                var previous = pick?.Revision ?? 0;
                var saved = await _rotations.ReplaceOneAsync(r => r.Id == key && r.Revision == previous,
                    next, new ReplaceOptions { IsUpsert = pick == null }, token);
                if (saved.MatchedCount == 0 && saved.UpsertedId == null) continue;
            }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Two instances both saw a new scope. Read the winning insert.
                continue;
            }

            if (await FindActive(next.Current) is { } selected) return selected;
            // Archived or deleted between reading the IDs and committing the pick.
        }
    }

    internal static DailyRotation? Draw(string key, DateTime day, DailyRotation? previous, IEnumerable<string> ids)
    {
        // Drawing uniformly without replacement is a lazy shuffle. New arrivals
        // immediately enter the remaining pool, while restored quotes retain their turn.
        var eligible = ids.ToHashSet(StringComparer.Ordinal);
        if (eligible.Count == 0) return null;
        var served = previous?.Served ?? [];
        var available = eligible.Except(served).ToArray();
        if (available.Length == 0)
        {
            served = [];
            if (eligible.Count > 1 && previous != null) eligible.Remove(previous.Current);
            available = eligible.ToArray();
        }

        var selected = available[Random.Shared.Next(available.Length)];
        return new DailyRotation(key, previous?.Day > day ? previous.Day : day, selected, (previous?.Revision ?? 0) + 1)
        {
            Served = [.. served, selected]
        };
    }
}
