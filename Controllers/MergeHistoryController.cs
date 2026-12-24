using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using NerdHub.Authentication;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Games")]
[Authorize(Policy = Access.Admin)]
public sealed class MergeHistoryController(GameMerges merges, CatalogChanges changes, UserMappingService users) : ControllerBase
{
    [HttpPost("merge-preview")]
    public async Task<IActionResult> Preview(GameMergeRequest[] pairs, CancellationToken token)
    {
        if (pairs.Length is < 1 or > 100) return BadRequest("Preview 1–100 merges at a time.");
        var state = await merges.Read(token);
        var revision = state.Revision;
        var ids = new HashSet<ObjectId>();
        foreach (var pair in pairs)
        {
            if (!ObjectId.TryParse(pair?.SourceId, out var source) || !ObjectId.TryParse(pair?.TargetId, out var target) ||
                source == target) return BadRequest("Choose two different games.");
            if (state.Root(source) != source || state.Root(target) != target)
                return Conflict("The selections changed. Refresh the catalog.");
            ids.UnionWith(state.Aliases(source).Append(source));
            ids.UnionWith(state.Aliases(target).Append(target));
            state.Join(source, target, "Preview", default);
        }
        var games = await merges.Summaries(ids, token);
        if (games.Count != ids.Count) return NotFound("An edition no longer exists.");
        var identities = await users.ReadIdentitiesAsync(token);
        return Ok(new
        {
            revision,
            titles = games.GroupBy(game => state.Root(game.Id)).Select(group => new
            {
                name = group.First(game => game.Id == group.Key).Name,
                owners = group.SelectMany(game => game.OwnedBy?.SteamId ?? []).Select(identities.PrimaryId).Distinct().Count() +
                    group.SelectMany(game => game.ManualOwners ?? []).DistinctBy(owner => owner.Name, StringComparer.OrdinalIgnoreCase).Count(),
                minutes = group.Sum(game => (long)game.TotalPlaytimeMinutes),
                editions = group.Select(game => new
                {
                    game.Id, game.Name, game.Appid, game.PlatformName, game.LibrarySource,
                    stores = GameOwnershipMerge.Platforms([game]).Values.SelectMany(items => items).Distinct(),
                    game.TotalPlaytimeMinutes
                })
            })
        });
    }

    [HttpGet("merge-history")]
    public async Task<IActionResult> History(CancellationToken token)
    {
        var state = await merges.ReadHistory(token);
        var names = state.History.Count == 0 ? new Dictionary<ObjectId, string?>() :
            (await merges.Summaries(state.History.SelectMany(item => new[] { item.Source, item.Target }), token))
                .ToDictionary(item => item.Id, item => item.Name);
        return Ok(new
        {
            state.Revision,
            items = state.History.AsEnumerable().Reverse().Select(item => new
            {
                item.Revision, item.Actor, item.At, item.UndoneAt, item.UndoneBy, canUndo = state.CanUndo(item),
                source = names.GetValueOrDefault(item.Source) ?? item.Source.ToString(),
                target = names.GetValueOrDefault(item.Target) ?? item.Target.ToString(),
                editions = 1 + item.PreviousAliases.Length
            })
        });
    }

    [HttpPost("undo-merge")]
    public async Task<IActionResult> Undo(UndoMergeRequest request, CancellationToken token)
    {
        if (request.Revision < 1 || request.ExpectedRevision < 1) return BadRequest("Choose a merge to undo.");
        if (!await merges.Undo(request.Revision, request.ExpectedRevision, User.Identity?.Name ?? "Admin", token))
            return Conflict("Refresh merge history and undo any later change to this group first.");
        changes.Publish();
        return NoContent();
    }
}

public sealed record UndoMergeRequest(long Revision, long ExpectedRevision);
