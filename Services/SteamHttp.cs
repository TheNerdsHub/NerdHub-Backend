using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

// All Steam calls share the process-wide limiter, including interactive reads.
public sealed class SteamHttp(ISteamRateLimiter rateLimiter, IProgressTracker progress)
{
    internal async Task<string> GetAsync(HttpClient client, string url,
        string? operationId, CancellationToken token)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan backoff;
            try
            {
                using var lease = await rateLimiter.AcquireAsync(token);
                using var response = await client.GetAsync(url, token);
                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadAsStringAsync(token);

                var status = (int)response.StatusCode;
                var transient = status is 429 or 500 or 502 or 503 or 504;
                if (!transient || attempt == maxAttempts)
                    throw new HttpRequestException($"Steam returned HTTP {status}.", null, response.StatusCode);

                var hint = response.Headers.RetryAfter?.Delta ??
                    (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                backoff = status == 429 ? RetryBackoff.Calculate(attempt, hint) : TimeSpan.FromSeconds(attempt * 2);
                if (status == 429 && operationId is not null)
                    progress.ReportRateLimited(operationId, "Steam rate limit. Waiting to retry.", backoff.TotalSeconds);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < maxAttempts)
            {
                backoff = TimeSpan.FromSeconds(attempt);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && attempt < maxAttempts)
            {
                backoff = TimeSpan.FromSeconds(attempt);
            }

            await Task.Delay(backoff, token);
        }
    }
}
