using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class ScheduledTaskTests
{
    [Fact]
    public async Task CreateStoresLocalPriceScheduleWithoutStartingAJob()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody);

        Assert.Equal(201, (int)response.StatusCode);
        var expected = new DateTime(2099, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        host.Schedules.Verify(collection => collection.InsertOneAsync(
            It.Is<ScheduledTask>(task => task.Frequency == "hours" && task.IntervalHours == 6 &&
                task.Task.Kind == "prices" && task.Task.BatchSize == 400 && task.Enabled &&
                task.TimeZoneId == "America/New_York" && task.NextRunAt == expected),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        host.Jobs.Verify(collection => collection.InsertOneAsync(It.IsAny<UpdateJob>(),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public async Task InvalidIntervalsCannotBeScheduled(int interval)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(admin, "POST", "/api/scheduled-tasks",
            EndpointContractTests.ScheduleBody.Replace("intervalHours\":6", $"intervalHours\":{interval}"));
        Assert.Equal(400, (int)response.StatusCode);
    }

    [Fact]
    public async Task DueTaskQueuesExistingJobAndAdvancesPastMissedSlots()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var due = new DateTime(2030, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var now = due.AddHours(13);
        var task = PriceSchedule(due, "2030-01-01T03:00");
        var operationId = $"{task.Id}-{due.Ticks}";
        using var tasks = new ScheduledTasks(host.Services.GetRequiredService<IMongoClient>(),
            host.Services.GetRequiredService<UpdateJobs>(), new FixedClock(now), NullLogger<ScheduledTasks>.Instance);

        host.Schedules.SetupSequence(collection => collection.FindOneAndUpdateAsync(
            It.IsAny<FilterDefinition<ScheduledTask>>(), It.IsAny<UpdateDefinition<ScheduledTask>>(),
            It.IsAny<FindOneAndUpdateOptions<ScheduledTask, ScheduledTask>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(task).ReturnsAsync((ScheduledTask)null!);
        UpdateDefinition<ScheduledTask>? savedUpdate = null;
        host.Schedules.Setup(collection => collection.UpdateOneAsync(
            It.IsAny<FilterDefinition<ScheduledTask>>(), It.IsAny<UpdateDefinition<ScheduledTask>>(),
            It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .Callback((FilterDefinition<ScheduledTask> _, UpdateDefinition<ScheduledTask> update,
                UpdateOptions _, CancellationToken _) => savedUpdate = update)
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        await tasks.DispatchDueAsync(default);

        host.Jobs.Verify(collection => collection.InsertOneAsync(
            It.Is<UpdateJob>(job => job.Kind == UpdateJobKind.Prices && job.BatchSize == 400 && job.Id == operationId),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(savedUpdate);
        var fields = savedUpdate.Render(EndpointHost.RenderArgs(host.Schedules))["$set"];
        Assert.Equal(due.AddHours(18), fields["nextRunAt"].ToUniversalTime());
        Assert.Equal(operationId, fields["lastOperationId"].AsString);
    }

    [Theory]
    [InlineData("2027-03-13T20:00:00Z", "2027-03-14T02:00:00Z")]
    [InlineData("2027-03-14T02:00:00Z", "2027-03-14T07:00:00Z")]
    [InlineData("2027-03-14T07:00:00Z", "2027-03-14T13:00:00Z")]
    [InlineData("2027-11-07T01:00:00Z", "2027-11-07T08:00:00Z")]
    public void SixHourCadenceKeepsLocalPriceHoursAcrossClockChanges(string last, string next)
    {
        var due = DateTimeOffset.Parse(last).UtcDateTime;
        var task = PriceSchedule(due, "2027-03-13T03:00");
        Assert.Equal(DateTimeOffset.Parse(next).UtcDateTime, ScheduleTiming.NextOccurrence(task, due));
    }

    private static ScheduledTask PriceSchedule(DateTime due, string localRunAt) => new()
    {
        Task = new UpdateRequest { Kind = "prices" },
        NextRunAt = due,
        Frequency = "hours",
        IntervalHours = 6,
        LocalRunAt = localRunAt,
        TimeZoneId = "America/New_York"
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
