using System.ComponentModel.DataAnnotations;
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
public sealed class GameLookupController(IMongoClient client, UserMappingService users, SteamStoreRegion region) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private const string OwnersField = "ownedBy.steamId";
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
        // In a manual lookup, two aliases for the same linked account represent one player.
        var partySize = query.DiscordIds ? participants.Length : unique.Length + unresolved.Count;
        var targetSize = query.PartySize ?? partySize;
        if (query.PartySize > partySize)
            return Problem($"The requested group size is {targetSize}, but only {partySize} distinct players were selected.",
                statusCode: StatusCodes.Status400BadRequest);

        if (partySize < 2)
            return Ok(new { users = unique, unresolved, partySize, targetSize, games = Array.Empty<object>(), total = 0 });

        var steamIds = unique.Select(mapping => mapping.SteamId).ToArray();
        var eligible = Games.Gt(game => game.Appid, 0) &
            (Games.Eq("priceObservation.status", PriceObservation.Free) |
                (Games.Eq(game => game.PriceObservation, null) & Games.Eq(game => game.IsFree, true)));
        if (steamIds.Length > 0)
        {
            var paid = Games.Eq("partyPlay.singleCopy", true);
            if (steamIds.Length >= targetSize)
                paid |= Games.Eq("partyPlay.singleCopy", false) & HasEnoughCopies(steamIds, targetSize, query.MaxBuyers);
            eligible |= Games.AnyIn(OwnersField, steamIds) & paid;
        }

        var filter = Games.Lte("partyPlay.minPlayers", targetSize)
            & (Games.Gte("partyPlay.maxPlayers", targetSize) | Games.Gte("partyPlay.mod.maxPlayers", targetSize))
            & eligible;
        var limit = Math.Clamp(query.Limit, 1, 25);
        var projection = Builders<GameDetails>.Projection.Include(game => game.Appid).Include(game => game.Name)
            .Include(game => game.Metacritic).Include(game => game.PriceOverview).Include(game => game.PriceObservation)
            .Include(game => game.IsFree).Include(game => game.PartyPlay).Include(OwnersField);
        var games = await _games.Find(filter)
            .Sort(Builders<GameDetails>.Sort.Descending("metacritic.score").Ascending(game => game.Name).Ascending(game => game.Id))
            .Limit(limit)
            .Project<GameDetails>(projection)
            .ToListAsync(token);
        var total = games.Count == limit
            ? await _games.CountDocumentsAsync(filter, cancellationToken: token) : games.Count;
        var results = games.Select(game =>
        {
            var owners = steamIds.Intersect(game.OwnedBy?.SteamId ?? []).ToArray();
            var singleCopy = game.PartyPlay?.SingleCopy == true;
            var freeToClaim = game.Appid is > 0 && (game.PriceObservation?.Status == PriceObservation.Free ||
                (game.PriceObservation is null && game.IsFree == true));
            return new
            {
                game.Appid, game.Name, game.Metacritic, game.PriceOverview, game.PriceObservation, game.IsFree, game.PartyPlay,
                freeToClaim,
                hostSteamId = singleCopy && !freeToClaim ? owners.FirstOrDefault() : null,
                ownerSteamIds = owners,
                buyersNeeded = singleCopy || freeToClaim ? 0 : Math.Max(0, targetSize - owners.Length),
                missingSteamIds = singleCopy || freeToClaim || targetSize < partySize ? [] : steamIds.Except(owners)
            };
        });
        return Ok(new { users = unique, unresolved, partySize, targetSize, games = results, total });
    }

    private FilterDefinition<GameDetails> HasEnoughCopies(string[] steamIds, int targetSize, int maxBuyers)
    {
        var eligible = HasOwners(steamIds, targetSize);
        if (maxBuyers == 0) return eligible;

        var onSale = Games.Gt(game => game.Appid, 0) &
            Games.Eq("priceObservation.status", PriceObservation.Priced) &
            Games.Eq("priceObservation.country", region.Country) &
            Games.Eq("priceOverview.currency", region.Currency) &
            Games.Gt("priceOverview.discountPercent", 0);
        return eligible | (onSale & HasOwners(steamIds, Math.Max(1, targetSize - maxBuyers)));
    }

    private static FilterDefinition<GameDetails> HasOwners(string[] steamIds, int requiredOwners)
    {
        // The shared lookup already requires at least one owner from the roster.
        if (requiredOwners == 1) return Games.Empty;
        if (requiredOwners == steamIds.Length) return Games.All(OwnersField, steamIds);

        var owners = new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$isArray", "$" + OwnersField), "$" + OwnersField, new BsonArray()
        });
        var matching = new BsonDocument("$setIntersection", new BsonArray { LibraryGame.Literal(new BsonArray(steamIds)), owners });
        return new BsonDocument("$expr", new BsonDocument("$gte", new BsonArray
        {
            new BsonDocument("$size", matching), requiredOwners
        }));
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
    [Range(0, 2)]
    public int MaxBuyers { get; set; }
    [Range(2, 100)]
    public int? PartySize { get; set; }
}
