using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/Quotes/{id}/speakers")]
[Authorize(Policy = Access.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class QuoteReassignmentController(IMongoClient client, QuoteNames names, IMemoryCache cache) : ControllerBase
{
    private readonly IMongoCollection<Quote> _quotes = client.GetDatabase("NH-Quotes").GetCollection<Quote>("quotes");
    private const string Changed = "The quote or speaker list changed. Reload it before editing.";
    private string Actor => User.FindFirstValue("sub") ?? "local";
    private string? Issuer => User.FindFirstValue("iss");
    private object Key(string id, string token) => ("quote-speakers", id, Actor, Issuer, token);
    private sealed record Pending(Quote Before, long AliasRevision, SpeakerPreview After);
    public sealed record Confirmation(long? Revision, string Token);

    [HttpGet]
    public async Task<IActionResult> Read(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out _)) return BadRequest("Invalid quote ID.");
        var quote = await _quotes.Find(q => q.Id == id).Project<Quote>(QuoteReassignment.Fields).FirstOrDefaultAsync(token);
        if (quote == null) return NotFound("Quote not found.");
        var book = await names.Aliases(token);
        var labels = new QuoteLabels(book, []);
        return Ok(new
        {
            revision = quote.SpeakerRevision, aliasRevision = book.Revision, quote.Archived, quote.QuoteText,
            quote.QuotedPersons, resolvedPersons = quote.QuotedPersons.Select(labels.Speaker)
        });
    }

    [HttpPost("preview"), RequestSizeLimit(128 * 1024)]
    public async Task<IActionResult> Preview(string id, ReassignSpeakers request, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out _)) return BadRequest("Invalid quote ID.");
        if (request.Revision == null || request.AliasRevision == null) return BadRequest("Include both revisions.");
        var quote = await _quotes.Find(q => q.Id == id).Project<Quote>(QuoteReassignment.Fields).FirstOrDefaultAsync(token);
        if (quote == null) return NotFound("Quote not found.");
        var book = await names.Aliases(token);
        if (quote.SpeakerRevision != request.Revision || book.Revision != request.AliasRevision) return Conflict(Changed);
        SpeakerPreview after;
        try { after = QuoteReassignment.Preview(quote, new QuoteLabels(book, []), request); }
        catch (ArgumentException error) { return BadRequest(error.Message); }

        var key = Guid.NewGuid().ToString("N");
        cache.Set(Key(id, key), new Pending(quote, book.Revision, after), TimeSpan.FromMinutes(10));
        return Ok(new { token = key, after });
    }

    [HttpPatch]
    public async Task<IActionResult> Save(string id, Confirmation confirmation, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out _)) return BadRequest("Invalid quote ID.");
        if (confirmation.Revision == null || string.IsNullOrWhiteSpace(confirmation.Token))
            return BadRequest("Include the quote revision and preview token.");
        var key = Key(id, confirmation.Token);
        if (!cache.TryGetValue<Pending>(key, out var pending) || pending == null)
            return Conflict("Preview this quote again before saving.");
        if (pending.Before.SpeakerRevision != confirmation.Revision || (await names.Aliases(token)).Revision != pending.AliasRevision)
            return Conflict(Changed);

        var edit = QuoteReassignment.Write(pending.Before, pending.After, Actor, Issuer, DateTime.UtcNow);
        var result = await _quotes.UpdateOneAsync(edit.Filter, edit.Update, cancellationToken: token);
        cache.Remove(key);
        if (result.ModifiedCount != 1) return Conflict(Changed);
        cache.Remove(QuotesController.FilterRevision);
        return Ok(new { revision = pending.Before.SpeakerRevision + 1 });
    }
}
