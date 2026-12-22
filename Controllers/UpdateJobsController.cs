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
    public async Task<IActionResult> Start(UpdateRequest request, [FromServices] SteamSocialService social, CancellationToken token)
    {
        UpdateRequest normalized;
        try { normalized = UpdateJobRequest.Normalize(request); }
        catch (ArgumentException exception) { return BadRequest(exception.Message); }
        if (normalized.Kind == "wishlists" && !social.IsConfigured)
            return Problem("Configure the Steam Web API key before syncing wishlists.", statusCode: 503);

        var job = UpdateJobRequest.CreateJob(normalized, Guid.NewGuid().ToString());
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
            job.Kind is not (UpdateJobKind.Libraries or UpdateJobKind.Prices or UpdateJobKind.PendingMetadata))
            return Conflict("Choose a finished library sync, price update, or pending Steam metadata refresh.");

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
