using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class PriceConversionTests
{
    /// <summary>
    /// The reported symptom: a CAD 26.99 game showed as "$3697.00" because the code
    /// divided by the rate instead of multiplying, and printed cents as dollars.
    /// </summary>
    [Fact]
    public void ConvertsCadToUsdWithoutInflatingThePrice()
    {
        var price = new PriceOverview
        {
            Currency = "CAD",
            Initial = 2699,  // CAD 26.99, in cents
            Final = 2699,
            InitialFormatted = "CDN$ 26.99",
            FinalFormatted = "CDN$ 26.99"
        };

        Assert.True(PriceConversion.TryConvertToUsd(price, 0.73m));

        Assert.Equal("USD", price.Currency);
        Assert.Equal(1970m, price.Final);          // still cents
        Assert.Equal("$19.70", price.FinalFormatted); // dollars, for display
        Assert.Equal("$19.70", price.InitialFormatted);
    }

    [Fact]
    public void ConversionIsDirectionallyCorrectForWeakCurrencies()
    {
        // 1000 JPY is roughly USD 6.70 — it must get smaller, not larger.
        var price = new PriceOverview { Currency = "JPY", Initial = 100000, Final = 100000 };

        Assert.True(PriceConversion.TryConvertToUsd(price, 0.0067m));

        Assert.Equal(670m, price.Final);
        Assert.Equal("$6.70", price.FinalFormatted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1000)] // implausible; previously "corrected" by a magic 119.99 guard
    public void RejectsImplausibleRatesAndLeavesThePriceAlone(decimal rate)
    {
        var price = new PriceOverview { Currency = "EUR", Initial = 1999, Final = 1999 };

        Assert.False(PriceConversion.TryConvertToUsd(price, rate));

        Assert.Equal("EUR", price.Currency);
        Assert.Equal(1999m, price.Final);
    }

    [Fact]
    public void FormatsUsingAPeriodEvenUnderInvariantGlobalization()
    {
        Assert.Equal("$19.99", PriceConversion.FormatUsd(1999));
        Assert.Equal("$0.99", PriceConversion.FormatUsd(99));
        Assert.Equal("$0.00", PriceConversion.FormatUsd(0));
    }
}

public class BackoffTests
{

    /// <summary>
    /// The old formula was uncapped: attempt 15 waited 2^15 * 30s, about 11 days.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(15)]
    [InlineData(100)]
    public void BackoffNeverExceedsFiveMinutes(int attempt)
    {
        var delay = RetryBackoff.Calculate(attempt, null);

        Assert.InRange(delay, TimeSpan.Zero, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void BackoffGrowsWithConsecutiveFailures()
    {
        var first = RetryBackoff.Calculate(1, null);
        var second = RetryBackoff.Calculate(2, null);

        Assert.True(second > first);
    }

    [Fact]
    public void PrefersTheServersRetryAfterHint()
    {
        var delay = RetryBackoff.Calculate(5, TimeSpan.FromSeconds(12));

        Assert.Equal(TimeSpan.FromSeconds(12), delay);
    }

    [Fact]
    public void ClampsAnAbsurdRetryAfterHint()
    {
        var delay = RetryBackoff.Calculate(1, TimeSpan.FromDays(2));

        Assert.Equal(TimeSpan.FromMinutes(5), delay);
    }

    [Fact]
    public void TreatsAnExpiredRetryAfterHintAsNoWait()
    {
        var delay = RetryBackoff.Calculate(1, TimeSpan.FromSeconds(-30));

        Assert.Equal(TimeSpan.Zero, delay);
    }
}

public class ProgressTrackerTests
{
    /// <summary>
    /// Rate limiting used to be reported as progress 0, so the admin UI's bar snapped
    /// back to the start mid-run.
    /// </summary>
    [Fact]
    public void RateLimitingPreservesProgressAlreadyMade()
    {
        var tracker = new ProgressTracker(TimeProvider.System);
        tracker.SetProgress("op-1", 62, "Processing Games", "Processed 620 of 1000...");

        tracker.ReportRateLimited("op-1", "Rate limit hit. Retrying in 60 seconds.", 60);

        Assert.True(tracker.TryGetProgress("op-1", out var info));
        Assert.Equal(62, info!.Progress);
        Assert.Equal("Rate Limited", info.Phase);
        Assert.Equal(60, info.RetryAfterSeconds);
    }

    /// <summary>
    /// RetryAfterSeconds used to be written onto the stored object after the fact, so
    /// the next SetProgress silently discarded it.
    /// </summary>
    [Fact]
    public void RetryAfterIsClearedOnceProgressResumes()
    {
        var tracker = new ProgressTracker(TimeProvider.System);
        tracker.SetProgress("op-1", 10, "Processing Games", "working");
        tracker.ReportRateLimited("op-1", "waiting", 30);
        tracker.SetProgress("op-1", 20, "Processing Games", "working again");

        Assert.True(tracker.TryGetProgress("op-1", out var info));
        Assert.Equal(20, info!.Progress);
        Assert.Null(info.RetryAfterSeconds);
    }

    [Fact]
    public void UnknownOperationsAreNotFound()
    {
        var tracker = new ProgressTracker(TimeProvider.System);

        Assert.False(tracker.TryGetProgress("nope", out var info));
        Assert.Null(info);
    }

    [Fact]
    public void OldOperationsAreEventuallyEvicted()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 7, 26, 0, 0, 0, TimeSpan.Zero));
        var tracker = new ProgressTracker(time);

        tracker.SetProgress("old-op", 100, "Completed", "done");

        time.Advance(TimeSpan.FromHours(7));
        tracker.SetProgress("new-op", 0, "Initializing", "starting");

        Assert.False(tracker.TryGetProgress("old-op", out _));
        Assert.True(tracker.TryGetProgress("new-op", out _));
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
