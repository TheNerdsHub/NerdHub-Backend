using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class DailySelectionTests
{
    private static readonly DateTime Start = new(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EveryIdAppearsOncePerCycleWithNoBoundaryRepeats()
    {
        string[] ids = ["a", "b", "c", "d", "e"];
        DailyRotation? state = null;
        for (var cycle = 0; cycle < 50; cycle++)
        {
            for (var turn = 0; turn < ids.Length; turn++)
            {
                var previous = state?.Current;
                state = DailySelection.Draw("website", Start.AddDays(cycle * ids.Length + turn), state, ids)!;
                Assert.NotEqual(previous, state.Current);
                Assert.Equal(turn + 1, state.Served.Length);
                Assert.Equal(state.Current, state.Served.Last());
            }
            Assert.Equal(ids, state!.Served.Order());
        }
    }

    [Fact]
    public void NewIdsJoinTheRemainingPoolAndHiddenQuotesAreSkipped()
    {
        var state = new DailyRotation("website", Start, "b", 2) { Served = ["a", "b"] };
        var next = DailySelection.Draw("website", Start, state, ["a", "c", "d"])!;
        var after = DailySelection.Draw("website", Start.AddDays(1), next, ["b", "c", "d"])!;
        Assert.Equal(["a", "b", "c", "d"], after.Served.Order());
        Assert.Null(DailySelection.Draw("website", Start, after, []));
        Assert.Equal("c", DailySelection.Draw("website", Start, after, ["c"])!.Current);
    }

    [Fact]
    public async Task ConcurrentInstancesShareOnePickPerScopeAfterRestartAndAcrossUtcMidnight()
    {
        using var host = new EndpointHost();
        var client = host.Services.GetRequiredService<IMongoClient>();
        var rotations = Mock.Get(client.GetDatabase("NH-Quotes").GetCollection<DailyRotation>("dailyRotations"));
        var saved = new Dictionary<string, BsonDocument>();
        var args = EndpointHost.RenderArgs(rotations);
        rotations.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<DailyRotation>>(),
            It.IsAny<FindOptions<DailyRotation, DailyRotation>>(), It.IsAny<CancellationToken>()))
            .Returns(async (FilterDefinition<DailyRotation> query, FindOptions<DailyRotation, DailyRotation> options,
                CancellationToken _) =>
            {
                await Task.Yield();
                var filter = query.Render(args);
                lock (saved)
                {
                    if (!saved.TryGetValue(filter["_id"].AsString, out var doc) ||
                        (filter.TryGetValue("revision", out var expected) && doc["revision"] != expected))
                        return EndpointHost.Cursor<DailyRotation>([]);
                    var snapshot = doc.DeepClone().AsBsonDocument;
                    if (options.Projection != null) snapshot.Remove("served");
                    return EndpointHost.Cursor([BsonSerializer.Deserialize<DailyRotation>(snapshot)]);
                }
            });
        rotations.Setup(c => c.ReplaceOneAsync(It.IsAny<FilterDefinition<DailyRotation>>(),
            It.IsAny<DailyRotation>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<DailyRotation> query, DailyRotation next, ReplaceOptions options,
                CancellationToken _) =>
            {
                var filter = query.Render(args);
                Assert.Equal(next.Id, filter["_id"].AsString);
                lock (saved)
                {
                    var exists = saved.TryGetValue(next.Id, out var previous);
                    if (exists ? previous!["revision"] != filter["revision"] : !options.IsUpsert)
                        return new ReplaceOneResult.Acknowledged(0, 0, null);
                    saved[next.Id] = next.ToBsonDocument();
                    return new ReplaceOneResult.Acknowledged(exists ? 1 : 0, exists ? 1 : 0, exists ? null : next.Id);
                }
            });
        var ids = Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString()).ToList();
        host.Quotes.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<Quote>>(),
            It.IsAny<FindOptions<Quote, string?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => EndpointHost.Cursor<string?>([.. ids]));
        host.Quotes.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<Quote>>(),
            It.IsAny<FindOptions<Quote, Quote>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<Quote> query, FindOptions<Quote, Quote> _, CancellationToken _) =>
            {
                var id = query.Render(EndpointHost.RenderArgs(host.Quotes))["_id"].AsObjectId.ToString();
                return EndpointHost.Cursor<Quote>(ids.Contains(id) ? [new Quote { Id = id }] : []);
            });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<string?> Request(DateTime time, string? scope = null) =>
            (await new DailySelection(client, new FixedClock(time))
                .Get(scope, Builders<Quote>.Filter.Empty, timeout.Token))?.Id;
        async Task<string> Concurrent(DateTime time)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Request(time)));
            return Assert.Single(results.Distinct())!;
        }

        var first = await Concurrent(Start);
        ids.Add(ObjectId.GenerateNewId().ToString());
        Assert.Equal(first, await Request(Start.AddDays(1).AddTicks(-1)));
        await Request(Start, "71");
        await Request(Start, "72");
        Assert.Equal(["guild:71", "guild:72", "website"], saved.Keys.Order());
        var second = await Concurrent(Start.AddDays(1));
        Assert.NotEqual(first, second);
        Assert.Equal(2, saved["website"]["revision"].AsInt64);
        Assert.Equal(1, saved["guild:71"]["revision"].AsInt64);

        ids.Remove(second);
        var replacement = await Concurrent(Start.AddDays(1));
        Assert.DoesNotContain(replacement, new[] { first, second });
        Assert.Equal(3, saved["website"]["revision"].AsInt64);
        Assert.Equal([first, second, replacement], saved["website"]["served"].AsBsonArray.Select(q => q.AsString));
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
