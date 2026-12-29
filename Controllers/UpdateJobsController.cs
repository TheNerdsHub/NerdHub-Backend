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
public sealed class UpdateJobsController(UpdateJobs jobs, IgdbClient igdb) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Start(UpdateRequest request, [FromServices] SteamSocialService social, CancellationToken token)
    {
        UpdateRequest normalized;
        try { normalized = UpdateJobRequest.Normalize(request); }
        catch (ArgumentException exception) { return BadRequest(exception.Message); }
        if (UpdateJobRequest.ConfigurationError(normalized, social, igdb) is { } error)
            return Problem(error, statusCode: StatusCodes.Status503ServiceUnavailable);

        var job = UpdateJobRequest.CreateJob(normalized, Guid.NewGuid().ToString());
        var operationId = await jobs.EnqueueAsync(job, token);
        return AcceptedAtAction(nameof(Status), new { operationId }, new { operationId });
    }

    [HttpGet]
    public async Task<IActionResult> History(CancellationToken token, [FromQuery] int limit = 30)
    {
        Response.Headers.CacheControl = "no-store";
        var jobsList = await jobs.RecentAsync(limit, token);
        return Ok(jobsList.Select(job => new
        {
            operationId = job.Id, kind = job.Kind.ToString(), job.QueuedAt, job.StartedAt, job.CompletedAt,
            job.Attempt, job.RetryOf, job.CancelRequestedAt, job.Progress
        }));
    }

    [HttpPost("{operationId}/cancel")]
    public async Task<IActionResult> Cancel(string operationId, CancellationToken token)
    {
        var job = await jobs.GetAsync(operationId, token);
        if (job is null) return NotFound();
        if (job.ExpiresAt != null || !await jobs.CancelAsync(job, token))
            return Conflict("This run has already finished.");
        return Accepted(new { operationId });
    }

    [HttpPost("{operationId}/retry")]
    public async Task<IActionResult> Retry(string operationId, CancellationToken token)
    {
        var job = await jobs.GetAsync(operationId, token);
        if (job is null) return NotFound();
        var plan = UpdateRecovery.Plan(job);
        if (plan.Count == 0) return Conflict("Only failed, partial or cancelled runs can be retried.");
        if (job.Kind == UpdateJobKind.Availability && !igdb.Enabled)
            return Problem(UpdateJobRequest.IgdbRequired, statusCode: StatusCodes.Status503ServiceUnavailable);
        var ids = new List<string>();
        foreach (var item in plan) ids.Add(await jobs.EnqueueAsync(item, token));
        return Accepted(new { operationIds = ids });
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

        // Older library results only recorded retryable IDs. They cannot prove eligibility.
        var failed = JsonSerializer.Deserialize<StoreReview>(job.ResultJson, JsonDefaults.CreateResponseOptions())
            ?.StoreLookupFailures;
        var selected = appIds.Distinct().ToArray();
        if (failed is null || selected.Length == 0 || selected.Any(id => id <= 0 || !failed.Contains(id)))
            return BadRequest("Select only App IDs eligible for review in this update.");

        var added = await steam.BlacklistAppsAsync(selected, token);
        return Ok(new { added, alreadyListed = selected.Length - added });
    }

    private sealed record StoreReview(HashSet<int>? StoreLookupFailures = null);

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
            job.Progress.RetryAfterSeconds, job.Progress.Processed, job.Progress.Total, job.Progress.Provider,
            job.CancelRequestedAt, job.Attempt,
            result = job.ResultJson is { } json ? JsonSerializer.Deserialize<JsonElement?>(json) : null
        });
    }
}
