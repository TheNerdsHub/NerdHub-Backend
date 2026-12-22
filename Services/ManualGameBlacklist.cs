using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace NerdHub.Services;

public sealed class ManualGameBlacklist(IMongoClient client)
{
    private readonly IMongoCollection<Entry> _entries =
        client.GetDatabase("NH-Games").GetCollection<Entry>("manualGameBlacklist");

    internal SemaphoreSlim Mutations { get; } = new(1);

    internal static string Key(string? libraryKey, string? name = null, string? platform = null)
    {
        if (libraryKey is not null) return $"library:{libraryKey}";
        var title = Normalize(name);
        return FormattableString.Invariant($"manual:{title.Length}:{title}:{Normalize(platform)}");
    }

    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? "";

    internal Task<bool> Contains(string key, CancellationToken token) => _entries.Find(entry => entry.Key == key).AnyAsync(token);

    internal async Task<HashSet<string>> LibraryKeys(IEnumerable<string> libraryKeys, CancellationToken token)
    {
        var keys = libraryKeys.Select(key => Key(key)).Distinct().ToArray();
        if (keys.Length == 0) return [];
        var blocked = await _entries.Find(Builders<Entry>.Filter.In(entry => entry.Key, keys))
            .Project(entry => entry.Key).ToListAsync(token);
        return blocked.ToHashSet(StringComparer.Ordinal);
    }

    internal async Task<bool> Add(Entry entry, CancellationToken token)
    {
        var result = await _entries.UpdateOneAsync(item => item.Key == entry.Key, Builders<Entry>.Update
            .SetOnInsert(item => item.GameId, entry.GameId).SetOnInsert(item => item.Name, entry.Name)
            .SetOnInsert(item => item.Platform, entry.Platform).SetOnInsert(item => item.Source, entry.Source),
            new UpdateOptions { IsUpsert = true }, token);
        return result.UpsertedId is not null;
    }

    internal Task<List<Entry>> List(CancellationToken token) =>
        _entries.Find(_ => true).SortBy(entry => entry.Name).ThenBy(entry => entry.Key).ToListAsync(token);

    internal Task<bool> WasRemoved(ObjectId id, CancellationToken token) =>
        _entries.Find(entry => entry.GameId == id).AnyAsync(token);

    internal Task Remove(ObjectId id, CancellationToken token) =>
        _entries.DeleteOneAsync(entry => entry.GameId == id, token);

    public sealed record Entry([property: BsonId] string Key, ObjectId GameId, string? Name, string? Platform, string? Source);
}
