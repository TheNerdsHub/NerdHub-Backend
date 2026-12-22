using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/brackets")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BracketsController(IMongoClient client) : ControllerBase
{
    private readonly IMongoCollection<Bracket> _brackets = client.GetDatabase("NH-Games").GetCollection<Bracket>("brackets");
    private readonly IMongoCollection<BracketPicks> _picks = client.GetDatabase("NH-Games").GetCollection<BracketPicks>("bracketPicks");

    private FilterDefinition<Bracket> Visible(string? guildId)
    {
        if (!Access.IsBot(User)) return Builders<Bracket>.Filter.Empty;
        return Builders<Bracket>.Filter.Where(b => b.GuildId == (guildId ?? ""));
    }

    private Task<Bracket> GetBracket(string id, string? guildId, CancellationToken ct) =>
        _brackets.Find(Visible(guildId) & Builders<Bracket>.Filter.Eq(b => b.Id, id)).FirstOrDefaultAsync(ct);

    private static object Detail(Bracket bracket) => new
    {
        bracket.Id, bracket.Name, bracket.Size, bracket.Rounds, bracket.Teams, bracket.GuildId, bracket.Revision,
        matches = BracketDraw.Matches(bracket, bracket.Winners)
    };

    [HttpGet]
    [Authorize(Policy = Access.MemberOrBot)]
    public async Task<IActionResult> List(string? guildId, CancellationToken ct)
    {
        var brackets = await _brackets.Find(Visible(guildId)).SortByDescending(b => b.Id).ToListAsync(ct);
        return Ok(brackets.Select(b => new
        {
            b.Id, b.Name, b.Size, b.Rounds, template = b.Teams.Length == 0,
            completed = b.Winners.Count(w => w != null), champion = b.Winners.LastOrDefault()
        }));
    }

    [HttpGet("{id}")]
    [Authorize(Policy = Access.MemberOrBot)]
    public async Task<IActionResult> Get(string id, string? guildId, CancellationToken ct)
    {
        var bracket = await GetBracket(id, guildId, ct);
        return bracket == null ? NotFound() : Ok(Detail(bracket));
    }

    [HttpPost]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Create(CreateBracket input, CancellationToken ct)
    {
        if (input.Size is < 2 or > 128 || input.Name.Trim().Length is < 1 or > 80 ||
            input.Rounds.Length != BracketDraw.RoundCount(input.Size) ||
            input.Rounds.Any(r => string.IsNullOrWhiteSpace(r) || r.Length > 40))
            return BadRequest("Enter a bracket name, 2–128 entrants and a label for every round.");

        var template = input.Teams.Length == 0;
        if (!template && (input.Teams.Length != input.Size ||
            input.Teams.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 40) ||
            input.Teams.Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.Size))
            return BadRequest("Enter a unique name of up to 40 characters for each entrant.");

        var guild = string.IsNullOrWhiteSpace(input.GuildId) ? null : input.GuildId.Trim();
        if (guild != null && (template || guild.Length is < 17 or > 20 || !guild.All(char.IsAsciiDigit)))
            return BadRequest("Enter a numeric Discord server ID for a master bracket.");

        var bracket = new Bracket
        {
            Name = input.Name.Trim(), Size = input.Size, GuildId = guild,
            Teams = input.Teams.Select(t => t.Trim()).ToArray(),
            Rounds = input.Rounds.Select(r => r.Trim()).ToArray(),
            Winners = template ? [] : new string?[input.Size - 1]
        };
        await _brackets.InsertOneAsync(bracket, cancellationToken: ct);
        return CreatedAtAction(nameof(Get), new { id = bracket.Id }, Detail(bracket));
    }

    [HttpPut("{id}/winner")]
    [Authorize(Policy = Access.AdminOrBot)]
    public async Task<IActionResult> Winner(string id, string? guildId, ChooseWinner choice, CancellationToken ct)
    {
        var bracket = await GetBracket(id, guildId, ct);
        if (bracket == null) return NotFound();
        if (bracket.Revision != choice.Revision) return Stale();
        if (!BracketDraw.TryChoose(bracket, bracket.Winners, choice, false, out var winners, out var cleared))
            return BadRequest("Select a participant in a ready match.");
        if (Access.IsBot(User) && (choice.Winner == null || bracket.Winners[choice.Match - 1] != null))
            return Conflict("Use NerdHub to correct an existing result.");
        if (cleared > 0 && !choice.Confirm)
            return Conflict(new { cleared, message = $"This correction will clear {cleared} later result(s)." });

        bracket.Winners = winners;
        bracket.Revision++;
        var result = await _brackets.ReplaceOneAsync(b => b.Id == id && b.Revision == choice.Revision,
            bracket, cancellationToken: ct);
        return result.MatchedCount == 0 ? Stale() : Ok(Detail(bracket));
    }

    // Open installations have no account identity. Scope picks to this browser.
    private string SheetId(string id)
    {
        if (User.FindFirstValue("sub") is { } subject) return $"{id}:user:{subject}";
        const string cookie = "NerdHub.Picks";
        if (!Guid.TryParseExact(Request.Cookies[cookie], "N", out var browser))
        {
            browser = Guid.NewGuid();
            Response.Cookies.Append(cookie, browser.ToString("N"), new CookieOptions
            {
                HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Lax,
                Path = "/api/brackets", MaxAge = TimeSpan.FromDays(365)
            });
        }
        return $"{id}:browser:{browser:N}";
    }

    [HttpGet("{id}/picks")]
    [Authorize(Policy = Access.Member)]
    public Task<IActionResult> GetPicks(string id, CancellationToken ct) => Picks(id, null, ct);

    [HttpPut("{id}/picks")]
    [Authorize(Policy = Access.Member)]
    public Task<IActionResult> Pick(string id, ChooseWinner choice, CancellationToken ct) => Picks(id, choice, ct);

    private async Task<IActionResult> Picks(string id, ChooseWinner? choice, CancellationToken ct)
    {
        var bracket = await GetBracket(id, null, ct);
        if (bracket == null || bracket.Teams.Length == 0) return NotFound();
        var key = SheetId(id);
        var sheet = await _picks.Find(p => p.Id == key).FirstOrDefaultAsync(ct)
            ?? new BracketPicks { Id = key, Winners = new string?[bracket.Size - 1] };
        if (choice != null)
        {
            if (sheet.Revision != choice.Revision) return Stale();
            if (!BracketDraw.TryChoose(bracket, sheet.Winners, choice, true, out var winners, out _))
                return BadRequest("Choose one of the two teams in your matchup.");

            sheet.Winners = winners;
            sheet.Revision++;
            try
            {
                var result = await _picks.ReplaceOneAsync(p => p.Id == key && p.Revision == choice.Revision,
                    sheet, new ReplaceOptions { IsUpsert = choice.Revision == 0 }, ct);
                if (result.MatchedCount == 0 && result.UpsertedId == null) return Stale();
            }
            catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return Stale();
            }
        }
        return Ok(new { sheet.Revision, matches = BracketDraw.Matches(bracket, sheet.Winners) });
    }

    private ConflictObjectResult Stale() => Conflict("This bracket changed. Refresh and try again.");
}
