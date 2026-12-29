using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class AccountConnectionsTests
{
    private const string Main = "76561198000000001";
    private const string Alt = "76561198000000002";
    private const string Path = "/api/profile/connections";
    private const string Review = Path + "/review";
    private static readonly DateTime Now = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly UserMapping[] Mappings =
    [
        new() { Username = "Primary", SteamId = Main, DiscordId = "1", PrimarySteamId = Main },
        new() { Username = "Alternate", SteamId = Alt, PrimarySteamId = Main },
        new() { Username = "Discord only", DiscordId = "2" }
    ];
    private static readonly string[] Group = [$"steam:{Main}", $"steam:{Alt}", "discord:1"];
    private static readonly ProviderLink Pending = new("steam", Alt, Now, false);
    private static readonly ProviderLink Verified = Pending with { VerifiedAt = Now, Group = Group };
    private static readonly MemberConnections Empty = new("member", "Test", 0, [], []);

    public AccountConnectionsTests() => MongoMapping.Register();

    [Fact]
    public void MalformedOrAmbiguousAlternateGroupsAreUnavailableInAllViews()
    {
        UserMapping[] invalid =
        [
            new() { Username = "duplicate", SteamId = Alt },
            new() { Username = "two Discord owners", DiscordId = "1" },
            new() { Username = "malformed alt", SteamId = "123", PrimarySteamId = Main },
            new() { Username = "nested alt", SteamId = "76561198000000003", PrimarySteamId = Alt },
            new() { Username = "two services on alt", SteamId = "76561198000000004", DiscordId = "3", PrimarySteamId = Main }
        ];
        foreach (var problem in invalid)
        {
            UserMapping[] rows = [.. Mappings, problem];
            Assert.Null(AccountConnections.Resolve(rows, "steam", Main));
            Assert.Null(AccountConnections.Resolve(rows, "discord", "1"));
            Assert.Null(new AccountConnections.MappingIndex(rows).Find(Pending));
            Assert.NotNull(AccountConnections.Resolve(rows, "discord", "2"));
        }
    }

    [Fact]
    public void DiscordOnlyPrimaryAndAlternateAreMatchedWithoutRewritingMappings()
    {
        var primary = AccountConnections.Resolve(Mappings, "steam", Main);
        var alt = AccountConnections.Resolve(Mappings, "steam", Alt);
        var discord = AccountConnections.Resolve(Mappings, "discord", "1");
        Assert.Equal(Group, primary!.Keys);
        Assert.Equal(Group, alt!.Keys);
        Assert.Equal(Group, discord!.Keys);
        Assert.Same(Mappings[0], alt.Primary);
        Assert.Equal([Main, Alt], alt.Steam.Select(link => link.SteamId));
        var standalone = AccountConnections.Resolve(Mappings, "discord", "2");
        Assert.Equal(["discord:2"], standalone!.Keys);
        Assert.Empty(standalone.Steam);
        Assert.Null(AccountConnections.Resolve([Mappings[1]], "steam", Alt));
        Assert.Null(AccountConnections.Resolve([.. Mappings, Mappings[2]], "discord", "2"));
    }

    [Fact]
    public void ConflictingOrMalformedClaimsAreWarningsAndNeverProof()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("steam_id", Main), new Claim("discordId", "2")]));
        var hints = AccountConnections.Hints.From(user);
        var primary = AccountConnections.Resolve(Mappings, "steam", Main);
        Assert.True(hints.Mismatch("steam", Main, primary));
        Assert.True(hints.Mismatch("steam", Alt, null));
        user.AddIdentity(new ClaimsIdentity([new Claim("steamId", Alt), new Claim("discord_id", "not-an-id")]));
        hints = AccountConnections.Hints.From(user);
        Assert.True(hints.Ambiguous);
        Assert.Null(hints.Steam);
        Assert.Null(hints.Discord);
    }

    [Fact]
    public void OwnershipAndHistoryMoveTogetherAndPendingDocumentsOmitTheSparseIndexKey()
    {
        var requested = AccountConnections.Changed(Empty, "member", "Test", Now, "request", Pending);
        var doc = requested.ToBsonDocument();
        Assert.False(doc.Contains("ownershipKeys"));
        Assert.Equal(Pending, Assert.Single(BsonSerializer.Deserialize<MemberConnections>(doc).Links));
        var approved = AccountConnections.Changed(requested, "admin", "Reviewer", Now, "approve", Verified);
        Assert.Equal(Group, approved.OwnershipKeys);
        var linked = AccountConnections.Changed(approved, "admin", "Reviewer", Now, "approve",
            Verified with { Provider = "discord", AccountId = "1" });
        Assert.Equal(Group, linked.OwnershipKeys);
        var first = AccountConnections.Changed(linked, "member", "Test", Now, "disconnect", Verified);
        Assert.Equal(Group, first.OwnershipKeys);
        var last = AccountConnections.Changed(first, "admin", "Reviewer", Now, "revoke", first.Links[0]);
        Assert.Equal(5, last.Revision);
        Assert.Empty(last.Links);
        Assert.False(last.ToBsonDocument().Contains("ownershipKeys"));
        Assert.Equal(["request", "approve", "approve", "disconnect", "revoke"], last.History.Select(entry => entry.Action));
        Assert.Equal("admin", last.History[^1].ActorId);
        Assert.Equal(Group, last.History[^1].Group);
    }

    [Fact]
    public void OlderPendingLinksRemainReviewableAndDiscardObsoleteFields()
    {
        var requested = AccountConnections.Changed(Empty, "member", "Test", Now, "request", Pending);
        var original = requested.ToBsonDocument();
        var legacy = original.DeepClone().AsBsonDocument;
        var link = legacy["links"][0].AsBsonDocument;
        link["code"] = "old value";
        link["expiresAt"] = DateTime.UnixEpoch;
        var read = BsonSerializer.Deserialize<MemberConnections>(legacy);
        Assert.Equal(original, read.ToBsonDocument());
        var mapping = AccountConnections.Resolve(Mappings, "steam", Alt);
        Assert.Null(AccountConnections.Blocked(Assert.Single(read.Links), read, mapping, new(Mappings)));
    }

    [Fact]
    public void AssignmentUpdatesBothProvidersInOneRevisionAndPreservesTheMemberLogin()
    {
        var discord = Verified with { Provider = "discord", AccountId = "1" };
        var record = AccountConnections.Changed(Empty, "admin", "Reviewer", Now, "assign", Verified, discord);
        Assert.Equal(1, record.Revision);
        Assert.Equal(Empty.Login, record.Login);
        Assert.Equal([Verified, discord], record.Links);
        Assert.Equal(Group, record.OwnershipKeys);
        Assert.Equal(["steam", "discord"], record.History.Select(item => item.Provider));
        Assert.All(record.History, entry =>
        {
            Assert.Equal("assign", entry.Action);
            Assert.Equal("admin", entry.ActorId);
            Assert.Equal("Reviewer", entry.ActorLogin);
            Assert.Equal(Group, entry.Group);
        });
        Assert.Throws<ArgumentException>(() =>
            AccountConnections.Changed(Empty, "admin", "Reviewer", Now, "assign", Verified, Verified));
    }

    [Fact]
    public void IncompatibleOrMissingMappingsRequireReview()
    {
        var mapping = AccountConnections.Resolve(Mappings, "steam", Alt);
        Assert.Null(AccountConnections.Blocked(Pending, Empty, mapping, new(Mappings)));
        Assert.NotNull(AccountConnections.Blocked(Pending, Empty, null, new(Mappings)));
        var other = Pending with { Provider = "discord", AccountId = "2" };
        var discord = AccountConnections.Resolve(Mappings, "discord", "2");
        var existing = Empty with { Links = [Verified] };
        Assert.NotNull(AccountConnections.Blocked(other, existing, discord, new(Mappings)));
        Assert.NotNull(AccountConnections.Blocked(Verified, existing, discord, new(Mappings)));
    }

    [Fact]
    public async Task MemberMayNotTargetAnotherProfileOrUseAnEarlierSignIn()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        var change = new ConnectionEdit("test-session", 0, "request", "steam", Main);
        using var stale = await member.PostAsJsonAsync(Path, change with { SessionId = "previous" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var forged = await member.PostAsJsonAsync(Path, new
        {
            change.SessionId, change.Action, change.Provider, change.AccountId, change.Revision, memberId = "somebody-else"
        });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using var invalid = await member.PostAsJsonAsync(Path, change with { AccountId = "alex" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        host.Connections.Verify(collection => collection.InsertOneAsync(
            It.IsAny<MemberConnections>(), It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneAdminCanApproveRequestsIncludingTheirOwnAfterReviewingTheCurrentGroup(bool self)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        using var member = await host.ClientAsync(Actor.Member);
        var requester = self ? admin : member;
        EndpointHost.Find(host.Mappings, Mappings);
        using var requested = await requester.PostAsJsonAsync(Path, new ConnectionEdit("test-session", 0, "request", "steam", Alt));
        Assert.Equal(HttpStatusCode.NoContent, requested.StatusCode);
        var write = Assert.Single(host.Connections.Invocations, call => call.Method.Name == "InsertOneAsync");
        var record = (MemberConnections)write.Arguments[0];
        Assert.Null(record.OwnershipKeys);
        Assert.Null(Assert.Single(record.Links).VerifiedAt);
        EndpointHost.Find(host.Connections, record);
        var profile = await requester.GetFromJsonAsync<JsonElement>("/api/profile");
        var queue = await admin.GetFromJsonAsync<JsonElement>(Review);
        var personal = profile.GetProperty("connections").GetProperty("links")[0];
        var pending = queue[0].GetProperty("links")[0];
        foreach (var link in new[] { personal, pending })
        {
            Assert.False(link.TryGetProperty("code", out _));
            Assert.False(link.TryGetProperty("expiresAt", out _));
            Assert.Equal(Alt, link.GetProperty("accountId").GetString());
        }
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("blocked").ValueKind);
        var review = new ConnectionReview("test-session", record.Revision, "approve", "steam", Alt, record.Id, true, Group);
        using var forbidden = await member.PostAsJsonAsync(Review, review);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var unconfirmed = await admin.PostAsJsonAsync(Review, review with { Confirmed = false });
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        using var pastSession = await admin.PostAsJsonAsync(Review, review with { SessionId = "previous" });
        Assert.Equal(HttpStatusCode.Conflict, pastSession.StatusCode);
        using var stale = await admin.PostAsJsonAsync(Review, review with { Group = ["steam:" + Alt] });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        MemberConnections? saved = null;
        host.Connections.Setup(collection => collection.ReplaceOneAsync(It.IsAny<FilterDefinition<MemberConnections>>(),
                It.IsAny<MemberConnections>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<MemberConnections>, MemberConnections, ReplaceOptions, CancellationToken>((filter, next, _, _) =>
            {
                var match = filter.Render(EndpointHost.RenderArgs(host.Connections)).AsBsonDocument;
                Assert.Equal(record.Id, match["_id"].AsString);
                Assert.Equal(record.Revision, match["revision"].ToInt64());
                saved = next;
            }).ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));
        using var success = await admin.PostAsJsonAsync(Review, review);
        Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
        Assert.Equal(Group, saved!.OwnershipKeys);
        Assert.NotNull(Assert.Single(saved.Links).VerifiedAt);
        Assert.Equal(record.Login, saved.Login);
        Assert.Equal(self, saved.Id == saved.History[^1].ActorId);
        Assert.Equal("endpoint-test-admin", saved.History[^1].ActorLogin);
        Assert.Equal("approve", saved.History[^1].Action);
    }

    [Fact]
    public async Task AnotherMembersDiscordReservationStillBlocksTheWholeSteamGroup()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var discord = Verified with { Provider = "discord", AccountId = "1" };
        var owner = AccountConnections.Changed(Empty, "admin", "Reviewer", Now, "assign", discord);
        var request = Empty with { Id = "someone-else", Links = [Pending] };
        EndpointHost.Find(host.Connections, owner, request);
        EndpointHost.Find(host.Mappings, Mappings);
        var queue = await admin.GetFromJsonAsync<ConnectionQueueItem[]>(Review);
        Assert.Equal(request.Id, queue![0].MemberId);
        Assert.Contains("Another member owns", Assert.Single(queue[0].Links).Blocked);
        Assert.Null(Assert.Single(queue[1].Links).Blocked);
    }

    [Fact]
    public async Task VerifiedProvidersRemainSeparateAndChangedMappingsAreWithheld()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        EndpointHost.Find(host.Mappings, Mappings);
        EndpointHost.Find(host.Connections, Empty with { Links = [Verified] });
        var profile = await member.GetFromJsonAsync<MemberProfile>("/api/profile");
        Assert.Equal(Main, profile!.Accounts!.SteamId);
        Assert.Equal([Main, Alt], profile.Accounts.SteamAccounts!.Select(item => item.SteamId));
        Assert.Null(profile.Accounts.DiscordId);
        EndpointHost.Find(host.Mappings, Mappings[0]);
        profile = await member.GetFromJsonAsync<MemberProfile>("/api/profile");
        Assert.Null(profile!.Accounts);
        Assert.True(profile.Connections!.Links[0].NeedsReview);

        EndpointHost.Find(host.Mappings, Mappings);
        EndpointHost.Find(host.Connections, Empty with
        {
            Links = [Verified with { Provider = "discord", AccountId = "2", Group = ["discord:2"] }]
        });
        profile = await member.GetFromJsonAsync<MemberProfile>("/api/profile");
        Assert.Null(profile!.Accounts!.SteamId);
        Assert.Equal("2", profile.Accounts.DiscordId);
    }
}
