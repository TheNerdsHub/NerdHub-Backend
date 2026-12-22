using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Games/merge-suggestions")]
[Authorize(Policy = Access.Admin)]
public sealed class GameMergeSuggestionsController(IMongoClient client, GameMerges merges) : ControllerBase
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private readonly IMongoCollection<GameMergeDismissal> _dismissals =
        client.GetDatabase("NH-Games").GetCollection<GameMergeDismissal>("gameMergeDismissals");

    [HttpGet]
    public async Task<object> Get([FromQuery] int page, [FromQuery] int? pageSize, CancellationToken token)
    {
        var state = await merges.Read(token);
        var games = await _games.Find(Builders<GameDetails>.Filter.Empty)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Name)
                .Include(game => game.Appid).Include(game => game.PlatformName).Include(game => game.LibrarySource)
                .Include(game => game.LibraryGameKey).Include(game => game.ManualFields)
                .Include(game => game.IsPlayniteImport).Include(game => game.NeedsSteamMetadata))
            .ToListAsync(token);
        var dismissed = await _dismissals.Find(Builders<GameMergeDismissal>.Filter.Empty).ToListAsync(token);
        var matches = GameMergeSuggestions.Find(games, state, dismissed);
        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var lastPage = Math.Max(1, (matches.Count - 1) / size + 1);
        page = Math.Clamp(page, 1, lastPage);
        return new { items = matches.Skip((page - 1) * size).Take(size), total = matches.Count, page, lastPage, pageSize = size };
    }

    [HttpPost("dismiss")]
    public async Task<IActionResult> Dismiss([FromBody] GameMergeRequest request, CancellationToken token)
    {
        if (!ObjectId.TryParse(request.SourceId, out var first) || !ObjectId.TryParse(request.TargetId, out var second) ||
            first == second) return BadRequest("Choose two different games.");

        var state = await merges.Read(token);
        if (state.Root(first) != first || state.Root(second) != second)
            return Conflict("The games changed. Refresh the merge suggestions.");
        var filter = Builders<GameDetails>.Filter.In(game => game.Id, new[] { first, second });
        if (await _games.CountDocumentsAsync(filter, cancellationToken: token) != 2)
            return NotFound("One of the games is no longer in the catalog.");

        var id = GameMergeDismissal.Key(first, second);
        var dismissal = new GameMergeDismissal(id, first, second);
        try
        {
            await _dismissals.ReplaceOneAsync(item => item.Id == id, dismissal, new ReplaceOptions { IsUpsert = true }, token);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another administrator already dismissed this pair.
        }
        return NoContent();
    }
}
