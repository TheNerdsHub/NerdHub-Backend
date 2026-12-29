using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class BracketIdentityTests
{
    private const string Id = "0123456789abcdef01234567";
    private const string Picks = "/api/brackets/" + Id + "/picks";
    // The migration drill uses the same issuer + subject vector as the endpoint fixture.
    private const string Migrated = Id + ":member:02045983c4f46b4f8a8552ad9c8198584f254efaec675e6116b916a0b74b2b60";
    private const string Other = Id + ":member:30eb3eb3cc8ca7425d0632a0b658845281080d0e328cedb22364d77d728a8244";

    private static Bracket Final() => new()
    {
        Id = Id, Size = 2, Teams = ["A", "B"], Rounds = ["Final"], Winners = [null]
    };

    private static BsonDocument Render(EndpointHost host, object filter) =>
        ((FilterDefinition<BracketPicks>)filter).Render(EndpointHost.RenderArgs(host.Picks));

    [Fact]
    public async Task TheSameSubjectAtAnotherIssuerCannotReadOrOverwriteMigratedPicks()
    {
        using var host = new EndpointHost();
        EndpointHost.Find(host.Brackets, Final());
        EndpointHost.Find<BracketPicks, string>(host.Picks);
        var saved = new BracketPicks { Id = Migrated, Winners = ["A"], Revision = 4, DisplayName = "Example" };
        host.Picks.Setup(p => p.FindAsync(It.IsAny<FilterDefinition<BracketPicks>>(),
            It.IsAny<FindOptions<BracketPicks, BracketPicks>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<BracketPicks> filter, FindOptions<BracketPicks, BracketPicks> _, CancellationToken _) =>
                EndpointHost.Cursor<BracketPicks>(Render(host, filter)["_id"].AsString == Migrated ? [saved] : []));
        host.Picks.Setup(p => p.ReplaceOneAsync(It.IsAny<FilterDefinition<BracketPicks>>(), It.IsAny<BracketPicks>(),
            It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));

        using var original = await host.ClientAsync(Actor.Member, issuer: "https://fixture.invalid");
        using var other = await host.ClientAsync(Actor.Member, issuer: "https://other.invalid");
        var recovered = await original.GetFromJsonAsync<JsonElement>(Picks);
        Assert.Equal(4, recovered.GetProperty("revision").GetInt32());
        Assert.Equal("A", recovered.GetProperty("matches")[0].GetProperty("winner").GetString());
        var empty = await other.GetFromJsonAsync<JsonElement>(Picks);
        Assert.Equal(0, empty.GetProperty("revision").GetInt32());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("matches")[0].GetProperty("winner").ValueKind);
        using var update = await other.PutAsJsonAsync(Picks, new ChooseWinner(1, "B", 0));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var write = Assert.Single(host.Picks.Invocations, call => call.Method.Name == "ReplaceOneAsync");
        Assert.Equal(Other, Render(host, write.Arguments[0])["_id"].AsString);
        Assert.Equal(Other, ((BracketPicks)write.Arguments[1]).Id);
    }

    [Fact]
    public async Task UnverifiedSheetsPauseOnlyTheAffectedBracketsMemberPicks()
    {
        using var host = new EndpointHost();
        EndpointHost.Find(host.Brackets, Final());
        EndpointHost.Find(host.Picks, Id + ":user:someone-else");
        using var member = await host.ClientAsync(Actor.Member);
        var pending = await member.GetFromJsonAsync<JsonElement>(Picks);
        Assert.True(pending.GetProperty("migrationPending").GetBoolean());
        Assert.Equal(0, pending.GetProperty("matches").GetArrayLength());
        Assert.DoesNotContain("someone-else", pending.GetRawText());
        using var update = await member.PutAsJsonAsync(Picks, new ChooseWinner(1, "B", 0));
        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        Assert.DoesNotContain(host.Picks.Invocations, call => call.Method.Name == "ReplaceOneAsync");
        var probes = host.Picks.Invocations.Where(call => call.Method.Name == "FindAsync").ToArray();
        Assert.Equal(2, probes.Length);
        Assert.All(probes, call =>
            Assert.Equal("^" + Id + ":user:", Render(host, call.Arguments[0])["_id"].AsBsonRegularExpression.Pattern));
    }

    [Fact]
    public async Task StandingsCountEachSheetButOnlyMarkTheCorrectIssuersEntryAsMine()
    {
        using var host = new EndpointHost();
        var bracket = Final();
        bracket.PickDeadline = DateTime.UnixEpoch;
        bracket.Winners = ["A"];
        EndpointHost.Find(host.Brackets, bracket);
        EndpointHost.Find(host.Picks,
            new BracketPicks { Id = Migrated, Winners = ["A"], DisplayName = "Original" },
            new BracketPicks { Id = Other, Winners = ["B"], DisplayName = "Other" },
            new BracketPicks { Id = Id + ":user:unverified", Winners = ["A"], DisplayName = "Unverified" });
        using var member = await host.ClientAsync(Actor.Member, issuer: "https://other.invalid");
        var rows = await member.GetFromJsonAsync<BracketStanding[]>("/api/brackets/" + Id + "/standings");
        Assert.NotNull(rows);
        Assert.Equal(3, rows.Length);
        Assert.Equal("Other", Assert.Single(rows, row => row.Mine).Name);
        Assert.Equal([1, 1, 0], rows.Select(row => row.Points));
    }

    [Fact]
    public async Task OpenInstallationsReuseTheSameBrowserCookieWithoutAProfileOrMigrationCheck()
    {
        using var host = new EndpointHost(oidc: false);
        EndpointHost.Find(host.Brackets, Final());
        using var client = await host.ClientAsync(Actor.Anonymous);
        using var first = await client.GetAsync(Picks);
        first.EnsureSuccessStatusCode();
        var cookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("NerdHub.Picks=", cookie);
        foreach (var attribute in new[] { "path=/api/brackets", "httponly", "secure", "samesite=lax", "max-age=31536000" })
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        var pair = cookie.Split(';')[0];
        var browser = Guid.ParseExact(pair.Split('=')[1], "N");
        client.DefaultRequestHeaders.Add("Cookie", pair);
        using var second = await client.GetAsync(Picks);
        second.EnsureSuccessStatusCode();
        Assert.False(second.Headers.Contains("Set-Cookie"));
        var reads = host.Picks.Invocations.Where(call => call.Method.Name == "FindAsync").ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, call => Assert.Equal($"{Id}:browser:{browser:N}", Render(host, call.Arguments[0])["_id"].AsString));
    }
}
