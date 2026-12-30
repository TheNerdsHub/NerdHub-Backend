using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NerdHub.Models;

namespace NerdHub.Services;

// Hold only the placements needed to page a single signed-in browser's query.
// Every page still fetches its cards with the full MongoDB visibility filter.
public sealed class QuoteOrderCache : IDisposable
{
    internal sealed record Result(int Total, IReadOnlyList<QuotePlacement> Order);
    private const long Budget = 16 * 1024 * 1024;
    private readonly MemoryCache _orders = new(new MemoryCacheOptions { SizeLimit = Budget });

    internal static string? Key(ClaimsPrincipal user, string? session, Guid revision, bool archived,
        QuoteQuery query, QuoteLabels names)
    {
        var subject = user.FindFirstValue("sub");
        if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(session) || query.Quote != null) return null;

        // Page and IncludeTotal only affect the response window. Hash the structured
        // inputs so the cache never retains the search terms, session or logger map.
        var inputs = new
        {
            subject, issuer = user.FindFirstValue("iss"), session, revision, archived,
            query.GuildId, query.Search, query.GroupBy, query.Sort,
            query.Descending, query.Persons, query.SpeakerGroups, query.Submitters, query.Channels, query.From, query.Before,
            names.AliasRevision, names.Loggers
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs)));
    }

    internal Result? Get(string? key) => key == null ? null : _orders.Get<Result>(key);

    internal void Store(string? key, Result result)
    {
        if (key == null || result.Order.Count <= QuoteQuery.PageSize) return;

        // Estimate each placement, 24-character ID and group separately, even when
        // many rows share a group. Skip oversized orders without evicting other users.
        var size = 512 + result.Order.Sum(row => 192L + 2L * (row.Group?.Label.Length ?? 0));
        if (size <= Budget)
            _orders.Set(key, result, new MemoryCacheEntryOptions
                { Size = size, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
    }

    public void Dispose() => _orders.Dispose();
}
