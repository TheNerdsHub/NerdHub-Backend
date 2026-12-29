using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/Quotes/selection/speakers")]
[Authorize(Policy = Access.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BulkQuoteReassignmentController(IMongoClient client, QuoteNames names, IMemoryCache cache) : ControllerBase
{
    private const int PageSize = 10;
    private const string Changed = "The selection changed or expired. No quotes were saved. Reload and select the quotes again.";
    private readonly IMongoCollection<Quote> _quotes = client.GetDatabase("NH-Quotes").GetCollection<Quote>("quotes");
    private string Actor => User.FindFirstValue("sub") ?? "local";
    private string? Issuer => User.FindFirstValue("iss");
    private object Key(string token) => ("bulk-quote-speakers", Actor, Issuer, token);
    private string Remember<T>(T value)
    {
        var token = Guid.NewGuid().ToString("N");
        cache.Set(Key(token), value, TimeSpan.FromMinutes(10));
        return token;
    }

    public sealed record Replacement(string Selection, string Source, string Target, bool UpdateDialogue);
    public sealed record PreviewPage(string Token, int Page);
    public sealed record Confirmation(string Token);

    // Cache only fingerprints and IDs, not an archive full of text and history.
    private sealed record Selection(bool Archived, long AliasRevision, Dictionary<string, byte[]> Stamps);
    private sealed record Plan(Selection Selection, Replacement Request, string[] Matches,
        int Combined, int ChangedLines, int ReviewLines)
    {
        public int Pages => (Matches.Length + PageSize - 1) / PageSize;
        public int Consumed;
    }

    private static byte[] Stamp(Quote quote) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        quote.SpeakerRevision, quote.IngestedAt, quote.Archived, quote.QuotedPersons, quote.QuoteText
    }));

    private async Task<Dictionary<string, Quote>> Read(IEnumerable<string> ids, bool archived, CancellationToken token)
    {
        var filter = Builders<Quote>.Filter;
        var scope = archived ? filter.Eq(q => q.Archived, true) : filter.Ne(q => q.Archived, true);
        var quotes = await _quotes.Find(scope & filter.In(q => q.Id, ids))
            .Project<Quote>(QuoteReassignment.Fields).ToListAsync(token);
        return quotes.ToDictionary(q => q.Id!);
    }

    private async Task<(Dictionary<string, Quote> Quotes, QuoteLabels Labels)?> Current(
        Selection selection, IEnumerable<string> ids, CancellationToken token)
    {
        var quotes = await Read(ids, selection.Archived, token);
        foreach (var id in ids)
            if (!quotes.TryGetValue(id, out var quote) || !selection.Stamps[id].AsSpan().SequenceEqual(Stamp(quote)))
                return null;
        var book = await names.Aliases(token);
        return book.Revision == selection.AliasRevision ? (quotes, new QuoteLabels(book, [])) : null;
    }

    [HttpPost, RequestSizeLimit(2 * 1024 * 1024)]
    public async Task<IActionResult> Speakers(QuoteArchiveRequest request, CancellationToken token)
    {
        if (request.Archived is not { } archived || request.Ids is not { Length: > 0 } ||
            request.Ids.Any(id => !ObjectId.TryParse(id, out _)))
            return BadRequest("Include the archive state and at least one valid quote ID.");
        var ids = request.Ids.Select(id => id.ToLowerInvariant()).Distinct().ToArray();
        var quotes = await Read(ids, archived, token);
        if (ids.Any(id => !quotes.ContainsKey(id))) return Conflict(Changed);
        var book = await names.Aliases(token);
        var labels = new QuoteLabels(book, []);
        var speakers = quotes.Values.SelectMany(q => q.QuotedPersons.Distinct(StringComparer.Ordinal))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .GroupBy(name => name, StringComparer.Ordinal)
            .Select(group => new { name = group.Key, shownAs = labels.Speaker(group.Key), count = group.Count() })
            .OrderByDescending(s => s.count).ThenBy(s => s.name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.name, StringComparer.Ordinal);
        var selection = Remember(new Selection(archived, book.Revision, ids.ToDictionary(id => id, id => Stamp(quotes[id]))));
        return Ok(new { selection, selected = ids.Length, speakers });
    }

    private static SpeakerPreview? Replace(Quote quote, QuoteLabels labels, Replacement request) =>
        QuoteReassignment.Replace(quote, labels, request.Source, request.Target, request.UpdateDialogue);

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(Replacement request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.Source)) return BadRequest("Choose a speaker to replace.");
        try { request = request with { Target = QuoteReassignment.Name(request.Target) }; }
        catch (ArgumentException error) { return BadRequest(error.Message); }
        if (request.Source == request.Target) return BadRequest("Enter a different speaker name.");
        if (!cache.TryGetValue<Selection>(Key(request.Selection), out var selection) || selection == null ||
            await Current(selection, selection.Stamps.Keys, token) is not { } current)
            return Conflict(Changed);

        var matches = new List<string>();
        var review = new List<string>();
        int combined = 0, changedLines = 0, reviewLines = 0;
        foreach (var id in selection.Stamps.Keys)
        {
            var quote = current.Quotes[id];
            if (Replace(quote, current.Labels, request) is not { } after) continue;
            if (after.QuotedPersons.Count < quote.QuotedPersons.Count) combined++;
            changedLines += after.ChangedLines.Count;
            reviewLines += after.ReviewLines.Count;
            (after.ReviewLines.Count > 0 ? review : matches).Add(id);
        }
        if (review.Count + matches.Count == 0) return BadRequest("No selected quote has that exact speaker.");
        var plan = new Plan(selection, request, [.. review, .. matches], combined, changedLines, reviewLines);
        return PageOfChanges(Remember(plan), plan, 1, current.Quotes, current.Labels);
    }

    private IActionResult PageOfChanges(string token, Plan plan, int page, Dictionary<string, Quote> quotes, QuoteLabels labels)
    {
        var items = plan.Matches.Skip((page - 1) * PageSize).Take(PageSize).Select(id =>
        {
            var quote = quotes[id];
            return new
            {
                id, before = new { quote.QuotedPersons, resolvedPersons = labels.Speakers(quote.QuotedPersons), quote.QuoteText },
                after = Replace(quote, labels, plan.Request)
            };
        });
        return Ok(new
        {
            token, selected = plan.Selection.Stamps.Count, changed = plan.Matches.Length,
            plan.Combined, plan.ChangedLines, plan.ReviewLines, page, plan.Pages, items
        });
    }

    [HttpPost("page")]
    public async Task<IActionResult> Page(PreviewPage request, CancellationToken token)
    {
        if (!cache.TryGetValue<Plan>(Key(request.Token), out var plan) || plan == null) return Conflict(Changed);
        if (request.Page < 1 || request.Page > plan.Pages) return BadRequest("Choose a valid preview page.");
        var ids = plan.Matches.Skip((request.Page - 1) * PageSize).Take(PageSize);
        if (await Current(plan.Selection, ids, token) is not { } current) return Conflict(Changed);
        return PageOfChanges(request.Token, plan, request.Page, current.Quotes, current.Labels);
    }

    [HttpPatch]
    public async Task<IActionResult> Save(Confirmation request, CancellationToken token)
    {
        var key = Key(request.Token);
        if (!cache.TryGetValue<Plan>(key, out var plan) || plan == null || Interlocked.Exchange(ref plan.Consumed, 1) != 0)
            return Conflict(Changed);
        cache.Remove(key);
        // Validate the entire selection, including the quotes that did not match,
        // before writing any of it. Never re-run the original search at save time.
        if (await Current(plan.Selection, plan.Selection.Stamps.Keys, token) is not { } current)
            return Conflict(Changed);
        var at = DateTime.UtcNow;
        var actor = Actor;
        var issuer = Issuer;
        var writes = plan.Matches.Select(id =>
        {
            var before = current.Quotes[id];
            var after = Replace(before, current.Labels, plan.Request)!;
            return QuoteReassignment.Write(before, after, actor, issuer, at);
        }).ToArray();
        try
        {
            // Standalone MongoDB has no multi-document transactions. Each write
            // checks for edits racing this save, and reports any skipped quotes.
            var result = await _quotes.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
            return Ok(new { changed = result.ModifiedCount, conflicts = writes.Length - result.ModifiedCount });
        }
        finally { cache.Remove(QuotesController.FilterRevision); }
    }
}
