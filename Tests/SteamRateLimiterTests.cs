using System.Diagnostics;
using System.Net;
using NerdHub.Services;

namespace NerdHub.Tests;

public class SteamRateLimiterTests
{
    private static SteamRateLimiter Limiter(int slots) =>
        new(slots, delayBetweenRequests: TimeSpan.Zero);

    [Fact]
    public async Task NeverExceedsTheConfiguredConcurrency()
    {
        const int slots = 3;
        var limiter = Limiter(slots);

        var inFlight = 0;
        var peak = 0;
        var gate = new object();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
        {
            using (await limiter.AcquireAsync())
            {
                lock (gate)
                {
                    inFlight++;
                    if (inFlight > peak) peak = inFlight;
                }

                await Task.Delay(5);

                lock (gate) inFlight--;
            }
        }));

        Assert.True(peak <= slots, $"Observed {peak} concurrent callers with only {slots} slots.");
    }

    /// <summary>
    /// The limiter is a singleton precisely so that separate operations share one budget.
    /// When it was a field on the scoped service, each operation got its own and the
    /// throttle did nothing across concurrent updates.
    /// </summary>
    [Fact]
    public async Task SharesOneBudgetAcrossCallers()
    {
        var limiter = Limiter(1);

        using var first = await limiter.AcquireAsync();

        var second = limiter.AcquireAsync();
        var finishedWithoutTheSlot = await Task.WhenAny(second, Task.Delay(150)) != second;

        Assert.True(finishedWithoutTheSlot, "A second caller acquired a slot that was already taken.");

        first.Dispose();
        (await second).Dispose();
    }

    [Fact]
    public async Task ReleasingALeaseLetsTheNextCallerThrough()
    {
        var limiter = Limiter(1);

        var lease = await limiter.AcquireAsync();
        lease.Dispose();

        var next = limiter.AcquireAsync();
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(1000)));
        (await next).Dispose();
    }

    /// <summary>Double-dispose must not inflate the semaphore's count.</summary>
    [Fact]
    public async Task DisposingALeaseTwiceDoesNotLeakASlot()
    {
        var limiter = Limiter(1);

        var lease = await limiter.AcquireAsync();
        lease.Dispose();
        lease.Dispose();

        using var next = await limiter.AcquireAsync();

        var third = limiter.AcquireAsync();
        Assert.True(await Task.WhenAny(third, Task.Delay(150)) != third,
            "A double-dispose handed out an extra slot.");
    }

    [Fact]
    public async Task ConcurrentStartsAreSpacedEvenWhenAllThreeSlotsAreFree()
    {
        var interval = TimeSpan.FromMilliseconds(80);
        using var limiter = new SteamRateLimiter(3, interval);
        var elapsed = Stopwatch.StartNew();
        var first = limiter.AcquireAsync();
        Assert.True(first.IsCompletedSuccessfully);
        using var firstLease = await first;

        var second = limiter.AcquireAsync();
        var third = limiter.AcquireAsync();
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(elapsed.Elapsed >= interval);
        using var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(elapsed.Elapsed >= interval * 2);
    }

    [Fact]
    public async Task ASlowRequestAlreadyCoversTheDelayBeforeTheNextStart()
    {
        using var limiter = new SteamRateLimiter(1, TimeSpan.FromMilliseconds(40));
        using (await limiter.AcquireAsync()) await Task.Delay(60);

        var next = limiter.AcquireAsync();
        Assert.True(next.IsCompletedSuccessfully);
        (await next).Dispose();
    }

    [Fact]
    public async Task CancellationWhileWaitingForTheTimerGateOrSlotReturnsAllReservations()
    {
        using var limiter = new SteamRateLimiter(3, TimeSpan.FromMilliseconds(150));
        using var first = await limiter.AcquireAsync();
        using var timer = new CancellationTokenSource();
        using var gate = new CancellationTokenSource();
        using var slot = new CancellationTokenSource();
        var waitingOnTimer = limiter.AcquireAsync(timer.Token);
        var waitingOnGate = limiter.AcquireAsync(gate.Token);
        var waitingOnSlot = limiter.AcquireAsync(slot.Token);
        slot.Cancel();
        gate.Cancel();
        timer.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingOnSlot);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingOnGate);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingOnTimer);

        using var second = await limiter.AcquireAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var third = await limiter.AcquireAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AZeroRetryAfterStillObservesTheSharedStartInterval()
    {
        var interval = TimeSpan.FromMilliseconds(80);
        using var limiter = new SteamRateLimiter(1, interval);
        var steam = new SteamHttp(limiter, new ProgressTracker(TimeProvider.System));
        var handler = new RetryOnceHandler();
        using var client = new HttpClient(handler);

        var elapsed = Stopwatch.StartNew();
        var body = await steam.GetAsync(client, "https://steam.invalid/", null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", body);
        Assert.Equal(2, handler.Attempts);
        Assert.True(elapsed.Elapsed >= interval);
    }

    private sealed class RetryOnceHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++Attempts == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new(TimeSpan.Zero) }
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }
}
