using System.Collections.Concurrent;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

/// <summary>
/// In-memory progress for long-running update operations.
/// The worker persists these snapshots to MongoDB at each heartbeat.
/// </summary>
public class ProgressTracker : IProgressTracker
{
    /// <summary>Entries older than this are dropped; the store used to grow forever.</summary>
    private static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, Entry> _progressStore = new();
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _lastSweep;

    public ProgressTracker(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _lastSweep = _timeProvider.GetUtcNow();
    }

    public void SetProgress(string operationId, int progress, string phase, string message, int? processed = null, int? total = null, string? provider = null)
    {
        _progressStore[operationId] = new Entry(
            new ProgressInfo { Progress = progress, Phase = phase, Message = message, Processed = processed, Total = total, Provider = provider },
            _timeProvider.GetUtcNow());

        EvictExpired();
    }

    public void ReportRateLimited(string operationId, string message, double retryAfterSeconds)
    {
        _progressStore.AddOrUpdate(
            operationId,
            _ => new Entry(
                new ProgressInfo
                {
                    Progress = 0,
                    Phase = "Rate Limited",
                    Message = message,
                    RetryAfterSeconds = retryAfterSeconds
                },
                _timeProvider.GetUtcNow()),
            (_, existing) => new Entry(
                new ProgressInfo
                {
                    // Keep the progress already made — this is a pause, not a restart.
                    Progress = existing.Info.Progress,
                    Processed = existing.Info.Processed, Total = existing.Info.Total, Provider = existing.Info.Provider,
                    Phase = "Rate Limited",
                    Message = message,
                    RetryAfterSeconds = retryAfterSeconds
                },
                _timeProvider.GetUtcNow()));

        EvictExpired();
    }

    public bool TryGetProgress(string operationId, out ProgressInfo? progressInfo)
    {
        if (_progressStore.TryGetValue(operationId, out var entry))
        {
            progressInfo = entry.Info;
            return true;
        }

        progressInfo = null;
        return false;
    }

    private void EvictExpired()
    {
        var now = _timeProvider.GetUtcNow();

        // Sweeping on every write would be wasteful; hourly is plenty for a 6h retention.
        if (now - _lastSweep < TimeSpan.FromHours(1)) return;
        _lastSweep = now;

        foreach (var (key, entry) in _progressStore)
        {
            if (now - entry.UpdatedAt > RetentionPeriod)
                _progressStore.TryRemove(key, out _);
        }
    }

    private readonly record struct Entry(ProgressInfo Info, DateTimeOffset UpdatedAt);
}
