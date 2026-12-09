namespace NerdHub.Services;

/// <summary>
/// Backoff policy for Steam's 429 responses.
/// </summary>
public static class RetryBackoff
{
    /// <summary>Upper bound on any single wait.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Computes the wait after a rate-limited response, preferring the server's own
    /// Retry-After hint and falling back to exponential backoff.
    /// <para>
    /// The result is always clamped. The previous uncapped <c>2^n * 30</c> seconds
    /// reached roughly 11 days by the fifteenth attempt, which presented to users as
    /// the update process hanging indefinitely.
    /// </para>
    /// </summary>
    public static TimeSpan Calculate(int attempt, TimeSpan? retryAfterHint)
    {
        var suggested = retryAfterHint
            ?? TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, 10)) * 30);

        if (suggested < TimeSpan.Zero) return TimeSpan.Zero;
        return suggested > MaxBackoff ? MaxBackoff : suggested;
    }
}
