using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.Admin)]
[Route("api/scheduled-tasks")]
public sealed class ScheduledTasksController(ScheduledTasks tasks, UpdateJobs jobs, TimeProvider time, IgdbClient igdb) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        var saved = await tasks.ListAsync(token);
        var activeIds = saved.Where(task => task.LastProgress?.Progress < 100)
            .Select(task => task.LastOperationId!).Distinct().ToArray();
        var active = activeIds.Length > 0 ? await jobs.GetManyAsync(activeIds, token) : [];
        return Ok(saved.Select(task => Present(task,
            task.LastOperationId is { } id ? active.GetValueOrDefault(id)?.Progress : null)));
    }

    [HttpPost]
    public async Task<IActionResult> Create(ScheduledTaskRequest request, [FromServices] SteamSocialService social,
        CancellationToken token)
    {
        var (task, error) = Validate(request, social);
        if (task is null) return error!;
        await tasks.CreateAsync(task, token);
        return StatusCode(StatusCodes.Status201Created, Present(task));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Edit(string id, ScheduledTaskRequest request,
        [FromServices] SteamSocialService social, CancellationToken token)
    {
        var (task, error) = Validate(request, social);
        if (task is null) return error!;
        var updated = await tasks.EditAsync(id, task, token);
        if (updated is not null) return Ok(Present(updated));
        if (await tasks.GetAsync(id, token) is null) return NotFound();
        return Conflict("This task is being queued. Try editing it again after dispatch.");
    }

    [HttpPost("{id}/enabled")]
    public async Task<IActionResult> SetEnabled(string id, ScheduledTaskEnabledRequest request, CancellationToken token)
    {
        var task = await tasks.SetEnabledAsync(id, request.Enabled, token);
        return task is null ? NotFound() : Ok(Present(task));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken token) =>
        await tasks.DeleteAsync(id, token) ? NoContent() : NotFound();

    private (ScheduledTask?, IActionResult?) Validate(ScheduledTaskRequest request, SteamSocialService social)
    {
        var timing = ScheduleTiming.Parse(request.Frequency, request.IntervalHours, request.TimeZoneId,
            request.LocalRunAt, time.GetUtcNow().UtcDateTime);
        if (timing.Error is not null) return (null, BadRequest(timing.Error));
        UpdateRequest normalized;
        try { normalized = UpdateJobRequest.Normalize(request.Task); }
        catch (ArgumentException exception) { return (null, BadRequest(exception.Message)); }
        if (UpdateJobRequest.ConfigurationError(normalized, social, igdb) is { } error)
            return (null, Problem(error, statusCode: StatusCodes.Status503ServiceUnavailable));
        return (new ScheduledTask
        {
            Task = normalized,
            Frequency = request.Frequency,
            IntervalHours = request.Frequency == "hours" ? request.IntervalHours : null,
            TimeZoneId = request.TimeZoneId,
            LocalRunAt = request.LocalRunAt,
            NextRunAt = timing.RunAt
        }, null);
    }

    private static object Present(ScheduledTask task, ProgressInfo? liveProgress = null) => new
    {
        task.Id,
        task.Task,
        task.Frequency,
        task.IntervalHours,
        task.TimeZoneId,
        task.Enabled,
        task.NextRunAt,
        task.LastOperationId,
        task.LastQueuedAt,
        LastProgress = liveProgress ?? task.LastProgress
    };
}

public sealed record ScheduledTaskRequest(
    UpdateRequest Task, string Frequency, int? IntervalHours, string TimeZoneId, string LocalRunAt);

public sealed record ScheduledTaskEnabledRequest([property: JsonRequired] bool Enabled);
