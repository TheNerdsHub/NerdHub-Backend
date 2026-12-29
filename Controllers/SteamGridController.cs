using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/Games/by-id/{id}/steamgriddb")]
[Authorize(Policy = Access.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SteamGridController(IMongoClient mongo, SteamGridArtwork artwork) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private string? Subject => User.FindFirst("sub")?.Value;

    [HttpGet("search")]
    public Task<IActionResult> Search(string id, [StringLength(200)] string? title, CancellationToken token) =>
        ForGame(id, token, async editor => string.IsNullOrWhiteSpace(title)
            ? BadRequest("Enter a game title.") : Ok(await artwork.Search(editor, title, token)));

    [HttpGet]
    public Task<IActionResult> Choices(string id, string? slot, [StringLength(32)] string? matchToken, CancellationToken token,
        [Range(0, 10000)] int page = 0) =>
        ForGame(id, token, async editor =>
        {
            SteamGrid.Slot? kind = slot switch
            {
                "header" => SteamGrid.Slot.Header,
                "hero" => SteamGrid.Slot.Hero,
                "portrait" => SteamGrid.Slot.Cover,
                _ => null
            };
            if (kind == null) return BadRequest("Choose a header, hero or portrait.");
            return Ok(await artwork.Options(editor, kind.Value, matchToken, token, page));
        });

    private async Task<IActionResult> ForGame(string id, CancellationToken token,
        Func<SteamGridArtwork.Context, Task<IActionResult>> read)
    {
        if (!artwork.Enabled) return Problem("SteamGridDB is not configured.", statusCode: 503);
        if (!ObjectId.TryParse(id, out var edition)) return NotFound();
        var game = await _games.Find(row => row.Id == edition).Project<GameDetails>(
            Builders<GameDetails>.Projection.Include(row => row.Appid).Include(row => row.EditRevision)).FirstOrDefaultAsync(token);
        if (game == null) return NotFound();
        try { return await read(new(Subject, edition, game.EditRevision, game.Appid)); }
        catch (InvalidDataException error) { return BadRequest(error.Message); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return Problem("SteamGridDB is rate limiting requests. Try again shortly.", statusCode: 429);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or FormatException ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Problem("SteamGridDB is unavailable. Check the API key or try again later.", statusCode: 502);
        }
    }

    [HttpGet("preview")]
    public async Task<IActionResult> Preview(string id, [StringLength(32)] string? key, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var edition) || key == null) return NotFound();
        try
        {
            var preview = await artwork.Load(Subject, edition, key, token);
            if (preview == null) return NotFound();
            Response.Headers.XContentTypeOptions = "nosniff";
            return File(preview.Cover.Bytes, "image/webp");
        }
        catch (InvalidDataException) { return UnprocessableEntity(); }
        catch (Exception error) when (error is HttpRequestException or IOException ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return StatusCode(502);
        }
    }
}
