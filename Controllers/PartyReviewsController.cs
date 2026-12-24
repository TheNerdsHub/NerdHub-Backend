using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/party")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PartyReviewsController(IMongoClient mongo, GameMerges merges, CatalogChanges changes, UserMappingService users,
    IConfiguration settings, TimeProvider clock) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly IMongoCollection<PartySuggestion> _suggestions =
        mongo.GetDatabase("NH-Games").GetCollection<PartySuggestion>("partySuggestions");

    public sealed record Suggestion(string GameId, [Required, StringLength(1000)] string Summary, bool Broken);

    [Authorize(Policy = Access.Member), HttpPost("suggestions")]
    public async Task<IActionResult> Suggest(Suggestion request, CancellationToken token)
    {
        if (!ObjectId.TryParse(request.GameId, out var id) || string.IsNullOrWhiteSpace(request.Summary))
            return BadRequest("Provide a game and a short description.");
        var root = (await merges.Read(token)).Root(id);
        if (!await _games.Find(game => game.Id == root).AnyAsync(token)) return NotFound();
        // One pending report per member and title. Replacing a suggestion also
        // replaces its ticket so an admin cannot dismiss a later correction.
        var owner = User.Identity?.IsAuthenticated == true ? MemberKey.For(User, settings) : "local";
        var key = $"{owner}-{root}";
        var suggestion = new PartySuggestion(key, root, Guid.NewGuid().ToString("N"), request.Summary.Trim(),
            request.Broken, clock.GetUtcNow().UtcDateTime);
        await _suggestions.ReplaceOneAsync(item => item.Id == key, suggestion, new ReplaceOptions { IsUpsert = true }, token);
        changes.Publish();
        return NoContent();
    }

    [Authorize(Policy = Access.Admin), HttpDelete("suggestions/{id}")]
    public async Task<IActionResult> Resolve(string id, CancellationToken token)
    {
        if ((await _suggestions.DeleteOneAsync(item => item.Ticket == id, token)).DeletedCount == 0)
            return Conflict("The suggestion changed. Refresh the queue.");
        changes.Publish();
        return NoContent();
    }

    private sealed record Entry(ObjectId Id, string Name, int Owners, bool Hint, bool Reviewed, PartySuggestion[] Reports);

    private async Task<Entry[]> Queue(CancellationToken token)
    {
        var state = await merges.Read(token);
        var identities = await users.ReadIdentitiesAsync(token);
        var reports = (await _suggestions.Find(Builders<PartySuggestion>.Filter.Empty)
            .SortByDescending(item => item.CreatedAt).ToListAsync(token)).ToLookup(item => state.Root(item.GameId));
        var editions = await _games.Find(Builders<GameDetails>.Filter.Empty)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Name)
                .Include(game => game.PartyPlay).Include(game => game.Categories)
                .Include("ownedBy.steamId").Include("manualOwners.name")).ToListAsync(token);
        return editions.GroupBy(game => state.Root(game.Id)).Select(group =>
        {
            var root = group.FirstOrDefault(game => game.Id == group.Key);
            var owners = group.SelectMany(game => game.OwnedBy?.SteamId ?? []).Select(identities.PrimaryId).Distinct().Count() +
                group.SelectMany(game => game.ManualOwners ?? []).Select(owner => owner.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var hint = group.SelectMany(game => game.Categories ?? []).Any(tag => tag.Description is { } label &&
                (label.Contains("multi", StringComparison.OrdinalIgnoreCase) || label.Contains("co-op", StringComparison.OrdinalIgnoreCase)));
            return new Entry(group.Key, root?.Name ?? "Untitled", owners, hint, group.Any(game => game.PartyPlay != null),
                reports[group.Key].ToArray());
        })
            .OrderByDescending(entry => entry.Reports.Any(report => report.Broken))
            .ThenByDescending(entry => entry.Reports.Length).ThenByDescending(entry => entry.Owners)
            .ThenByDescending(entry => entry.Hint).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Id).ToArray();
    }

    [Authorize(Policy = Access.Admin), HttpGet("review")]
    public async Task<IActionResult> Review(CancellationToken token, [FromQuery] int page = 1, [FromQuery] bool shared = true,
        [FromQuery] bool reviewed = false, [FromQuery] string? search = null)
    {
        var queue = await changes.Read("party-review", () => Queue(token));
        var term = search?.Trim();
        var pending = queue.Where(entry => reviewed ? entry.Reviewed :
                entry.Reports.Length != 0 || !entry.Reviewed && (!shared || entry.Owners >= 2))
            .Where(entry => string.IsNullOrEmpty(term) || entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        const int size = 20;
        var last = Math.Max(1, (pending.Length + size - 1) / size);
        page = Math.Clamp(page, 1, last);
        return Ok(new
        {
            page, last, total = pending.Length, unreviewed = queue.Count(entry => !entry.Reviewed && entry.Owners >= 2),
            reports = queue.Sum(entry => entry.Reports.Length),
            items = pending.Skip((page - 1) * size).Take(size).Select(entry => new
            {
                entry.Id, entry.Name, entry.Owners, entry.Hint, entry.Reviewed,
                reports = entry.Reports.Select(report => new { report.Ticket, report.Broken, report.Summary, report.CreatedAt })
            })
        });
    }
}
