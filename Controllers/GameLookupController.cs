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
public sealed class GameLookupController(IMongoClient client, UserMappingService users, GameMerges merges,
    PartyPlanner planner, PlatformRegistry platforms, CatalogChanges changes, SteamStoreRegion region) : ControllerBase
{
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private static readonly ProjectionDefinition<GameDetails> DetailProjection =
        Builders<GameDetails>.Projection.Combine(SteamService.ListProjection,
            Builders<GameDetails>.Projection.Include(game => game.Storefronts).Include(game => game.UsPrices)
                .Include(game => game.IgdbId).Include(game => game.ItadId).Include(game => game.EditRevision)
                .Include(game => game.PartyPlay)
                .Include(game => game.IgdbPlatforms).Include(game => game.ExcludedStoreIds).Include("providerDefaults.storefronts")
                .Include(game => game.ManualFields).Include(game => game.PortraitImage)
                .Include(game => game.HeaderArt).Include(game => game.PortraitArt));
    private static readonly SortDefinition<GameDetails> SortByName = Builders<GameDetails>.Sort.Ascending(game => game.Name)
        .Ascending(game => game.Id);

    [HttpGet]
    [ProducesResponseType<GameLookupResponse>(200)]
    public async Task<IActionResult> Lookup([FromQuery] int? appId, [FromQuery] string? name, CancellationToken token)
    {
        var state = await merges.Read(token);
        if (appId is > 0)
        {
            var exact = await _games.Find(Games.Eq(game => game.Appid, appId))
                .Project<GameDetails>(DetailProjection).FirstOrDefaultAsync(token);
            return exact is null ? NotFound() : Ok(await Describe(exact, state, token));
        }

        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) return BadRequest("Enter an App ID or game name.");
        var pattern = Regex.Escape(name.Trim());
        var exactPattern = new BsonRegularExpression("^" + pattern + "$", "i");
        var exactName = await _games.Find(Games.Regex(game => game.Name, exactPattern))
            .Sort(SortByName).Project<GameDetails>(DetailProjection).FirstOrDefaultAsync(token);
        if (exactName is not null) return Ok(await Describe(exactName, state, token));

        var exactAlias = await _games.Find(Games.Regex("searchAliases", exactPattern))
            .Sort(SortByName).Project<GameDetails>(DetailProjection).FirstOrDefaultAsync(token);
        if (exactAlias is not null) return Ok(await Describe(exactAlias, state, token));

        var regex = new BsonRegularExpression(pattern, "i");
        var names = Games.Regex(game => game.Name, regex) | Games.Regex("searchAliases", regex);
        var matches = await _games.Aggregate().Match(await OnePerTitle(names, state, token))
            .Sort(SortByName).Limit(11).Project<GameDetails>(DetailProjection).ToListAsync(token);
        return matches.Count switch
        {
            0 => NotFound(),
            1 => Ok(await Describe(matches[0], state, token)),
            _ => Ok(new GameLookupResponse(Matches: matches.Take(10).Select(game => new GameName(game.Name, game.Appid)).ToArray(), HasMore: matches.Count > 10))
        };
    }

    [HttpGet("random")]
    [ProducesResponseType<GameLookupResponse>(200)]
    public async Task<IActionResult> Random([FromQuery] string? genre, [FromQuery] string? platform, CancellationToken token)
    {
        var state = await merges.Read(token);
        var query = await SteamService.BuildListFilter(new GameListQuery { Genre = genre },
            _games, platforms.Current, state, token);
        IReadOnlyList<ObjectId>? ids = null;
        if (!string.IsNullOrWhiteSpace(platform))
        {
            var index = await changes.Read(CatalogAvailability.CacheKey,
                () => CatalogAvailability.Load(_games, platforms.Current, region, token));
            ids = index.PlatformEditions(platform);
            if (ids.Count == 0) return NotFound();
            query &= Games.In(game => game.Id, ids);
        }
        var hasGenre = !string.IsNullOrWhiteSpace(genre);
        query = !hasGenre && ids == null ? state.Roots : await OnePerTitle(query, state, token, hasGenre ? null : ids);
        var selected = await _games.Aggregate().Match(query).Sample(1)
            .Project<GameDetails>(DetailProjection).FirstOrDefaultAsync(token);
        return selected is null ? NotFound() : Ok(await Describe(selected, state, token));
    }

    [HttpPost("shared")]
    [ProducesResponseType<SharedGameResponse>(200)]
    public async Task<IActionResult> Shared([FromBody] SharedGameLookup query, CancellationToken token)
    {
        var participants = query.Participants
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (participants.Length > 100 || participants.Any(name => name.Length > 80))
            return BadRequest("Too many participants or a participant name is too long.");

        var identities = await users.ReadIdentitiesAsync(token);
        var mappings = query.DiscordIds ? identities.Members : identities.Mappings;
        var linked = new List<SteamAccount>();
        var unresolved = new List<string>();
        foreach (var item in participants)
        {
            var matching = mappings.Where(mapping => query.DiscordIds ? mapping.DiscordId == item :
                mapping.SteamId == item || string.Equals(mapping.Username, item, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mapping.Nickname, item, StringComparison.OrdinalIgnoreCase))
                .Select(mapping => identities.MemberFor(mapping.SteamId) ?? mapping)
                .DistinctBy(mapping => mapping.SteamId).Take(2).ToArray();
            if (matching.Length == 1) linked.Add(matching[0]);
            else unresolved.Add(item);
        }

        var unique = linked.DistinctBy(mapping => mapping.SteamId).ToArray();
        // In a manual lookup, several accounts or names for the same person count once.
        var partySize = query.DiscordIds ? participants.Length : unique.Length + unresolved.Count;
        var targetSize = query.PartySize ?? partySize;
        if (query.PartySize > partySize)
            return Problem($"The requested group size is {targetSize}, but only {partySize} distinct players were selected.",
                statusCode: StatusCodes.Status400BadRequest);

        if (partySize < 2)
            return Ok(new SharedGameResponse(unique, unresolved, partySize, targetSize, [], 0));

        var request = new PartyRequest(unique.Select(mapping => mapping.SteamId).ToArray(), partySize, targetSize,
            query.MaxBuyers, query.Mods, query.AllowUnknown, query.Store, query.InPerson, IncludeUnverified: query.IncludeUnverified);
        var matches = await planner.Find(request, identities, token);
        return Ok(new SharedGameResponse(unique, unresolved, partySize, targetSize,
            Examples(matches, Math.Clamp(query.Limit, 1, 25)), matches.Length));
    }

    // Keep the highest-ranked result, then show an example of each requested
    // fallback before filling the remaining slots in planner order.
    internal static PartyCandidate[] Examples(PartyCandidate[] matches, int limit)
    {
        if (matches.Length <= limit) return matches;
        var examples = matches.DistinctBy(game => game.Mode.Unverified ? 2 : game.CompatibilityUnknown ? 1 : 0)
            .Take(limit).Select(game => game.Id).ToHashSet();
        foreach (var game in matches)
        {
            if (examples.Count >= limit) break;
            examples.Add(game.Id);
        }
        return matches.Where(game => examples.Contains(game.Id)).ToArray();
    }

    // Filter real editions before de-duplicating. This keeps the selected edition's
    // links and prevents games with several matching editions getting extra draws.
    private async Task<FilterDefinition<GameDetails>> OnePerTitle(FilterDefinition<GameDetails> filter,
        GameMergeState state, CancellationToken token, IReadOnlyList<ObjectId>? knownMatches = null)
    {
        if (state.Parents.Count == 0) return filter;
        var members = state.Parents.Keys.Select(ObjectId.Parse).Concat(state.Parents.Values).Distinct();
        var matches = knownMatches != null ? knownMatches.Intersect(members) :
            await _games.Find(Games.In(game => game.Id, members) & filter).Project(game => game.Id).ToListAsync(token);
        var duplicates = matches.GroupBy(state.Root).SelectMany(group =>
            group.OrderBy(id => id != group.Key).ThenBy(id => id).Skip(1)).ToArray();
        return duplicates.Length == 0 ? filter : filter & Games.Nin(game => game.Id, duplicates);
    }

    private async Task<GameLookupResponse> Describe(GameDetails game, GameMergeState state, CancellationToken token)
    {
        // Capture the selected edition before Combine unions the root's systems.
        var map = platforms.Current;
        var systems = game.Platforms?.ToBsonDocument();
        var names = map.Entries.Where(entry => entry.System &&
                systems?.GetValue(entry.Id, false) is { IsBoolean: true, AsBoolean: true })
            .Select(entry => entry.SystemLabel ?? entry.Name);
        if (!string.IsNullOrWhiteSpace(game.PlatformName))
        {
            var entry = map.Resolve(game.PlatformName, "platform");
            names = names.Append(entry?.SystemLabel ?? entry?.Name ?? game.PlatformName);
        }
        var labels = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        game = await merges.Combine(game, state, token);
        var identities = await users.ReadIdentitiesAsync(token);
        identities.Collapse(game);
        var ownerLabels = (game.OwnedBy?.SteamId ?? []).Distinct(StringComparer.Ordinal)
            .Select(identities.MemberFor).OfType<SteamAccount>().ToDictionary(account => account.SteamId,
                account => string.IsNullOrWhiteSpace(account.Nickname) ? account.Username : account.Nickname);
        var detail = Access.IsBot(User) ? GameDetailResponse.ForBot(game, ownerLabels.Keys)
            : new GameDetailResponse(game, includeOwners: true);
        return new(detail, ownerLabels,
            PlatformLabels: labels.Length == 0 ? detail.Availability?.Platforms : labels);
    }
}

public sealed class SharedGameLookup
{
    public string[] Participants { get; set; } = [];
    public bool DiscordIds { get; set; }
    public int Limit { get; set; } = 10;
    [Required, RegularExpression("^(include|off|only)$")] public string Mods { get; set; } = "include";
    public bool AllowUnknown { get; set; }
    public bool IncludeUnverified { get; set; }
    public bool InPerson { get; set; }
    [StringLength(80)] public string? Store { get; set; }
    [Range(0, 2)]
    public int MaxBuyers { get; set; }
    [Range(2, 100)]
    public int? PartySize { get; set; }
}

public sealed record GameName(string? Name, int? Appid);
public sealed record GameLookupResponse(GameDetailResponse? Game = null,
    Dictionary<string, string>? OwnerLabels = null, GameName[]? Matches = null, bool? HasMore = null,
    string[]? PlatformLabels = null);
public sealed record SharedGameResponse(SteamAccount[] Users, List<string> Unresolved, int PartySize,
    int TargetSize, PartyCandidate[] Games, int Total);
