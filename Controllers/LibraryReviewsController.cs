using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.Admin)]
[Route("api/library-reviews")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LibraryReviewsController(LibraryReconciliation library, IMongoClient client, UserMappingService users) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var rows = await library.Reviews.Find(Builders<LibraryReview>.Filter.Empty)
            .SortByDescending(row => row.CheckedAt).ThenBy(row => row.Id).ToListAsync(token);
        var labels = (await users.GetSteamMappingsAsync(token, rows.Select(row => row.SteamId)))
            .ToDictionary(user => user.SteamId, user => user.Nickname ?? user.Username);
        return Ok(rows.Select(row => new
        {
            row.Id, row.Source, row.Status, row.Revision, row.CheckedAt, row.LastSuccess, row.LastComplete,
            owner = labels.GetValueOrDefault(row.SteamId) ?? $"Account ending {row.SteamId[^6..]}",
            added = row.Added.Length, missing = row.Missing.Length
        }));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Details(string id, CancellationToken token, [FromQuery] bool added = false, [FromQuery] int page = 1)
    {
        var row = await library.Reviews.Find(row => row.Id == id).FirstOrDefaultAsync(token);
        if (row is null) return NotFound();
        var all = added ? row.Added : row.Missing;
        const int size = 30;
        var last = Math.Max(1, (all.Length + size - 1) / size);
        page = Math.Clamp(page, 1, last);
        var ids = all.Skip((page - 1) * size).Take(size).ToArray();
        var games = await _games.Find(Builders<GameDetails>.Filter.In(game => game.Id, ids))
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                .Include(game => game.Name).Include(game => game.LibrarySource)).SortBy(game => game.Name)
            .ToListAsync(token);
        return Ok(new
        {
            row.Revision, page, last, items = games.Select(game => new { game.Id, game.Appid, game.Name, game.LibrarySource }),
            deleted = ids.Length - games.Count
        });
    }

    public sealed record KeepCopy(string GameId, long Revision);

    [HttpPost("{id}/keep")]
    public async Task<IActionResult> Keep(string id, KeepCopy request, CancellationToken token)
    {
        if (!ObjectId.TryParse(request.GameId, out var game)) return BadRequest("Choose a game.");
        var filter = Builders<LibraryReview>.Filter;
        var saved = await library.Reviews.UpdateOneAsync(
            filter.Eq(row => row.Id, id) & filter.Eq(row => row.Revision, request.Revision) & filter.AnyEq(row => row.Missing, game),
            Builders<LibraryReview>.Update.Pull(row => row.Missing, game)
                .AddToSet(row => row.Kept, game).Inc(row => row.Revision, 1), cancellationToken: token);
        return saved.MatchedCount == 1 ? NoContent() : Conflict("This review changed. Refresh the list.");
    }
}
