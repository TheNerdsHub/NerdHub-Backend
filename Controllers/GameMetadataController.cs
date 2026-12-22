using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.Admin)]
[Route("api/Games/metadata")]
public sealed class GameMetadataController(IMongoClient client, GameMerges merges, IgdbClient igdb,
    IMemoryCache cache, TimeProvider clock) : ControllerBase
{
    private const int PageSize = 20;
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private static readonly FilterDefinition<GameDetails> HasSteamId = Games.Gt(game => game.Appid, 0);
    private static readonly ProjectionDefinitionBuilder<GameDetails> Fields = Builders<GameDetails>.Projection;

    [HttpGet("unlinked")]
    public async Task<object> Unlinked([FromQuery] int page, CancellationToken token)
    {
        var state = await merges.Read(token);
        var filter = state.Roots & Games.Eq(game => game.IgdbId, null) &
            (!HasSteamId | Games.Eq(game => game.NeedsSteamMetadata, true));
        var total = await _games.CountDocumentsAsync(filter, cancellationToken: token);
        var lastPage = (int)Math.Clamp((total + PageSize - 1) / PageSize, 1, int.MaxValue / PageSize);
        page = Math.Clamp(page, 1, lastPage);
        var games = await _games.Find(filter).SortBy(game => game.Name).ThenBy(game => game.Id)
            .Skip((page - 1) * PageSize).Limit(PageSize)
            .Project<GameDetails>(Fields.Include(game => game.Name).Include(game => game.Appid)
                .Include(game => game.LibrarySource).Include(game => game.PlatformName).Include(game => game.IsPlayniteImport))
            .ToListAsync(token);
        var items = games.Select(game => new { game.Id, game.Name, game.Appid, game.LibrarySource, game.PlatformName, game.IsPlayniteImport });
        return new { items, total, page, lastPage, igdbEnabled = igdb.Enabled };
    }

    [HttpGet("igdb")]
    public async Task<IActionResult> Search([FromQuery, Required, StringLength(200)] string title, CancellationToken token)
    {
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var games = await igdb.Search(title, token);
            return Ok(games.Select(game => new
            {
                game.Id, game.Name, game.Slug, year = game.ReleasedAt?.Year, type = game.GameType?.Type,
                platforms = game.Platforms?.Select(platform => platform.Name), cover = game.CoverUrl("cover_small")
            }));
        }
        catch (IgdbUnavailableException error)
        {
            return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    [HttpPost("by-id/{id}/igdb")]
    public async Task<IActionResult> Link(string id, [FromBody] IgdbLink request, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId) || request.IgdbId <= 0)
            return BadRequest("Choose a NerdHub game and an IGDB result.");
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);

        var identity = Games.Eq(game => game.Id, gameId);
        var state = await merges.Read(token);
        var game = await _games.Find(identity & state.Roots)
            .Project<GameDetails>(Fields.Include(game => game.Appid).Include(game => game.IgdbId)).FirstOrDefaultAsync(token);
        if (game is null) return NotFound("This game is no longer a catalog entry.");
        if (game.Appid is > 0) return Conflict("This game uses Steam metadata.");
        if (game.IgdbId == request.IgdbId) return NoContent();
        if (game.IgdbId is not null) return Conflict("This game already has an IGDB match.");

        IgdbGame? match;
        try { match = await igdb.Get(request.IgdbId, token); }
        catch (IgdbUnavailableException error)
        {
            return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway);
        }
        if (match is null) return NotFound("This IGDB game could not be found.");

        state = await merges.Read(token);
        var filter = identity & state.Roots & !HasSteamId & Games.Eq(game => game.IgdbId, null);
        var fields = MetadataFields(match, clock.GetUtcNow());
        var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
        var result = await _games.UpdateOneAsync(filter, update, cancellationToken: token);
        if (result.MatchedCount == 0)
        {
            if (await _games.Find(identity & Games.Eq(game => game.IgdbId, request.IgdbId)).AnyAsync(token))
                return NoContent();
            return Conflict("This game changed. Refresh the list and try again.");
        }

        cache.Remove(CatalogController.FiltersCacheKey);
        return NoContent();
    }

    internal static BsonDocument MetadataFields(IgdbGame match, DateTimeOffset now)
    {
        var fields = new BsonDocument { { "igdbId", match.Id }, { "LastModifiedTime", now.UtcDateTime.ToString("o") } };

        void FillText(string field, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            fields[field] = new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { LibraryGame.IfMissing(field, ""), "" }),
                LibraryGame.Literal(value), "$" + field
            });
        }

        FillText("shortDescription", match.Summary);
        FillText("headerImage", match.CoverUrl("cover_big"));
        if (match.ReleaseDate is string releaseDate)
            fields["releaseDate"] = LibraryGame.IfMissing("releaseDate", LibraryGame.Literal(new BsonDocument
            {
                { "date", releaseDate }, { "comingSoon", match.ReleasedAt > now }
            }));

        if (match.Genres is { Length: > 0 } genres)
            fields["genres"] = LibraryGame.IfMissing("genres", LibraryGame.Literal(new BsonArray(
                genres.Select(genre => new BsonDocument
                {
                    { "genreId", genre.Id.ToString(CultureInfo.InvariantCulture) }, { "description", genre.Name }
                }))));

        void FillCompanies(string field, IEnumerable<IgdbCompany> companies)
        {
            var names = companies.Select(company => company.Company?.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();
            if (names.Length > 0) fields[field] = LibraryGame.IfMissing(field, LibraryGame.Literal(new BsonArray(names)));
        }

        if (match.InvolvedCompanies is { Length: > 0 } involved)
        {
            FillCompanies("developers", involved.Where(company => company.Developer));
            FillCompanies("publishers", involved.Where(company => company.Publisher));
        }
        return fields;
    }
}

public sealed record IgdbLink(long IgdbId);
