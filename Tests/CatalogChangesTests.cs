using Microsoft.Extensions.Caching.Memory;
using NerdHub.Services;

namespace NerdHub.Tests;

public sealed class CatalogChangesTests
{
    [Fact]
    public async Task SlowReadCannotReplacePublishedCatalog()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new CatalogChanges(cache);
        var pending = new TaskCompletionSource<int>();
        var old = catalog.Read("review", () => pending.Task);
        var version = catalog.Revision;
        catalog.Publish();
        Assert.NotEqual(version, catalog.Revision);
        Assert.Equal(2, await catalog.Read("review", () => Task.FromResult(2)));
        pending.SetResult(1);
        Assert.Equal(1, await old);
        Assert.Equal(2, await catalog.Read("review", () => Task.FromResult(3)));
        catalog.Publish();
        Assert.Equal(3, await catalog.Read("review", () => Task.FromResult(3)));
    }
}
