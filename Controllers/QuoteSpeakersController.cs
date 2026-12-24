using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Quotes/speakers")]
[Authorize(Policy = Access.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class QuoteSpeakersController(IMongoClient client, QuoteNames names) : ControllerBase
{
    private readonly IMongoCollection<Quote> _quotes = client.GetDatabase("NH-Quotes").GetCollection<Quote>("quotes");

    // A merge is installation-wide. Count each quote once per resolved speaker, including
    // the archive, and never send the quotes themselves to the merge dialog.
    private async Task<Dictionary<string, int>> Counts(QuoteAliases book, CancellationToken token)
    {
        var labels = new QuoteLabels(book, []);
        var rows = await _quotes.Find(Builders<Quote>.Filter.Empty).Project(q => q.QuotedPersons).ToListAsync(token);
        return rows.SelectMany(labels.Speakers).Where(name => !string.IsNullOrWhiteSpace(name))
            .CountBy(name => name, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    [HttpGet]
    public async Task<IActionResult> GetSpeakers(CancellationToken token)
    {
        var book = await names.Aliases(token);
        var counts = await Counts(book, token);
        var speakers = counts.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new { name = pair.Key, count = pair.Value });
        return Ok(new { book.Revision, book.Rules, speakers });
    }

    [HttpPut]
    public async Task<IActionResult> ChangeSpeaker([FromBody] SpeakerChange change, CancellationToken token)
    {
        const string changed = "The speaker list changed. Reload it before editing.";
        if (string.IsNullOrWhiteSpace(change.Source)) return BadRequest("Choose a speaker.");
        var book = await names.Aliases(token);
        if (book.Revision != change.Revision) return Conflict(changed);
        var rules = book.Rules.ToList();
        if (change.Target is null)
        {
            if (rules.RemoveAll(rule => rule.Source == change.Source) != 1)
                return BadRequest("This merge does not exist.");
        }
        else
        {
            // Only roots may be joined, so there can never be a cycle.
            var speakers = await Counts(book, token);
            if (string.Equals(change.Source, change.Target, StringComparison.OrdinalIgnoreCase)
                || !speakers.Keys.Contains(change.Source, StringComparer.Ordinal)
                || !speakers.Keys.Contains(change.Target, StringComparer.Ordinal))
                return BadRequest("Choose two different speakers from the list.");
            rules.Add(new SpeakerAlias(change.Source, change.Target));
        }

        if (!await names.Save(book, rules, token)) return Conflict(changed);
        return Ok(new { revision = book.Revision + 1 });
    }
}
