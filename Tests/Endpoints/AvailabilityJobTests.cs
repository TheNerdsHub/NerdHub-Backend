using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class AvailabilityJobTests
{
    private const string Edition = "65ea9c16f8aeb86f19211b95";

    [Fact]
    public async Task OnlyIdenticalAvailabilityScopesShareAnActiveJobKey()
    {
        using var igdb = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        async Task<UpdateJob> Queue(bool missingOnly = false, string? gameId = null)
        {
            using var response = await admin.PostAsJsonAsync("/api/update-jobs", new { kind = "availability", gameId, missingOnly });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var job = Assert.IsType<UpdateJob>(host.Jobs.Invocations.Last(call => call.Method.Name == "InsertOneAsync").Arguments[0]);
            Assert.Equal(UpdateJobKind.Availability, job.Kind);
            Assert.NotNull(job.ActiveKey);
            Assert.EndsWith($"/api/update-jobs/{job.Id}", response.Headers.Location?.ToString());
            return job;
        }
        var all = await Queue();
        var missing = await Queue(true);
        var edition = await Queue(gameId: Edition.ToUpperInvariant());
        Assert.Null(all.GameIds);
        Assert.False(all.MissingOnly);
        Assert.True(missing.MissingOnly);
        Assert.Null(missing.GameIds);
        Assert.Equal(Edition, Assert.Single(edition.GameIds!));
        Assert.NotEqual(all.ActiveKey, missing.ActiveKey);
        Assert.NotEqual(edition.ActiveKey, missing.ActiveKey);
        Assert.NotEqual(edition.ActiveKey, all.ActiveKey);
        Assert.Equal(edition.ActiveKey, (await Queue(gameId: Edition)).ActiveKey);
        Assert.Empty(host.SteamRequests);
    }

    [Theory]
    [InlineData("""{"kind":"availability","gameId":""}""")]
    [InlineData("""{"kind":"availability","gameId":"1234"}""")]
    [InlineData("""{"kind":"availability","gameId":"65ea9c16f8aeb86f19211b95","missingOnly":true}""")]
    [InlineData("""{"kind":"availability","appIds":[1234]}""")]
    [InlineData("""{"kind":"availability","steamIds":["76561198000000001"]}""")]
    [InlineData("""{"kind":"prices","missingOnly":true}""")]
    public async Task InvalidScopesNeverFallBackToACatalogWideRefresh(string body)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/update-jobs", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Jobs.Invocations);
    }

    [Fact]
    public async Task UnconfiguredIgdbBlocksImmediateScheduledAndRetriedAvailabilityJobs()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var prior = new UpdateJob { Kind = UpdateJobKind.Availability, Progress = new() { Progress = 100, Phase = "Failed" } };
        EndpointHost.Find(host.Jobs, prior);
        using var start = await admin.PostAsJsonAsync("/api/update-jobs", new { kind = "availability" });
        using var schedule = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("prices", "availability"));
        using var retry = await admin.PostAsync($"/api/update-jobs/{prior.Id}/retry", null);
        foreach (var response in new[] { start, schedule, retry })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("IGDB", await response.Content.ReadAsStringAsync());
        }
        Assert.DoesNotContain(host.Jobs.Invocations, call => call.Method.Name == "InsertOneAsync");
        Assert.Empty(host.Schedules.Invocations);
    }

    [Fact]
    public async Task ScheduledAvailabilityJobsRetainTheMissingStorefrontScope()
    {
        using var igdb = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("\"prices\"", "\"availability\",\"missingOnly\":true"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("task").GetProperty("missingOnly").GetBoolean());
        var task = Assert.IsType<ScheduledTask>(Assert.Single(host.Schedules.Invocations).Arguments[0]);
        var job = UpdateJobRequest.CreateJob(task.Task, "scheduled");
        Assert.Equal(UpdateJobKind.Availability, job.Kind);
        Assert.True(job.MissingOnly);
        Assert.Null(job.GameIds);
        Assert.Empty(host.Jobs.Invocations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerReportsRemovedCredentialsOrAnUnavailableTargetAndReleasesTheJob(bool configured)
    {
        using var igdb = configured ? new Mock<HttpMessageHandler>().Object : null;
        using var host = new EndpointHost(igdb: igdb);
        var jobs = host.Services.GetRequiredService<UpdateJobs>();
        var queued = new UpdateJob
        {
            Kind = UpdateJobKind.Availability, GameIds = [Edition],
            AttemptId = "attempt", LeaseUntil = DateTime.UtcNow + UpdateLease.Duration
        };
        host.Jobs.SetupSequence(collection => collection.FindOneAndUpdateAsync(
                It.IsAny<FilterDefinition<UpdateJob>>(), It.IsAny<UpdateDefinition<UpdateJob>>(),
                It.IsAny<FindOneAndUpdateOptions<UpdateJob, UpdateJob>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(queued).ReturnsAsync((UpdateJob)null!);
        var finished = new TaskCompletionSource<UpdateDefinition<UpdateJob>>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Jobs.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<UpdateJob>>(),
            It.IsAny<UpdateDefinition<UpdateJob>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .Callback((FilterDefinition<UpdateJob> _, UpdateDefinition<UpdateJob> update, UpdateOptions _, CancellationToken _) =>
            {
                if (update.Render(EndpointHost.RenderArgs(host.Jobs))["$set"].AsBsonDocument.Contains("resultJson"))
                    finished.TrySetResult(update);
            }).ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        await jobs.StartAsync(default);
        try
        {
            var saved = (await finished.Task.WaitAsync(TimeSpan.FromSeconds(10))).Render(EndpointHost.RenderArgs(host.Jobs));
            Assert.True(saved["$unset"].AsBsonDocument.Contains("activeKey"));
            Assert.Equal(configured ? "Completed" : "Failed", saved["$set"]["progress"]["phase"].AsString);
            using var result = JsonDocument.Parse(saved["$set"]["resultJson"].AsString);
            if (configured) Assert.Equal(1, result.RootElement.GetProperty("unmatched").GetInt32());
            else Assert.Contains("IGDB", result.RootElement.GetProperty("error").GetString());
            Assert.Empty(host.SteamRequests);
        }
        finally { await jobs.StopAsync(default); }
    }

    [Theory]
    [InlineData("Cancelled", null)]
    [InlineData("Failed", """{"error":"provider unavailable"}""")]
    [InlineData("Partial", """{"failedGameIds":["65ea9c16f8aeb86f19211b95"]}""")]
    public void RetryKeepsTheMissingStorefrontFilterAndNarrowsToRecordedFailures(string phase, string? json)
    {
        var prior = new UpdateJob
        {
            Kind = UpdateJobKind.Availability, MissingOnly = true, ResultJson = json,
            Progress = new() { Progress = 100, Phase = phase }
        };
        var retry = Assert.Single(UpdateRecovery.Plan(prior));
        Assert.Equal(prior.Id, retry.RetryOf);
        Assert.True(retry.MissingOnly);
        if (phase == "Partial") Assert.Equal(Edition, Assert.Single(retry.GameIds!));
        else Assert.Null(retry.GameIds);
    }

    [Theory]
    [InlineData(0, "Completed")]
    [InlineData(1, "Partial")]
    [InlineData(3, "Failed")]
    public void AvailabilityStatusSeparatesReviewItemsFromProviderFailures(int failed, string phase)
    {
        var result = new AvailabilityResult(3, 0, 0, failed == 3 ? 0 : 1, failed == 3 ? 0 : 1, failed, [], []);
        var status = UpdateJobs.Completion(result);
        Assert.Equal(100, status.Progress);
        Assert.Equal(phase, status.Phase);
        Assert.Contains($"{failed} failed", status.Message);
        Assert.Contains($"{result.Unmatched} unmatched", status.Message);
        Assert.Contains($"{result.Ambiguous} ambiguous", status.Message);
    }
}
