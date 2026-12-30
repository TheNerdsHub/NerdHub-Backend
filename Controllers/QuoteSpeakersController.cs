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

    private const string Changed = "The speaker list changed. Reload it before editing.";

    private async Task<SpeakerDirectory> Directory(QuoteAliases book, CancellationToken token) =>
        new(book, await _quotes.Find(Builders<Quote>.Filter.Empty).Project(q => q.QuotedPersons).ToListAsync(token));

    [HttpGet]
    public async Task<IActionResult> GetSpeakers(CancellationToken token)
    {
        var book = await names.Aliases(token);
        var directory = await Directory(book, token);
        var speakers = directory.Speakers.Select(pair => new { name = pair.Key, count = pair.Value });
        var groups = directory.Groups.Select(group => new { group.Id, group.Name, group.Members, count = directory.Count(group) });
        return Ok(new { book.Revision, book.Rules, speakers, groups });
    }

    [HttpPut]
    public async Task<IActionResult> ChangeSpeaker([FromBody] SpeakerChange change, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(change.Source)) return BadRequest("Choose a speaker.");
        var book = await names.Aliases(token);
        if (book.Revision != change.Revision) return Conflict(Changed);
        var rules = book.Rules.ToList();
        if (change.Target is null)
        {
            if (rules.RemoveAll(rule => rule.Source == change.Source) != 1)
                return BadRequest("This merge does not exist.");
        }
        else
        {
            // Only roots may be joined, so there can never be a cycle.
            var directory = await Directory(book, token);
            if (directory.ValidateMerge(change.Source, change.Target) is { } error) return BadRequest(error);
            rules.Add(new SpeakerAlias(change.Source, change.Target));
        }

        if (!await names.Save(book, rules, book.Groups, token)) return Conflict(Changed);
        return Ok(new { revision = book.Revision + 1 });
    }

    [HttpPut("groups")]
    public async Task<IActionResult> SaveGroup([FromBody] SpeakerGroupEdit edit, CancellationToken token)
    {
        if (edit.Revision == null) return BadRequest("Include the speaker list revision.");
        var book = await names.Aliases(token);
        if (book.Revision != edit.Revision) return Conflict(Changed);
        var directory = await Directory(book, token);
        var groups = book.Groups.ToList();
        if (directory.Edit(edit, groups, out var saved) is { } error) return BadRequest(error);
        if (!await names.Save(book, book.Rules, groups, token)) return Conflict(Changed);
        return Ok(new { saved!.Id, revision = book.Revision + 1 });
    }

    [HttpDelete("groups/{id}")]
    public async Task<IActionResult> DeleteGroup(string id, [FromQuery] long? revision, CancellationToken token)
    {
        if (revision == null) return BadRequest("Include the speaker list revision.");
        var book = await names.Aliases(token);
        if (book.Revision != revision) return Conflict(Changed);
        var groups = book.Groups.Where(group => group.Id != id).ToList();
        if (groups.Count == book.Groups.Count) return NotFound("This group does not exist.");
        if (!await names.Save(book, book.Rules, groups, token)) return Conflict(Changed);
        return NoContent();
    }
}
