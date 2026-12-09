using System.Diagnostics;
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
    public async Task AppliesTheInterRequestDelay()
    {
        var limiter = new SteamRateLimiter(1, TimeSpan.FromMilliseconds(80));

        var sw = Stopwatch.StartNew();
        using var lease = await limiter.AcquireAsync();
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 60,
            $"Expected the pacing delay to be applied, waited only {sw.ElapsedMilliseconds}ms.");
    }
}
