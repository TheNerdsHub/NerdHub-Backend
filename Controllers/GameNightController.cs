using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/party")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class GameNightController(IMongoClient client, UserMappingService users, PartyPlanner planner) : ControllerBase
{
    private readonly IMongoCollection<GameNightList> _lists = client.GetDatabase("NH-Games").GetCollection<GameNightList>("gameNightLists");

    public sealed class PlanRequest
    {
        [MinLength(2), MaxLength(100)] public string[] Players { get; init; } = [];
        [Range(2, 100)] public int Size { get; init; }
        [Range(0, 2)] public int MaxBuyers { get; init; }
        [Required, RegularExpression("^(include|off|only)$")] public string Mods { get; init; } = "include";
        [StringLength(80)] public string? Store { get; init; }
        [MaxLength(8)] public string[] Systems { get; init; } = [];
        // Keep the original flag for older clients. Explicit status takes precedence.
        public bool IncludeUnverified { get; init; }
        [RegularExpression("^(both|confirmed|unverified)$")] public string? Status { get; init; }
        [MaxLength(5)] public string[] CheckPicks { get; init; } = [];
        public bool AllowUnknown { get; init; }
        public bool InPerson { get; init; }
    }

    // A draft selects one title. Its current match also identifies the edition
    // whose play mode was evaluated, even when several editions share a name.
    public sealed record Pick(string Id, string EditionId, string Name, string Reason, string[] Owners, string[] Buyers, string? Host,
        int BuyersNeeded, bool Free, bool Unknown, PlayMode Mode, GameOffer? Offer);

    private async Task<Pick[]?> Find(PlanRequest plan, CancellationToken token)
    {
        var ids = plan.Players.Distinct().ToArray();
        if (ids.Length < plan.Size || ids.Length != plan.Players.Length ||
            ids.Any(id => id is not { Length: 17 } || !id.All(char.IsAsciiDigit)) ||
            plan.Systems.Any(system => string.IsNullOrWhiteSpace(system) || system.Length > 80)) return null;
        var identities = await users.ReadIdentitiesAsync(token);
        var players = ids.Select(identities.MemberFor).OfType<SteamAccount>().DistinctBy(item => item.SteamId).ToArray();
        if (players.Length != ids.Length) return null;

        var labels = players.ToDictionary(item => item.SteamId,
            item => string.IsNullOrWhiteSpace(item.Nickname) ? item.Username : item.Nickname);
        var status = plan.Mods != "include" ? "confirmed" :
            plan.Status ?? (plan.IncludeUnverified ? "both" : "confirmed");
        var matches = await planner.Find(new PartyRequest(players.Select(item => item.SteamId).ToArray(), players.Length,
            plan.Size, plan.MaxBuyers, plan.Mods, plan.AllowUnknown, plan.Store?.Trim(), plan.InPerson, plan.Systems,
            status != "confirmed"), identities, token);
        // Filter the ranked matches before paging and when revalidating a shared list.
        if (status == "unverified") matches = matches.Where(match => match.Mode.Unverified).ToArray();
        string Label(string id) => labels.GetValueOrDefault(id) ?? "Player";
        return matches.Select(match => new Pick(match.Id.ToString(), match.EditionId.ToString(), match.Name ?? "Untitled game",
            Reason(match, plan.Size), match.OwnerSteamIds.Select(Label).ToArray(),
            match.MissingSteamIds.Select(Label).ToArray(), match.HostSteamId is null ? null : Label(match.HostSteamId),
            match.BuyersNeeded, match.FreeToClaim, match.CompatibilityUnknown, match.Mode, match.BestOffer)).ToArray();
    }

    private static string Reason(PartyCandidate match, int size)
    {
        if (match.Mode.Unverified)
            return "Shared ownership · Check multiplayer and group size" +
                (match.CompatibilityUnknown ? " · Cross-play unverified" : "");
        if (match.Mode.FreeVersion is { } version)
        {
            var access = version.WithAds ? "Free with ads" : "Free";
            var upgrade = version.AdFreePrice is { } price ? $" · Ad-free option {price}" : "";
            return $"{access} on {version.Store}{upgrade}";
        }
        var copies = match.FreeToClaim ? "Free to claim" : match.HostSteamId != null ? "One owner can host"
            : match.BuyersNeeded > 0 ? $"{match.BuyersNeeded} {(match.BuyersNeeded == 1 ? "purchase" : "purchases")} needed"
            : $"All {size} players have compatible copies";
        if (match.CompatibilityUnknown && !match.FreeToClaim && match.BuyersNeeded == 0)
            copies = "Everyone owns a copy";
        return match.CompatibilityUnknown ? $"{copies} · Cross-play unverified" : copies;
    }

    [HttpPost("plan"), Authorize(Policy = Access.Member)]
    public async Task<IActionResult> Plan(PlanRequest plan, CancellationToken token, [FromQuery] int page = 1)
    {
        var results = await Find(plan, token);
        if (results is null) return BadRequest("Choose distinct, linked players and a valid group size.");
        const int size = 24;
        var last = Math.Max(1, (results.Length + size - 1) / size);
        page = Math.Clamp(page, 1, last);
        // A private draft can contain picks from several pages. Check them all
        // against the same ranked result without writing the group shortlist.
        var checkedPicks = results.Where(item => plan.CheckPicks.Contains(item.Id));
        return Ok(new { items = results.Skip((page - 1) * size).Take(size), page, last, total = results.Length, checkedPicks });
    }

    public sealed record ShareRequest(PlanRequest Plan, [MinLength(1), MaxLength(5)] string[] Games);

    [HttpPost("shortlists"), Authorize(Policy = Access.Member)]
    public async Task<IActionResult> Share(ShareRequest request, CancellationToken token)
    {
        // Re-evaluate the shortlist at share time. No submitted titles, notes,
        // identities, app links or prices are accepted as publishable text.
        var current = await Find(request.Plan, token);
        if (current is null) return BadRequest("Choose a valid party.");
        var selected = current.Where(item => request.Games.Contains(item.Id)).ToArray();
        if (selected.Length != request.Games.Length) return Conflict("The library changed. Refresh your matches.");
        var entries = selected.Select(item =>
        {
            var note = item.Mode.Unverified ? item.Reason : item.Reason + " · " + item.Mode.Connection;
            if (item.Mode.Edition != null) note += " · " + item.Mode.Edition;
            if (item.Mode.Stores.Length > 0) note += " · " + string.Join(" / ", item.Mode.Stores);
            if (item.Mode.Mod is { } mod)
                note += $" · {mod.Name ?? "Mod"} {mod.Version} ({(mod.AllPlayers ? "everyone installs" : "host installs")})";
            // Both clients already open GameId as a detail link. Old snapshots
            // keep their title link and new snapshots open the verified edition.
            return new GameNightItem(item.EditionId, item.Name, note, item.Mode.Mod?.SetupUrl);
        }).ToArray();
        var list = new GameNightList("group", null, request.Plan.Size, entries);
        await _lists.ReplaceOneAsync(row => row.Id == list.Id, list, new ReplaceOptions { IsUpsert = true }, token);
        return Ok(new { list.Players, list.Items });
    }

    [HttpGet("shortlists"), Authorize(Policy = Access.MemberOrBot)]
    public async Task<IActionResult> Read(CancellationToken token)
    {
        var list = await _lists.Find(item => item.Id == "group").FirstOrDefaultAsync(token);
        return Ok(new { players = list?.Players ?? 0, items = list?.Items ?? [] });
    }
}
