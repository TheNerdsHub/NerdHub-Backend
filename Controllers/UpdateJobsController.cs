using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.Admin)]
[Route("api/update-jobs")]
public sealed class UpdateJobsController(UpdateJobs jobs) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Start(UpdateRequest request, CancellationToken token)
    {
        var apps = request.AppIds.Distinct().Order().ToList();
        if (apps.Any(id => id <= 0)) return BadRequest("App IDs must be positive.");
        UpdateJob job;
        switch (request.Kind)
        {
            case "libraries":
                string[] steamIds;
                try { steamIds = SteamService.ParseSteamIds(string.Join(",", request.SteamIds)); }
                catch (ArgumentException exception) { return BadRequest(exception.Message); }
                job = new UpdateJob
                {
                    Kind = UpdateJobKind.Libraries,
                    SteamIds = string.Join(",", steamIds.Order(StringComparer.Ordinal)),
                    OverrideExisting = request.OverrideExisting,
                    AppIds = apps.Count > 0 ? apps : null
                };
                break;
            case "prices":
                if (request.BatchSize is < 1 or > 500) return BadRequest("Batch size must be between 1 and 500.");
                job = new UpdateJob { Kind = UpdateJobKind.Prices, BatchSize = request.BatchSize };
                break;
            case "metadata":
                if (apps.Count > 1) return BadRequest("Supply one App ID or omit it to refresh the catalog.");
                job = new UpdateJob { Kind = UpdateJobKind.Metadata, AppIds = apps.Count > 0 ? apps : null };
                break;
            default:
                return BadRequest("Choose a libraries, prices, or metadata update.");
        }

        var operationId = await jobs.EnqueueAsync(job, token);
        return AcceptedAtAction(nameof(Status), new { operationId }, new { operationId });
    }

    [HttpPost("{operationId}/blacklist")]
    public async Task<IActionResult> Blacklist(string operationId, [FromBody] int[] appIds,
        [FromServices] SteamService steam, CancellationToken token)
    {
        var job = await jobs.GetAsync(operationId, token);
        if (job is null || job.ExpiresAt <= DateTime.UtcNow)
            return NotFound("This update has expired. Run another update.");
        if (job.Progress.Progress != 100 || job.ResultJson is null ||
            job.Kind is not (UpdateJobKind.Libraries or UpdateJobKind.Prices))
            return Conflict("Choose a finished library sync or price update.");

        var options = JsonDefaults.CreateResponseOptions();
        var eligible = job.Kind == UpdateJobKind.Libraries
            ? JsonSerializer.Deserialize<UpdateOwnedGamesResult>(job.ResultJson, options)?.FailedToFetchGameDetails
            : JsonSerializer.Deserialize<UpdateGamePricesResult>(job.ResultJson, options)?.StoreLookupFailures;
        var failed = eligible?.ToHashSet() ?? [];
        var selected = appIds.Distinct().ToArray();
        if (selected.Length == 0 || selected.Any(id => id <= 0 || !failed.Contains(id)))
            return BadRequest("Select only App IDs eligible for review in this update.");

        var added = await steam.BlacklistAppsAsync(selected, token);
        return Ok(new { added, alreadyListed = selected.Length - added });
    }

    [HttpGet("{operationId}")]
    public async Task<IActionResult> Status(string operationId, CancellationToken token)
    {
        var job = await jobs.GetAsync(operationId, token);
        if (job is null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            job.Progress.Progress,
            job.Progress.Phase,
            job.Progress.Message,
            job.Progress.RetryAfterSeconds,
            result = job.ResultJson is { } json ? JsonSerializer.Deserialize<JsonElement?>(json) : null
        });
    }
}

public sealed class UpdateRequest
{
    public string Kind { get; set; } = "";
    public string[] SteamIds { get; set; } = [];
    public int[] AppIds { get; set; } = [];
    public bool OverrideExisting { get; set; }
    public int BatchSize { get; set; } = 400;
}
