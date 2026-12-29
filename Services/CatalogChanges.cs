using Microsoft.Extensions.Caching.Memory;

namespace NerdHub.Services;

/// <summary>One revision for all representations of the same library. A writer may
/// invalidate while a read is in flight, so never reuse entries across revisions.
/// Keep at most one value per projection, even during a burst of imports.</summary>
public sealed class CatalogChanges(IMemoryCache cache)
{
    private string _revision = Guid.NewGuid().ToString("N");
    public string Revision => Volatile.Read(ref _revision);
    public void Publish() => Interlocked.Exchange(ref _revision, Guid.NewGuid().ToString("N"));

    private Cached<T>? Current<T>(string key, string version) =>
        cache.TryGetValue<Cached<T>>(key, out var item) && item?.Version == version ? item : null;

    internal T? Peek<T>(string key) where T : class => Current<T>(key, Revision)?.Value;

    internal async Task<T> Read<T>(string key, Func<Task<T>> load)
    {
        var version = Revision;
        if (Current<T>(key, version) is { } item) return item.Value;
        var value = await load();
        if (Revision == version)
            cache.Set(key, new Cached<T>(version, value), TimeSpan.FromMinutes(1));
        return value;
    }

    private sealed record Cached<T>(string Version, T Value);
}
