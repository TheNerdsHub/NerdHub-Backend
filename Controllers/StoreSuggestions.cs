using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

public sealed partial class ManualGamesController
{
    [HttpGet("by-id/{id}/store-suggestions")]
    [Authorize(Policy = Access.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> StoreSuggestions(string id, [FromQuery] long expectedRevision,
        [FromQuery, StringLength(200)] string? title, CancellationToken token)
    {
        if (!igdb.Enabled) return StatusCode(StatusCodes.Status503ServiceUnavailable, "IGDB is not configured.");
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var edition = await _games.Find(game => game.Id == gameId)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.EditRevision)
                .Include(game => game.IgdbId).Include(game => game.Appid).Include(game => game.PlatformName)
                .Include(game => game.Storefronts).Include(game => game.ExcludedStoreIds)
                .Include(game => game.ManualFields).Include("providerDefaults.storefronts"))
            .FirstOrDefaultAsync(token);
        if (edition == null) return NotFound();
        if (edition.EditRevision != expectedRevision)
            return Conflict("This edition has changed. Reopen the editor before looking for links.");
        if (edition.IgdbId is not > 0) return BadRequest("Link this edition to IGDB first.");

        try
        {
            var review = await igdb.SuggestStores(edition, title, platforms.Current, token);
            return review == null ? NotFound("The linked game could not be found on IGDB.") : Ok(review);
        }
        catch (IgdbUnavailableException error)
        {
            return StatusCode(StatusCodes.Status502BadGateway, error.Message);
        }
    }
}
