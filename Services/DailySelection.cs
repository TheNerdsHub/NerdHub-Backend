using System.Security.Cryptography;
using System.Text;

namespace NerdHub.Services;

/// <summary>
/// Picks one item per day, deterministically.
/// <para>
/// The previous approach seeded <c>Random</c> with <c>DateTime.GetHashCode()</c> and then
/// skipped that many documents in Mongo's natural order. That was unstable twice over:
/// natural order is not guaranteed, and the index depended on the total count, so adding
/// a quote changed the "quote of the day" partway through the day.
/// </para>
/// </summary>
public static class DailySelection
{
    /// <summary>
    /// Scores every candidate by a stable hash of (day, id) and returns the highest.
    /// Adding a new candidate only changes the result if the newcomer happens to win,
    /// so the pick stays put for the rest of the day.
    /// </summary>
    /// <remarks>
    /// <see cref="string.GetHashCode()"/> is randomized per process and cannot be used
    /// here — two instances would disagree, and one instance would disagree with itself
    /// after a restart.
    /// </remarks>
    public static string? PickForDay(IReadOnlyCollection<string> candidateIds, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(candidateIds);

        if (candidateIds.Count == 0) return null;

        string? best = null;
        ulong bestScore = 0;

        foreach (var id in candidateIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            var score = StableScore(day, id);
            if (best is null || score > bestScore)
            {
                best = id;
                bestScore = score;
            }
        }

        return best;
    }

    private static ulong StableScore(DateOnly day, string id)
    {
        Span<byte> hash = stackalloc byte[32];
        var input = Encoding.UTF8.GetBytes($"{day:yyyy-MM-dd}:{id}");
        SHA256.HashData(input, hash);
        return BitConverter.ToUInt64(hash[..8]);
    }
}
