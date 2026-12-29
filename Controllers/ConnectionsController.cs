using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Authorize, Route("api/profile/connections")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ConnectionsController(AccountConnections accounts, UserMappingService users, IConfiguration settings,
    PriceAlerts alerts, ProfileAssignments assignments)
    : ControllerBase
{
    private const string Stale = "These links changed. Refresh before trying again.";
    private const string SessionChanged = "Your sign-in changed. Sign in again and reopen this page.";
    private string ActorId => MemberKey.For(User, settings);
    private string Login => User.Identity?.Name ?? "Unnamed member";
    private async Task<bool> CurrentSession(string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && (await HttpContext.AuthenticateAsync()).Properties?.GetString("sessionId") == sessionId;

    [HttpPost, RequestSizeLimit(4096)]
    public async Task<IActionResult> Change(ConnectionEdit change, CancellationToken token)
    {
        if (!await CurrentSession(change.SessionId)) return Conflict(SessionChanged);
        if (!AccountConnections.ValidId(change.Provider, change.AccountId))
            return BadRequest("Enter a 17-digit Steam ID or a numeric Discord user ID.");
        var id = ActorId;
        var record = await accounts.Find(id, token) ?? new MemberConnections(id, Login, 0, [], []);
        if (record.Revision != change.Revision) return Conflict(Stale);
        var link = record.Links.SingleOrDefault(item => item.Provider == change.Provider);
        var now = accounts.Now;
        switch (change.Action)
        {
            case "request":
                if (link != null) return Conflict("Cancel or disconnect the existing link first.");
                var rows = await users.GetAllUserMappingsAsync(token);
                var mapping = AccountConnections.Resolve(rows, change.Provider, change.AccountId);
                var warning = AccountConnections.Hints.From(User).Mismatch(change.Provider, change.AccountId, mapping);
                link = new(change.Provider, change.AccountId, now, warning);
                break;
            case "cancel":
            case "disconnect":
                if (link?.AccountId != change.AccountId || (link.VerifiedAt != null) != (change.Action == "disconnect"))
                    return Conflict(Stale);
                if (change.Action == "disconnect" && !change.Confirmed)
                    return BadRequest("Confirm that you want to remove this profile link.");
                break;
            default: return BadRequest("Unknown account action.");
        }
        var next = AccountConnections.Changed(record, id, Login, now, change.Action, link);
        if (!await accounts.Save(next, token)) return Conflict(Stale);
        if (change.Action == "disconnect") await alerts.Detach(next.Id, link, token);
        return NoContent();
    }

    [HttpGet("review"), Authorize(Policy = Access.Admin)]
    public Task<ConnectionQueueItem[]> Reviews(CancellationToken token) => accounts.ReviewQueue(token);

    [HttpGet("directory"), Authorize(Policy = Access.Admin)]
    public async Task<AssignmentDirectory> Directory(CancellationToken token) =>
        (await assignments.Read(User, token)).Describe();

    [HttpPost("assign"), Authorize(Policy = Access.Admin), RequestSizeLimit(256 * 1024)]
    public async Task<ActionResult<AssignmentResult>> Assign(AssignmentRequest request, CancellationToken token)
    {
        if (!await CurrentSession(request.SessionId)) return Conflict(SessionChanged);
        if (!request.Confirmed || request.Source is not ("signins" or "authentik") ||
            request.Assignments is not { Length: > 0 and <= 100 })
            return BadRequest("Review and confirm up to 100 profile assignments.");
        var members = new HashSet<string>();
        var accountsInBatch = new HashSet<string>();
        foreach (var edit in request.Assignments)
        {
            if (edit == null || edit.Revision is < 0 or long.MaxValue ||
                edit.Providers is not { Length: 1 or 2 } || edit.Providers.Any(name => name is not ("steam" or "discord")) ||
                edit.Providers.Distinct().Count() != edit.Providers.Length ||
                edit.Group is not { Length: > 0 } || edit.Group.Any(string.IsNullOrWhiteSpace))
                return BadRequest("Select a mapped account and at least one available provider.");
            if (!members.Add(edit.MemberId) || edit.Group.Any(key => !accountsInBatch.Add(key)))
                return BadRequest("Select each profile and each account group only once.");
        }
        try { return await assignments.Assign(User, request, token); }
        catch (ProfileAssignments.Conflict error) { return Conflict(error.Message); }
    }

    [HttpPost("review"), Authorize(Policy = Access.Admin), RequestSizeLimit(32 * 1024)]
    public async Task<IActionResult> Review(ConnectionReview review, CancellationToken token)
    {
        if (!await CurrentSession(review.SessionId)) return Conflict(SessionChanged);
        if (!review.Confirmed) return BadRequest("Confirm your decision.");
        var record = await accounts.Find(review.MemberId, token);
        if (record == null || record.Revision != review.Revision) return Conflict(Stale);
        var link = record.Links.SingleOrDefault(item => item.Provider == review.Provider && item.AccountId == review.AccountId);
        if (link == null) return Conflict(Stale);
        var actor = ActorId;
        switch (review.Action)
        {
            case "approve":
                if (link.VerifiedAt != null) return Conflict(Stale);
                var groups = new AccountConnections.MappingIndex(await users.GetAllUserMappingsAsync(token));
                var mapping = groups.Find(link);
                if (AccountConnections.Blocked(link, record, mapping, groups) is { } problem)
                    return Conflict(problem);
                if (mapping == null || review.Group == null || !mapping.Keys.SequenceEqual(review.Group))
                    return Conflict("The mapped accounts changed. Refresh and review them again.");
                link = link with { VerifiedAt = accounts.Now, Group = mapping.Keys };
                break;
            case "reject":
            case "revoke":
                if ((link.VerifiedAt != null) != (review.Action == "revoke")) return Conflict(Stale);
                break;
            default: return BadRequest("Unknown review action.");
        }
        var next = AccountConnections.Changed(record, actor, Login, accounts.Now, review.Action, link);
        if (!await accounts.Save(next, token))
            return Conflict("This review changed or another member owns a linked account. Refresh and investigate before revoking.");
        if (review.Action == "revoke") await alerts.Detach(next.Id, link, token);
        return NoContent();
    }
}
