using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/platforms")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformsController(PlatformRegistry registry, PlatformUsage usage, IMemoryCache cache) : ControllerBase
{
    private const string Changed = "Platforms and stores changed. Reload to review the latest revision.";
    private string Actor => User.FindFirstValue("sub") ?? "local";

    [HttpGet]
    public async Task<IActionResult> Read(CancellationToken token)
    {
        var document = await registry.Read(token);
        // Only configured names and picker metadata are public. Import examples stay in the admin response.
        return Ok(new
        {
            document.Revision,
            entries = document.Entries.Select(entry => new
            {
                entry.Id, entry.Name, entry.Aliases, entry.Rules, entry.Platform, entry.Source, entry.Store, entry.System,
                entry.ShowOnProfile, entry.ProfileLabel, entry.Hint, entry.CardLabel, entry.SystemLabel, entry.StoreLabel,
                entry.Order, entry.Group, entry.AvailabilityGroup, entry.Icon, entry.Hidden, entry.Retired
            })
        });
    }

    [HttpGet("admin"), Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Admin(CancellationToken token)
    {
        var document = await registry.Read(token);
        var map = new PlatformMap(document.Entries, document.Revision);
        return Ok(new
        {
            document.Revision, map.Entries, canUndo = document.Previous != null,
            labels = await usage.Labels(map, token)
        });
    }

    public sealed record Change(long Revision, PlatformEntry[]? Entries, bool Undo = false);
    public sealed record Confirmation(string Token);
    private sealed record Pending(string Actor, long Revision, PlatformMap Map);

    [HttpPost("preview"), Authorize(Policy = Access.Admin), RequestSizeLimit(2 * 1024 * 1024)]
    public async Task<IActionResult> Preview(Change change, CancellationToken token)
    {
        var document = await registry.Read(token);
        if (change.Revision != document.Revision) return Conflict(Changed);
        try
        {
            var previous = new PlatformMap(document.Entries, document.Revision);
            var entries = change.Undo ? document.Previous : change.Entries;
            if (entries == null) return BadRequest("Choose a configuration to preview.");
            var proposed = new PlatformMap(change.Undo ? entries : KeepPreviousNames(previous, entries));
            var impact = await usage.Preview(previous, proposed, token);
            var id = Guid.NewGuid().ToString("N");
            cache.Set("platform-preview:" + id, new Pending(Actor, change.Revision, proposed), TimeSpan.FromMinutes(10));
            return Ok(new { token = id, impact.Games, impact.Compatibility, impact.Handles, impact.Examples });
        }
        catch (ArgumentException error) { return BadRequest(error.Message); }
    }

    // Existing records can still contain the former display name. Retain it as an ordinary editable alias.
    internal static PlatformEntry[] KeepPreviousNames(PlatformMap previous, PlatformEntry[] proposed) =>
        proposed.Select(entry =>
        {
            if (entry == null || entry.Aliases == null || entry.Rules == null || entry.Rules.Any(rule => rule == null))
                throw new ArgumentException("Check the entry and alias list.");
            if (previous.ById(entry.Id) is not { } prior) return entry;
            var aliases = entry.Aliases.ToList();
            if (!string.Equals(prior.Name, entry.Name, StringComparison.OrdinalIgnoreCase)) aliases.Add(prior.Name);
            var rules = entry.Rules.ToList();
            void PreserveLabel(string role, string? oldLabel, string? currentLabel)
            {
                if (oldLabel == null || !entry.HasRole(role) || !prior.HasRole(role)) return;
                var key = PlatformMap.Key(oldLabel);
                if (PlatformMap.Key(currentLabel) == key || PlatformMap.Key(entry.Name) == key ||
                    aliases.Any(alias => PlatformMap.Key(alias) == key) ||
                    rules.Any(rule => rule.Role == role && rule.PlatformId == null && PlatformMap.Key(rule.Alias) == key))
                    return;
                rules.Add(new PlatformRule(role, oldLabel));
            }
            PreserveLabel("store", prior.StoreLabel, entry.StoreLabel);
            PreserveLabel("system", prior.SystemLabel, entry.SystemLabel);
            return entry with { Aliases = aliases.DistinctBy(PlatformMap.Key).ToArray(), Rules = rules.ToArray() };
        }).ToArray();

    [HttpPut, Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Save(Confirmation confirmation, CancellationToken token)
    {
        var key = "platform-preview:" + confirmation.Token;
        if (!cache.TryGetValue<Pending>(key, out var pending) || pending?.Actor != Actor)
            return Conflict("Preview these changes again before saving.");
        var document = await registry.Read(token);
        if (pending.Revision != document.Revision) return Conflict(Changed);
        try
        {
            // A new game or handle may now reference an entry that was unused at preview time.
            if (document.Entries.Any(pending.Map.RemovesEntryOrStore))
                await usage.Preview(new PlatformMap(document.Entries), pending.Map, token);
            if (!await registry.Save(document, pending.Map, token)) return Conflict(Changed);
            cache.Remove(key);
            return Ok(new { revision = document.Revision + 1 });
        }
        catch (ArgumentException error) { return BadRequest(error.Message); }
    }
}
