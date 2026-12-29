using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class SteamIgdbJobTests
{
    private const string Edition = "65ea9c16f8aeb86f19211b95";
    private const string Other = "65ea9c16f8aeb86f19211b96";

    [Fact]
    public async Task OnlyAdminsCanStartAReverseLookupAndOnlyIdenticalScopesShareAJob()
    {
        using var igdb = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: igdb);
        foreach (var actor in new[] { Actor.Anonymous, Actor.Member, Actor.Bot })
        {
            using var client = await host.ClientAsync(actor);
            using var denied = await client.PostAsJsonAsync("/api/update-jobs", new { kind = "steam-igdb" });
            Assert.Equal(actor == Actor.Member ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        Assert.Empty(host.Jobs.Invocations);
        using var admin = await host.ClientAsync(Actor.Admin);
        async Task<UpdateJob> Queue(string? gameId = null)
        {
            using var response = await admin.PostAsJsonAsync("/api/update-jobs", new { kind = "steam-igdb", gameId });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var job = Assert.IsType<UpdateJob>(host.Jobs.Invocations.Last(call => call.Method.Name == "InsertOneAsync").Arguments[0]);
            Assert.Equal(UpdateJobKind.SteamIgdb, job.Kind);
            Assert.NotNull(job.ActiveKey);
            Assert.EndsWith($"/api/update-jobs/{job.Id}", response.Headers.Location?.ToString());
            return job;
        }

        var all = await Queue();
        var one = await Queue(Edition.ToUpperInvariant());
        Assert.Null(all.GameIds);
        Assert.Null(all.AppIds);
        Assert.Equal(Edition, Assert.Single(one.GameIds!));
        Assert.NotEqual(all.ActiveKey, one.ActiveKey);
        Assert.Equal(one.ActiveKey, (await Queue(Edition)).ActiveKey);
        Assert.NotEqual(one.ActiveKey, (await Queue(Other)).ActiveKey);

        var jobs = host.Services.GetRequiredService<UpdateJobs>();
        async Task<string?> Auto(params int[] ids)
        {
            var job = new UpdateJob { Kind = UpdateJobKind.SteamIgdb, AppIds = [.. ids] };
            await jobs.EnqueueAsync(job, default);
            return job.ActiveKey;
        }
        Assert.NotEqual(all.ActiveKey, await Auto(42));
        Assert.Equal(await Auto(42, 43), await Auto(43, 42, 43));
        Assert.NotEqual(await Auto(43), await Auto(42, 43));
        await Assert.ThrowsAsync<ArgumentException>(() => Auto());
        Assert.Empty(host.SteamRequests);
    }

    [Theory]
    [InlineData("""{"kind":"steam-igdb","gameId":""}""")]
    [InlineData("""{"kind":"steam-igdb","gameId":"42"}""")]
    [InlineData("""{"kind":"steam-igdb","gameIds":["65ea9c16f8aeb86f19211b95"]}""")]
    [InlineData("""{"kind":"metadata","appId":42}""")]
    [InlineData("""{"kind":"steam-igdb","SteamID":"76561198000000001"}""")]
    [InlineData("""{"kind":"availability","editionId":"65ea9c16f8aeb86f19211b95"}""")]
    [InlineData("""{"kind":"steam-igdb","missingOnly":true}""")]
    [InlineData("""{"kind":"steam-igdb","overrideExisting":true}""")]
    [InlineData("""{"kind":"steam-igdb","appIds":[42]}""")]
    [InlineData("""{"kind":"steam-igdb","steamIds":["76561198000000001"]}""")]
    [InlineData("""{"kind":"steam-match-review","gameId":"65ea9c16f8aeb86f19211b95"}""")]
    public async Task InvalidTargetsNeverBecomeALibraryBackfill(string body)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/update-jobs", body);
        using var schedule = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("""{"kind":"prices"}""", body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, schedule.StatusCode);
        Assert.Empty(host.Jobs.Invocations);
        Assert.Empty(host.Schedules.Invocations);
    }

    [Fact]
    public async Task StartScheduleAndRetryRequireIgdbCredentials()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var prior = new UpdateJob { Kind = UpdateJobKind.SteamIgdb, Progress = new() { Progress = 100, Phase = "Failed" } };
        EndpointHost.Find(host.Jobs, prior);
        using var start = await admin.PostAsJsonAsync("/api/update-jobs", new { kind = "steam-igdb" });
        using var schedule = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("prices", "steam-igdb"));
        using var retry = await admin.PostAsync($"/api/update-jobs/{prior.Id}/retry", null);
        foreach (var response in new[] { start, schedule, retry })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("Configure IGDB before matching Steam games", await response.Content.ReadAsStringAsync());
        }
        Assert.DoesNotContain(host.Jobs.Invocations, call => call.Method.Name == "InsertOneAsync");
        Assert.Empty(host.Schedules.Invocations);
    }

    [Fact]
    public async Task SchedulingMatchesDoesNotWidenAnEditionTarget()
    {
        using var igdb = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("\"prices\"", $"\"steam-igdb\",\"gameId\":\"{Edition}\",\"trace\":\"temporary\""));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("task");
        Assert.Equal("steam-igdb", saved.GetProperty("kind").GetString());
        Assert.Equal(Edition, saved.GetProperty("gameId").GetString());
        Assert.False(saved.TryGetProperty("trace", out _));
        var task = Assert.IsType<ScheduledTask>(Assert.Single(host.Schedules.Invocations).Arguments[0]);
        Assert.Null(task.Task.Extensions);
        var job = UpdateJobRequest.CreateJob(task.Task, "scheduled");
        Assert.Equal(UpdateJobKind.SteamIgdb, job.Kind);
        Assert.Equal(Edition, Assert.Single(job.GameIds!));
        Assert.Null(job.AppIds);
        Assert.Empty(host.Jobs.Invocations);
    }

    [Fact]
    public async Task RetryConvertsImportAppIdsToOnlyTheFailedEditions()
    {
        using var igdb = new Mock<HttpMessageHandler>().Object;
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        var prior = new UpdateJob
        {
            Kind = UpdateJobKind.SteamIgdb, AppIds = [42, 43, 44, 45],
            ResultJson = JsonSerializer.Serialize(new { failedGameIds = new[] { Other, Edition, Other } }),
            Progress = new() { Progress = 100, Phase = "Partial" }
        };
        EndpointHost.Find(host.Jobs, prior);
        using var response = await admin.PostAsync($"/api/update-jobs/{prior.Id}/retry", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var insert = Assert.Single(host.Jobs.Invocations, call => call.Method.Name == "InsertOneAsync");
        var retry = Assert.IsType<UpdateJob>(insert.Arguments[0]);
        Assert.Equal(prior.Kind, retry.Kind);
        Assert.Equal(prior.Id, retry.RetryOf);
        Assert.Equal([Edition, Other], retry.GameIds!);
        Assert.Null(retry.AppIds);
        prior.Progress = new() { Progress = 100, Phase = "Cancelled" };
        var cancelled = Assert.Single(UpdateRecovery.Plan(prior));
        Assert.Equal(prior.AppIds, cancelled.AppIds);
        Assert.Null(cancelled.GameIds);
    }

    [Theory]
    [InlineData(0, "Completed")]
    [InlineData(1, "Partial")]
    [InlineData(5, "Failed")]
    public void UnresolvedOrAmbiguousSteamGamesAreNotWorkerFailures(int failed, string phase)
    {
        var result = failed == 5
            ? new SteamIgdbResult(5, 0, 0, 0, 0, 5, [], [])
            : new SteamIgdbResult(5, 2 - failed, 1, 1, 1, failed, [], []);
        var status = UpdateJobs.Completion(result);
        Assert.Equal(100, status.Progress);
        Assert.Equal(phase, status.Phase);
        Assert.Contains($"{result.Linked} linked", status.Message);
        Assert.Contains($"{failed} failed", status.Message);
        Assert.Contains($"{result.Unmatched} unmatched", status.Message);
        Assert.Contains($"{result.Ambiguous} ambiguous", status.Message);
        Assert.Contains($"{result.Duplicates} duplicate", status.Message);
    }
}
