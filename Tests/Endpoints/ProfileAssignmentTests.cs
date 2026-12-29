using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public class ProfileAssignmentTests
{
    private const string Directory = "/api/profile/connections/directory";
    private const string Assign = "/api/profile/connections/assign";
    private const string Issuer = "https://members.invalid";
    private const string Main = "76561198000000003";
    private const string Alt = "76561198000000001";
    private const string SecondAlt = "76561198000000002";
    private static readonly DateTime Now = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly MemberLogin Admin = new(MemberKey.For(Issuer, "endpoint-test-admin"),
        Issuer, "endpoint-test-admin", null);
    private static readonly MemberLogin Member = new(MemberKey.For(Issuer, "private-subject"),
        Issuer, "lucy", "Lucy Bell");
    private static readonly UserMapping[] Rows =
    [
        new() { Username = "Extra", SteamId = SecondAlt, PrimarySteamId = Main },
        new() { Username = "Primary", SteamId = Main, PrimarySteamId = Main, DiscordId = "1" },
        new() { Username = "LUCY", SteamId = Alt, PrimarySteamId = Main },
        new() { Username = "Discord only", DiscordId = "2" }
    ];
    private static readonly string[] Group = [$"steam:{Main}", $"steam:{Alt}", $"steam:{SecondAlt}", "discord:1"];
    private static readonly ProfileAssignment Both = new(Member.Id, Member.Login, 0, "Primary", Group, ["steam", "discord"]);
    private static readonly ProfileAssignment Own = new(Admin.Id, Admin.Login, 0, "Discord only", ["discord:2"], ["discord"]);

    private static EndpointHost Fixture(params MemberConnections[] records)
    {
        var host = new EndpointHost();
        EndpointHost.Find(host.Logins, Member, Admin with { Login = "old-admin" });
        EndpointHost.Find(host.Mappings, Rows);
        EndpointHost.Find(host.Connections, records);
        return host;
    }

    private static AssignmentRequest Request(params ProfileAssignment[] edits) =>
        new("test-session", true, "signins", edits);

    private static void NoWrites(EndpointHost host) =>
        Assert.DoesNotContain(host.Connections.Invocations, call => call.Method.Name is "InsertOneAsync" or "ReplaceOneAsync");

    [Fact]
    public async Task DirectoryUsesCurrentIssuerAndSessionAndSuggestsOneGroupFromAnAlternateName()
    {
        var past = new ConnectionEvent(Now, "private-actor", "previous-reviewer", "reject", "discord", "3", null);
        using var host = Fixture(new MemberConnections(Member.Id, Member.Login, 4, [], [past]));
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        using var response = await admin.GetAsync(Directory);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadAsStringAsync();
        var directory = JsonSerializer.Deserialize<AssignmentDirectory>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("signins", directory.Source);
        Assert.Collection(directory.Members,
            self =>
            {
                Assert.True(self.IsSelf);
                Assert.Equal(Admin.Id, self.MemberId);
                Assert.Equal(Admin.Login, self.Login);
            },
            member =>
            {
                Assert.False(member.IsSelf);
                Assert.Equal(Member.Id, member.MemberId);
                Assert.Equal(4, member.Revision);
            });
        var primary = Assert.Single(directory.Mappings, mapping => mapping.Username == "Primary");
        Assert.Equal(Group, primary.Group);
        Assert.Equal([Main, Alt, SecondAlt], primary.SteamAccounts.Select(account => account.SteamId));
        Assert.Equal(Member.Id, primary.SuggestedMemberId);
        Assert.Empty(Assert.Single(directory.Mappings, mapping => mapping.Username != "Primary").SteamAccounts);
        foreach (var field in new[] { Issuer, "private-subject", "old-admin", "private-actor", "previous-reviewer", "history" })
            Assert.DoesNotContain(field, json);
        var find = Assert.Single(host.Logins.Invocations, call => call.Method.Name == "FindAsync");
        var filter = (FilterDefinition<MemberLogin>)find.Arguments[0];
        Assert.Equal(Issuer, filter.Render(EndpointHost.RenderArgs(host.Logins))["issuer"].AsString);
        NoWrites(host);
    }

    [Fact]
    public void AmbiguousNamesOnEitherSideNeverSuggestAssignments()
    {
        var roster = new MemberDirectory.Roster("authentik", null, Admin, [Admin, Member]);
        var other = new MemberLogin("other", Issuer, "someone", "Extra");
        var twoMembers = new ProfileAssignments.Snapshot(roster with { Members = [Admin, Member, other] }, Rows, []);
        Assert.All(twoMembers.Describe().Mappings, mapping => Assert.Null(mapping.SuggestedMemberId));
        var anotherAccount = new UserMapping { Username = "Another", Nickname = "Lucy Bell", DiscordId = "3" };
        var twoGroups = new ProfileAssignments.Snapshot(roster, [.. Rows, anotherAccount], []);
        Assert.All(twoGroups.Describe().Mappings, mapping => Assert.Null(mapping.SuggestedMemberId));
    }

    [Fact]
    public void AltNicknameAmbiguityAlsoDisqualifiesTheMembersOtherMatch()
    {
        var other = new MemberLogin("other", Issuer, "someone", "Jay Brown");
        var roster = new MemberDirectory.Roster("authentik", null, Admin, [Admin, Member, other]);
        var extra = new UserMapping { Username = "Extra", Nickname = "jay brown", SteamId = SecondAlt, PrimarySteamId = Main };
        UserMapping[] mixed = [extra, Rows[1], Rows[2]];
        var single = new ProfileAssignments.Snapshot(roster, mixed, []);
        Assert.Null(Assert.Single(single.Describe().Mappings).SuggestedMemberId);
        var another = new UserMapping { Username = "Lucy Bell", DiscordId = "2" };
        var snapshot = new ProfileAssignments.Snapshot(roster, [.. mixed, another], []);
        var groups = snapshot.Describe().Mappings;
        Assert.Equal(2, groups.Length);
        Assert.All(groups, group => Assert.Null(group.SuggestedMemberId));
    }

    [Fact]
    public async Task OneAdminCanLinkTheirOwnDiscordAndAnotherMembersWholeGroupWithoutRequests()
    {
        using var host = Fixture();
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        using var response = await admin.PostAsJsonAsync(Assign, Request(Own, Both));
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AssignmentResult>();
        Assert.Equal([Admin.Id, Member.Id], result!.Assigned);
        Assert.Empty(result.Conflicts);
        var writes = host.Connections.Invocations.Where(call => call.Method.Name == "InsertOneAsync")
            .Select(call => (MemberConnections)call.Arguments[0]).ToDictionary(record => record.Id);
        Assert.Equal("2", Assert.Single(writes[Admin.Id].Links).AccountId);
        Assert.Equal(Own.Group, writes[Admin.Id].OwnershipKeys);
        var saved = writes[Member.Id];
        Assert.Equal(Member.Login, saved.Login);
        Assert.Equal(1, saved.Revision);
        Assert.Equal(Group, saved.OwnershipKeys);
        Assert.Equal(Main, Assert.Single(saved.Links, link => link.Provider == "steam").AccountId);
        Assert.Equal("1", Assert.Single(saved.Links, link => link.Provider == "discord").AccountId);
        Assert.All(saved.Links, link =>
        {
            Assert.Equal(link.RequestedAt, link.VerifiedAt);
            Assert.Equal(Group, link.Group);
        });
        Assert.Equal(Both.Providers, saved.History.Select(entry => entry.Provider));
        Assert.All(writes.Values.SelectMany(record => record.History), entry =>
        {
            Assert.Equal(Admin.Id, entry.ActorId);
            Assert.Equal(Admin.Login, entry.ActorLogin);
            Assert.Equal("assign", entry.Action);
        });
    }

    [Theory]
    [InlineData(Alt, false)]
    [InlineData("76561198000000004", true)]
    public async Task DirectPrimaryLinkAcceptsSignInClaimsForAltsInTheVerifiedGroupOnly(string steamId, bool mismatch)
    {
        var snapshot = new ProfileAssignments.Snapshot(new("authentik", null, Admin, [Admin, Member]), Rows, []);
        var saved = snapshot.Prepare(Both, "authentik", Now);
        using var host = Fixture(saved);
        using var scope = host.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountConnections>();
        var signIn = new ClaimsPrincipal(new ClaimsIdentity([new Claim("steam_id", steamId)], "test"));
        var profile = await accounts.Describe(new(Member.Id, 0, Member.Login, []), signIn, CancellationToken.None);
        Assert.Equal(Main, profile.Accounts!.SteamId);
        Assert.Equal([Main, Alt, SecondAlt], profile.Accounts.SteamAccounts!.Select(account => account.SteamId));
        Assert.Equal(mismatch, profile.Connections!.ClaimMismatch);
    }

    [Fact]
    public async Task InvalidOrOverlappingEditsRejectTheEntireBatch()
    {
        using var host = Fixture();
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        AssignmentRequest[] malformed =
        [
            Request(), Request(Both) with { Confirmed = false }, Request(Both) with { Source = "unknown" },
            Request(Both with { Revision = -1 }), Request(Both with { Group = [] }),
            Request(Both with { Providers = [] }), Request(Both with { Providers = ["other"] }),
            Request(Both with { Providers = ["steam", "steam"] }),
            Request(Both, Own with { MemberId = Both.MemberId, Login = Both.Login }),
            Request(Both, Own with { Group = [$"steam:{Alt}"], Providers = ["steam"] })
        ];
        foreach (var request in malformed)
        {
            using var result = await admin.PostAsJsonAsync(Assign, request);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }
        NoWrites(host);
    }

    [Fact]
    public async Task StaleSessionRosterProfileOrGroupRejectsEvenEarlierValidEditsBeforeWriting()
    {
        using var host = Fixture();
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        AssignmentRequest[] stale =
        [
            Request(Both) with { SessionId = "previous" }, Request(Both) with { Source = "authentik" },
            Request(Own, Both with { Login = "previous" }), Request(Own, Both with { Revision = 1 }),
            Request(Own, Both with { MemberId = MemberKey.For("https://other.invalid", "private-subject") }),
            Request(Own, Both with { Username = "old name" }),
            Request(Own, Both with { Group = [$"steam:{Main}", $"steam:{Alt}", "discord:1"] }),
            Request(Own, Both with { Group = [$"steam:{Alt}", $"steam:{Main}", $"steam:{SecondAlt}", "discord:1"] }),
            Request(Own with { Providers = ["steam"] })
        ];
        foreach (var request in stale)
        {
            using var result = await admin.PostAsJsonAsync(Assign, request);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        }
        NoWrites(host);
    }

    [Fact]
    public void AssigningPendingAltRetainsVerifiedDiscordAndProtectsBothAgainstReplacement()
    {
        var roster = new MemberDirectory.Roster("authentik", null, Admin, [Admin, Member]);
        var verified = new ProviderLink("discord", "1", Now, false, Now, Group);
        var pending = new ProviderLink("steam", Alt, Now, true);
        var record = new MemberConnections(Member.Id, Member.Login, 8, [verified, pending], [], Group);
        var snapshot = new ProfileAssignments.Snapshot(roster, Rows, [record]);
        var edit = Both with { Revision = 8, Providers = ["steam"] };
        var next = snapshot.Prepare(edit, "authentik", Now.AddDays(1));
        Assert.Equal(9, next.Revision);
        Assert.Contains(verified, next.Links);
        var steam = Assert.Single(next.Links, link => link.Provider == "steam");
        Assert.Equal(pending.AccountId, steam.AccountId);
        Assert.Equal(pending.RequestedAt, steam.RequestedAt);
        Assert.True(steam.ClaimMismatch);
        Assert.Equal(Now.AddDays(1), steam.VerifiedAt);
        Assert.Equal(Group, steam.Group);
        Assert.Equal("steam", Assert.Single(next.History).Provider);
        Assert.Throws<ProfileAssignments.Conflict>(() => snapshot.Prepare(edit with { Providers = ["discord"] }, "authentik", Now));
        var differentGroup = Own with { MemberId = Member.Id, Login = Member.Login, Revision = 8 };
        Assert.Throws<ProfileAssignments.Conflict>(() => snapshot.Prepare(differentGroup, "authentik", Now));
    }

    [Fact]
    public void AssigningSteamCannotReserveAnotherDiscordAccountOverAnUnselectedRequest()
    {
        var pending = new ProviderLink("discord", "2", Now, false);
        var record = new MemberConnections(Member.Id, Member.Login, 1, [pending], []);
        var snapshot = new ProfileAssignments.Snapshot(new("signins", null, Admin, [Admin, Member]), Rows, [record]);
        var steam = Both with { Revision = 1, Providers = ["steam"] };
        Assert.Throws<ProfileAssignments.Conflict>(() => snapshot.Prepare(steam, "signins", Now));
    }

    [Fact]
    public void NewAltRequiresReconfirmingAllStaleProvidersTogether()
    {
        string[] oldGroup = [$"steam:{Main}", $"steam:{Alt}", "discord:1"];
        var record = new MemberConnections(Member.Id, Member.Login, 3,
            [new("steam", Alt, Now, false, Now, oldGroup), new("discord", "1", Now, false, Now, oldGroup)], [], oldGroup);
        var snapshot = new ProfileAssignments.Snapshot(new("signins", null, Admin, [Admin, Member]), Rows, [record]);
        var directory = snapshot.Describe();
        Assert.All(Assert.Single(directory.Members, item => !item.IsSelf).Links, link => Assert.True(link.NeedsReview));
        var mapping = Assert.Single(directory.Mappings, item => item.OwnerId == Member.Id);
        Assert.Empty(mapping.Linked);
        Assert.Null(mapping.SuggestedMemberId);
        var edit = Both with { Revision = 3 };
        Assert.Throws<ProfileAssignments.Conflict>(() => snapshot.Prepare(edit with { Providers = ["steam"] }, "signins", Now));
        var next = snapshot.Prepare(edit, "signins", Now.AddDays(1));
        Assert.Equal(Alt, Assert.Single(next.Links, link => link.Provider == "steam").AccountId);
        Assert.Equal(Group, next.OwnershipKeys);
        Assert.All(next.Links, link => Assert.Equal(Group, link.Group));
    }

    [Fact]
    public async Task AnotherOwnersReservationOnJustOneAltPreventsTakingTheGroup()
    {
        string[] formerGroup = [$"steam:{SecondAlt}"];
        var owner = new MemberConnections(MemberKey.For("https://other.invalid", "another"), "another-login", 1,
            [new("steam", SecondAlt, Now, false, Now, formerGroup)], [], formerGroup);
        using var host = Fixture(owner);
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        var directory = await admin.GetFromJsonAsync<AssignmentDirectory>(Directory);
        var group = Assert.Single(directory!.Mappings, mapping => mapping.Username == Both.Username);
        Assert.Null(group.SuggestedMemberId);
        Assert.NotNull(group.OwnerId);
        Assert.NotEqual(owner.Id, group.OwnerId);
        Assert.NotEqual(owner.Login, group.OwnerLogin);
        using var response = await admin.PostAsJsonAsync(Assign, Request(Own, Both));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        NoWrites(host);
    }

    [Fact]
    public async Task ConditionalWriteRaceReportsOnlyTheAffectedMember()
    {
        using var host = Fixture(new MemberConnections(Member.Id, Member.Login, 3, [], []));
        using var admin = await host.ClientAsync(Actor.Admin, issuer: Issuer);
        host.Connections.Setup(collection => collection.ReplaceOneAsync(It.IsAny<FilterDefinition<MemberConnections>>(),
                It.IsAny<MemberConnections>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(0, 0, null));
        using var response = await admin.PostAsJsonAsync(Assign, Request(Both with { Revision = 3 }, Own));
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AssignmentResult>();
        Assert.Equal([Member.Id], result!.Conflicts);
        Assert.Equal([Admin.Id], result.Assigned);
        var replace = Assert.Single(host.Connections.Invocations, call => call.Method.Name == "ReplaceOneAsync");
        var match = ((FilterDefinition<MemberConnections>)replace.Arguments[0]).Render(EndpointHost.RenderArgs(host.Connections));
        Assert.Equal(Member.Id, match["_id"].AsString);
        Assert.Equal(3, match["revision"].ToInt64());
        Assert.Equal(4, ((MemberConnections)replace.Arguments[1]).Revision);
    }
}
