using System.Diagnostics;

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
    /// Reserves a slot and waits until the next permitted start across all callers.
    /// Dispose the handle when the request finishes to return the slot.
    /// </summary>
    Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);
}

public sealed class SteamRateLimiter : ISteamRateLimiter, IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _starts = new(1, 1);
    private readonly Stopwatch _sinceStart = new();
    private readonly TimeSpan _delayBetweenRequests;

    public SteamRateLimiter(int maxConcurrentRequests = 3, TimeSpan? delayBetweenRequests = null)
    {
        _delayBetweenRequests = delayBetweenRequests ?? TimeSpan.FromSeconds(1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_delayBetweenRequests, TimeSpan.Zero, nameof(delayBetweenRequests));
        _slots = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _slots.WaitAsync(cancellationToken);

        try
        {
            await WaitForStartAsync(cancellationToken);
        }
        catch
        {
            _slots.Release();
            throw;
        }

        return new Lease(_slots);
    }

    // Serialize admission only. Slow requests can overlap while each holds its own slot.
    private async Task WaitForStartAsync(CancellationToken token)
    {
        await _starts.WaitAsync(token);
        try
        {
            while (_sinceStart.IsRunning)
            {
                var remaining = _delayBetweenRequests - _sinceStart.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                // Task.Delay truncates fractional milliseconds and timers can wake early.
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), token);
            }
            token.ThrowIfCancellationRequested();
            _sinceStart.Restart();
        }
        finally { _starts.Release(); }
    }

    public void Dispose()
    {
        _starts.Dispose();
        _slots.Dispose();
    }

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
