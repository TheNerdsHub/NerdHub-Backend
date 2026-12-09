using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.AdminOrBot)]
[Route("api/game-lookup")]
public sealed class GameLookupController(IMongoClient client, UserMappingService users) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private static readonly SortDefinition<GameDetails> SortByName = Builders<GameDetails>.Sort.Ascending(game => game.Name)
        .Ascending(game => game.Id);

    [HttpGet]
    public async Task<IActionResult> Lookup([FromQuery] int? appId, [FromQuery] string? name, CancellationToken token)
    {
        var steam = Games.Gt(game => game.Appid, 0);
        if (appId is > 0)
        {
            var exact = await _games.Find(Games.Eq(game => game.Appid, appId))
                .Project<GameDetails>(SteamService.ListProjection).FirstOrDefaultAsync(token);
            return exact is null ? NotFound() : Ok(await Describe(exact, token));
        }

        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) return BadRequest("Enter an App ID or game name.");
        var pattern = Regex.Escape(name.Trim());
        var exactName = await _games.Find(steam & Games.Regex(game => game.Name, new BsonRegularExpression("^" + pattern + "$", "i")))
            .Sort(SortByName).Project<GameDetails>(SteamService.ListProjection).FirstOrDefaultAsync(token);
        if (exactName is not null) return Ok(await Describe(exactName, token));

        var matches = await _games.Find(steam & Games.Regex(game => game.Name, new BsonRegularExpression(pattern, "i")))
            .Sort(SortByName).Limit(11).Project<GameDetails>(SteamService.ListProjection).ToListAsync(token);
        return matches.Count switch
        {
            0 => NotFound(),
            1 => Ok(await Describe(matches[0], token)),
            _ => Ok(new { matches = matches.Take(10).Select(game => new { game.Name, game.Appid }), hasMore = matches.Count > 10 })
        };
    }

    [HttpGet("random")]
    public async Task<IActionResult> Random([FromQuery] string? genre, [FromQuery] string? platform, CancellationToken token)
    {
        var query = SteamService.BuildListFilter(new GameListQuery { Genre = genre, Platform = platform });
        var selected = await _games.Aggregate().Match(query & Games.Gt(game => game.Appid, 0)).Sample(1)
            .Project<GameDetails>(SteamService.ListProjection).FirstOrDefaultAsync(token);
        return selected is null ? NotFound() : Ok(await Describe(selected, token));
    }

    [HttpPost("shared")]
    public async Task<IActionResult> Shared([FromBody] SharedGameLookup query, CancellationToken token)
    {
        var participants = query.Participants
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (participants.Length > 100 || participants.Any(name => name.Length > 80))
            return BadRequest("Too many participants or a participant name is too long.");

        var mappings = await users.ResolveParticipantsAsync(participants, query.DiscordIds, token);
        var linked = new List<UserMapping>();
        var unresolved = new List<string>();
        foreach (var item in participants)
        {
            var matching = mappings.Where(mapping => query.DiscordIds ? mapping.DiscordId == item :
                mapping.SteamId == item || string.Equals(mapping.Username, item, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mapping.Nickname, item, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matching.Length == 1) linked.Add(matching[0]);
            else unresolved.Add(item);
        }

        var unique = linked.DistinctBy(mapping => mapping.SteamId).ToArray();
        if (unique.Length < 2) return Ok(new { users = unique, unresolved, games = Array.Empty<object>(), total = 0 });

        var filter = Games.Gt(game => game.Appid, 0) & Games.All("ownedBy.steamId", unique.Select(mapping => mapping.SteamId));
        var games = await _games.Find(filter)
            .Sort(Builders<GameDetails>.Sort.Descending("metacritic.score").Ascending(game => game.Name).Ascending(game => game.Id))
            .Limit(Math.Clamp(query.Limit, 1, 25))
            .Project(game => new { game.Appid, game.Name, game.Metacritic, game.PriceOverview, game.PriceObservation, game.IsFree })
            .ToListAsync(token);
        var total = games.Count == Math.Clamp(query.Limit, 1, 25)
            ? await _games.CountDocumentsAsync(filter, cancellationToken: token) : games.Count;
        return Ok(new { users = unique, unresolved, games, total });
    }

    private async Task<object> Describe(GameDetails game, CancellationToken token)
    {
        var accounts = await users.GetUserMappingsAsync(game.OwnedBy?.SteamId ?? [], token);
        return new
        {
            game,
            ownerLabels = accounts.ToDictionary(account => account.SteamId, account => account.Nickname ?? account.Username)
        };
    }
}

public sealed class SharedGameLookup
{
    public string[] Participants { get; set; } = [];
    public bool DiscordIds { get; set; }
    public int Limit { get; set; } = 10;
}
