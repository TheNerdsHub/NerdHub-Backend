namespace NerdHub.Services;

/// <summary>
/// Throttles outbound calls to Steam.
/// <para>
/// Registered as a <b>singleton</b> on purpose. This used to be an instance field on the
/// scoped <c>SteamService</c>, so every operation got a private limiter and two concurrent
/// updates together sailed past Steam's limits — the throttle existed but did nothing
/// across requests. Steam rate-limits by client, so the budget has to be process-wide.
/// </para>
/// </summary>
public interface ISteamRateLimiter
{
    /// <summary>
    /// Acquires a slot, waits out the inter-request delay, and returns a handle that
    /// releases the slot when disposed.
    /// </summary>
    Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);
}

public sealed class SteamRateLimiter : ISteamRateLimiter, IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _delayBetweenRequests;

    public SteamRateLimiter(int maxConcurrentRequests = 3, TimeSpan? delayBetweenRequests = null)
    {
        _slots = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
        _delayBetweenRequests = delayBetweenRequests ?? TimeSpan.FromSeconds(1);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _slots.WaitAsync(cancellationToken);

        try
        {
            await Task.Delay(_delayBetweenRequests, cancellationToken);
        }
        catch
        {
            _slots.Release();
            throw;
        }

        return new Lease(_slots);
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose()
        {
            // Null out first so a double-dispose cannot inflate the semaphore's count.
            Interlocked.Exchange(ref _slots, null)?.Release();
        }
    }
}
