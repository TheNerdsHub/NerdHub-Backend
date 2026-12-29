using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/brackets")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BracketsController(IMongoClient client, TimeProvider clock, IConfiguration settings) : ControllerBase
{
    private readonly IMongoCollection<Bracket> _brackets = client.GetDatabase("NH-Games").GetCollection<Bracket>("brackets");
    private readonly IMongoCollection<BracketPicks> _picks = client.GetDatabase("NH-Games").GetCollection<BracketPicks>("bracketPicks");

    private readonly IMongoCollection<MemberProfile> _profiles = client.GetDatabase("NH-Games").GetCollection<MemberProfile>("memberProfiles");

    private FilterDefinition<Bracket> Visible(string? guildId)
    {
        if (!Access.IsBot(User)) return Builders<Bracket>.Filter.Empty;
        return Builders<Bracket>.Filter.Where(b => b.DiscordEnabled || b.GuildId == (guildId ?? ""));
    }

    private Task<Bracket> GetBracket(string id, string? guildId, CancellationToken ct) =>
        _brackets.Find(Visible(guildId) & Builders<Bracket>.Filter.Eq(b => b.Id, id)).FirstOrDefaultAsync(ct);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static string Tag(string id, int revision, bool locked) => $"W/\"bracket-{id}-{revision}-{(locked ? 1 : 0)}\"";

    private object Detail(Bracket bracket) => new
    {
        bracket.Id, bracket.Name, bracket.Size, bracket.Rounds, bracket.Teams, bracket.GuildId, discordEnabled = bracket.DiscordEnabled || bracket.GuildId != null, bracket.Revision,
        bracket.PickDeadline, picksLocked = bracket.PickDeadline <= Now, bracket.Corrections,
        matches = BracketDraw.Matches(bracket, bracket.Winners)
    };

    [HttpGet]
    [Authorize(Policy = Access.MemberOrBot)]
    public async Task<IActionResult> List(string? guildId, CancellationToken ct)
    {
        var brackets = await _brackets.Find(Visible(guildId)).SortByDescending(b => b.Id)
            .Project<Bracket>(Builders<Bracket>.Projection.Exclude(b => b.Corrections)).ToListAsync(ct);
        return Ok(brackets.Select(b => new
        {
            b.Id, b.Name, b.Size, b.Rounds, b.PickDeadline, template = b.Teams.Length == 0,
            completed = b.Winners.Count(w => w != null), champion = b.Winners.LastOrDefault()
        }));
    }

    [HttpGet("{id}")]
    [Authorize(Policy = Access.MemberOrBot)]
    public async Task<IActionResult> Get(string id, string? guildId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(id, out _)) return NotFound();
        if (Request.Headers.ContainsKey("If-None-Match"))
        {
            var stamp = await _brackets.Find(Visible(guildId) & Builders<Bracket>.Filter.Eq(b => b.Id, id))
                .Project(b => new { b.Revision, b.PickDeadline }).FirstOrDefaultAsync(ct);
            if (stamp == null) return NotFound();
            var tag = Tag(id, stamp.Revision, stamp.PickDeadline <= Now);
            if (Request.Headers.GetCommaSeparatedValues("If-None-Match").Any(value => value == tag || value == "*"))
            {
                Response.Headers.ETag = tag;
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }
        var bracket = await GetBracket(id, guildId, ct);
        if (bracket == null) return NotFound();
        Response.Headers.ETag = Tag(id, bracket.Revision, bracket.PickDeadline <= Now);
        return Ok(Detail(bracket));
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (!ObjectId.TryParse(id, out _)) return NotFound();
        var result = await _brackets.DeleteOneAsync(b => b.Id == id, ct);
        if (result.DeletedCount == 0) return NotFound();

        // Picks are separate documents keyed by bracket ID and user or browser.
        var prefix = id + ":";
        await _picks.DeleteManyAsync(p => p.Id.StartsWith(prefix), CancellationToken.None);
        return NoContent();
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

        var deadline = input.PickDeadline?.UtcDateTime;
        if (deadline != null && (template || deadline <= Now))
            return BadRequest("Set a future pick deadline on a master bracket.");

        var guild = string.IsNullOrWhiteSpace(input.GuildId) ? null : input.GuildId.Trim();
        if (guild != null && (template || guild.Length is < 17 or > 20 || !guild.All(char.IsAsciiDigit)))
            return BadRequest("Enter a numeric Discord server ID for a master bracket.");

        var bracket = new Bracket
        {
            Name = input.Name.Trim(), Size = input.Size, GuildId = guild, DiscordEnabled = !template && guild == null && input.DiscordEnabled,
            PickDeadline = deadline,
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
        if (bracket.PickDeadline > Now) return Conflict("Results can be entered once picks close.");
        if (!BracketDraw.TryChoose(bracket, bracket.Winners, choice, false, out var winners, out var cleared))
            return BadRequest("Select a participant in a ready match.");
        if (Access.IsBot(User) && (choice.Winner == null || bracket.Winners[choice.Match - 1] != null))
            return Conflict("Use NerdHub to correct an existing result.");
        if (cleared > 0 && !choice.Confirm)
            return Conflict(new { cleared, message = $"This correction will clear {cleared} later result(s)." });

        if (bracket.Winners[choice.Match - 1] is { } previous && previous != choice.Winner)
        {
            var removed = bracket.Winners.Select((winner, index) => (winner, index))
                .Where(pair => pair.index != choice.Match - 1 && pair.winner != null && winners[pair.index] == null)
                .Select(pair => new ClearedMatch(pair.index + 1, pair.winner!)).ToArray();
            var entry = new BracketCorrection(bracket.Revision + 1, choice.Match, previous, choice.Winner, Now, removed);
            bracket.Corrections = [entry, .. bracket.Corrections.Take(99)];
        }
        bracket.Winners = winners;
        bracket.Revision++;
        var result = await _brackets.ReplaceOneAsync(b => b.Id == id && b.Revision == choice.Revision,
            bracket, cancellationToken: ct);
        return result.MatchedCount == 0 ? Stale() : Ok(Detail(bracket));
    }

    private string? MemberId => User.FindFirstValue("sub") == null ? null : MemberKey.For(User, settings);

    private string SheetId(string id, string? member)
    {
        if (member != null) return $"{id}:member:{member}";

        // Open installations have no account identity. Scope picks to this browser.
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

    [HttpGet("{id}/standings")]
    [Authorize(Policy = Access.Member)]
    public async Task<IActionResult> Standings(string id, CancellationToken ct)
    {
        var bracket = await GetBracket(id, null, ct);
        if (bracket == null || bracket.Teams.Length == 0) return NotFound();
        if (bracket.PickDeadline == null || bracket.PickDeadline > Now)
            return Conflict("Standings are available after the pick deadline.");
        var prefix = id + ":";
        var sheets = await _picks.Find(p => p.Id.StartsWith(prefix)).ToListAsync(ct);
        return Ok(BracketDraw.Score(bracket, sheets, SheetId(id, MemberId)));
    }

    private async Task<string> PlayerLabel(string? memberId, CancellationToken ct)
    {
        if (memberId != null)
        {
            var profile = await _profiles.Find(member => member.Id == memberId).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(profile?.DisplayName)) return profile.DisplayName;
        }
        // Never send subjects, email addresses or browser identifiers to fellow players.
        return "Player " + Guid.NewGuid().ToString("N")[..6];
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
        var member = MemberId;
        if (member != null)
        {
            // A subject alone cannot establish ownership. Pause the whole bracket's
            // member picks until the operator verifies the original issuer. Looking
            // up a specific subject would reveal whether it had participated.
            var legacy = id + ":user:";
            if (await _picks.Find(p => p.Id.StartsWith(legacy)).Project(p => p.Id).FirstOrDefaultAsync(ct) != null)
            {
                if (choice != null) return Conflict("Picks are paused until an administrator verifies earlier entries.");
                return Ok(new { migrationPending = true, revision = 0, matches = Array.Empty<BracketMatch>() });
            }
        }
        var key = SheetId(id, member);
        var sheet = await _picks.Find(p => p.Id == key).FirstOrDefaultAsync(ct)
            ?? new BracketPicks { Id = key, Winners = new string?[bracket.Size - 1] };
        if (choice != null)
        {
            if (bracket.PickDeadline <= Now) return Conflict("Picks are closed for this bracket.");
            if (sheet.Revision != choice.Revision) return Stale();
            if (!BracketDraw.TryChoose(bracket, sheet.Winners, choice, true, out var winners, out _))
                return BadRequest("Choose one of the two teams in your matchup.");

            if (bracket.PickDeadline.HasValue && sheet.DisplayName == null)
                sheet.DisplayName = await PlayerLabel(member, ct);
            if (bracket.PickDeadline <= Now) return Conflict("Picks are closed for this bracket.");
            sheet.Winners = winners;
            sheet.Revision++;
            try
            {
                var result = await _picks.ReplaceOneAsync(p => p.Id == key && p.Revision == choice.Revision,
                    sheet, new ReplaceOptions { IsUpsert = choice.Revision == 0 }, ct);
                if (result.MatchedCount == 0 && result.UpsertedId == null) return Stale();
                // A first pick can race deletion and upsert after the cleanup finished.
                if (result.UpsertedId != null && !await _brackets.Find(b => b.Id == id).AnyAsync(CancellationToken.None))
                {
                    await _picks.DeleteOneAsync(p => p.Id == key, CancellationToken.None);
                    return NotFound();
                }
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
