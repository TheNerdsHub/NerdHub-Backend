using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class AuthentikDirectoryTests
{
    private const string Authority = "https://auth.test:8443/application/o/nerdhub/";
    private const string Group = "7866eed2-4856-41cc-a125-8844fa439caf";
    private const string Other = "4d4c477a-e6e1-4194-8282-c343611d624a";
    private const string Token = "test-directory-token";

    private static AuthentikDirectory Directory(Stub transport, string? mode = null, string group = Group,
        string token = Token, string authority = Authority) =>
        new(transport, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:Authority"] = authority, ["Auth:ClientSecret"] = "unrelated-oidc-secret",
            ["Authentik:Token"] = token, ["Authentik:GroupId"] = group, ["Authentik:SubjectMode"] = mode
        }).Build());

    private static object User(string username = "alice", string uid = "ActualOAuthSubject",
        string type = "internal", bool active = true, string group = Group) => new
    {
        username, uid, type, is_active = active, groups = new[] { Other, group },
        name = "Alice Example", pk = 123, uuid = Other.ToUpperInvariant(),
        email = "private@example.test", attributes = new { sub = "not-a-subject" }
    };

    private static HttpResponseMessage Page(int next, params object[] results) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(new { pagination = new { next }, results }) };

    private static ClaimsPrincipal Admin() => new(new ClaimsIdentity([
        new("iss", Authority), new("sub", "ActualOAuthSubject"), new(ClaimTypes.Name, "alice"),
        new("name", "Alice Example"), new("email", "private@example.test")
    ], "test"));

    private static MemberDirectory Roster(EndpointHost host, AuthentikDirectory source) =>
        new(host.Services.GetRequiredService<IMongoClient>(), new ConfigurationBuilder().Build(),
            source, NullLogger<MemberDirectory>.Instance);

    [Theory]
    [InlineData("unavailable")]
    [InlineData("wrong-mode")]
    [InlineData("different-case")]
    [InlineData("empty")]
    [InlineData("ok")]
    public async Task ConfiguredRosterAlwaysIncludesTheCurrentAdminAndNeverUsesHistoricalUsers(string scenario)
    {
        using var host = new EndpointHost();
        using var transport = new Stub(_ => scenario switch
        {
            "unavailable" => new(HttpStatusCode.Forbidden),
            "wrong-mode" => Page(0, User(uid: "unexpected"), User("bob", "bob-subject")),
            "different-case" => Page(0, User("Alice", "unexpected"), User("bob", "bob-subject")),
            "empty" => Page(0),
            _ => Page(0, User(), User("bob", "bob-subject"))
        });
        var directory = Roster(host, Directory(transport));
        await directory.Remember(Admin(), default);
        var roster = await directory.Read(Admin(), default);
        Assert.Equal("authentik", roster.Source);
        Assert.Equal(MemberKey.For(Authority, "ActualOAuthSubject"), roster.Self.Id);
        Assert.Equal(roster.Self, roster.Members[0]);
        Assert.Equal(scenario == "ok", roster.Warning == null);
        if (scenario == "ok")
            Assert.Equal(MemberKey.For(Authority, "bob-subject"), Assert.Single(roster.Members.Skip(1)).Id);
        else
            Assert.Single(roster.Members);
        Assert.DoesNotContain(host.Logins.Invocations, call => call.Method.Name is "FindAsync" or "ReplaceOneAsync");
    }

    [Fact]
    public async Task OnlyTheCurrentAdminTriggersGuidanceButOneOtherVisibleMemberIsEnough()
    {
        using var host = new EndpointHost();
        var visible = User();
        using var transport = new Stub(_ => Page(0, visible));
        var directory = Roster(host, Directory(transport));
        var first = await directory.Read(Admin(), default);
        Assert.Equal(first.Self, Assert.Single(first.Members));
        Assert.Contains("only your account", first.Warning);
        Assert.Contains("Can view user", first.Warning);
        Assert.DoesNotContain(Token, first.Warning);
        Assert.DoesNotContain(Group, first.Warning);

        // The admin can be outside the configured group. A refresh picks up grants immediately.
        visible = User("bob", "bob-subject");
        var refreshed = await directory.Read(Admin(), default);
        Assert.Null(refreshed.Warning);
        Assert.Equal(["alice", "bob"], refreshed.Members.Select(member => member.Login));
        Assert.Equal(2, transport.Calls);
    }

    [Fact]
    public async Task LocalRosterUpsertsTheSignedInIdentityAndToleratesAnUnavailableDatabase()
    {
        using var host = new EndpointHost();
        using var transport = new Stub(_ => throw new InvalidOperationException());
        var directory = Roster(host, Directory(transport, token: "", group: ""));
        host.Logins.SetupSequence(collection => collection.ReplaceOneAsync(It.IsAny<FilterDefinition<MemberLogin>>(),
                It.IsAny<MemberLogin>(), It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null))
            .ThrowsAsync(new TimeoutException());
        await directory.Remember(Admin(), default);
        await directory.Remember(Admin(), default);
        var writes = host.Logins.Invocations.Where(call => call.Method.Name == "ReplaceOneAsync").ToArray();
        Assert.Equal(2, writes.Length);
        var id = MemberKey.For(Authority, "ActualOAuthSubject");
        Assert.Equal(id, ((FilterDefinition<MemberLogin>)writes[0].Arguments[0])
            .Render(EndpointHost.RenderArgs(host.Logins))["_id"].AsString);
        Assert.Equal(new MemberLogin(id, Authority, "alice", "Alice Example"), writes[0].Arguments[1]);
        Assert.True(((ReplaceOptions)writes[0].Arguments[2]).IsUpsert);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task RequestsOnlyConfiguredGroupAndRechecksMembershipOnEveryPage()
    {
        using var transport = new Stub(page => page == 1
            ? Page(2, User(), User("disabled", active: false), User("service", type: "service_account"),
                User("bot", type: "internal_service_account"), User("outsider", group: Other))
            : Page(0, User("bob", "a-different-subject", "external"), User("other", type: "unknown")));
        var entries = await Directory(transport).Read(default);
        Assert.Equal(2, transport.Calls);
        Assert.Equal([new AuthentikDirectory.Entry("ActualOAuthSubject", "alice", "Alice Example"),
            new AuthentikDirectory.Entry("a-different-subject", "bob", "Alice Example")], entries);
        var json = JsonSerializer.Serialize(entries);
        Assert.DoesNotContain("private@example.test", json);
        Assert.DoesNotContain("not-a-subject", json);
    }

    [Theory]
    [InlineData("", "ActualOAuthSubject")]
    [InlineData("hashed_user_id", "ActualOAuthSubject")]
    [InlineData("user_id", "123")]
    [InlineData("user_uuid", Other)]
    public async Task MatchesTheConfiguredAuthentikSubjectMode(string mode, string expected)
    {
        using var transport = new Stub(_ => Page(0, User()));
        var member = Assert.Single(await Directory(transport, mode).Read(default));
        Assert.Equal(expected, member.Subject);
    }

    [Fact]
    public async Task AnEmptyGroupIsDifferentFromAnUnavailableDirectory()
    {
        using var transport = new Stub(_ => Page(0));
        Assert.Empty(await Directory(transport).Read(default));
        Assert.False(Directory(transport, "  ", " ", "").Configured);
        Assert.True(Directory(transport, group: "").Configured);
        Assert.True(Directory(transport, token: "").Configured);
        Assert.True(Directory(transport, "user_id", "", "").Configured);
    }

    [Theory]
    [InlineData("", Group, Token, "")]
    [InlineData("http://auth.test", Group, Token, "")]
    [InlineData("https://user@auth.test/path", Group, Token, "")]
    [InlineData("https://auth.test/path?x=1", Group, Token, "")]
    [InlineData(Authority, "", Token, "")]
    [InlineData(Authority, "members", Token, "")]
    [InlineData(Authority, Group, "", "")]
    [InlineData(Authority, Group, "invalid\r\ntoken", "")]
    [InlineData(Authority, Group, Token, "user_username")]
    [InlineData(Authority, Group, Token, "user_email")]
    public async Task UnusableSettingsStopBeforeSendingCredentials(string authority, string group, string token, string mode)
    {
        using var transport = new Stub(_ => Page(0));
        await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() =>
            Directory(transport, mode, group, token, authority).Read(default));
        Assert.Equal(0, transport.Calls);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"pagination":{"next":0},"results":null}""")]
    [InlineData("""{"pagination":{"next":0},"results":[null]}""")]
    [InlineData("""{"pagination":{"next":1},"results":[]}""")]
    [InlineData("""{"pagination":{"next":0,"count":2},"results":[]}""")]
    [InlineData("""{"pagination":{"next":"https://elsewhere.test/secret"},"results":[]}""")]
    [InlineData("""{"pagination":{"next":0,"next":2},"results":[]}""")]
    public async Task MalformedPagesNeverBecomeAnEmptyDirectoryOrAnotherRequest(string json)
    {
        using var transport = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(transport).Read(default));
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task RejectsASecondPageThatWouldProduceAmbiguousOrPartialResults()
    {
        foreach (var user in new[] { User("duplicate"), User("alice", "different-id"),
            User("missing", ""), User("bad", group: "invalid") })
        {
            using var transport = new Stub(page => page == 1 ? Page(2, User()) : Page(0, user));
            await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(transport).Read(default));
            Assert.Equal(2, transport.Calls);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ErrorsAndRedirectsNeverExposeSensitiveDataOrReturnPartialResults(HttpStatusCode status)
    {
        using var transport = new Stub(page => page == 1 ? Page(2, User()) : new HttpResponseMessage(status)
        {
            Headers = { Location = new Uri("https://elsewhere.test/secret") },
            Content = new StringContent($"secret {Token}")
        });
        var error = await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(transport).Read(default));
        Assert.Equal(2, transport.Calls);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.DoesNotContain(Token, error.ToString());
        if (status == HttpStatusCode.Unauthorized) Assert.Contains("API Token", error.Message);
        if (status == HttpStatusCode.Forbidden) Assert.Contains("Can view user", error.Message);
    }

    [Fact]
    public async Task CapsResponseBytesAndPageCount()
    {
        using var large = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]) });
        await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(large).Read(default));
        using var endless = new Stub(page => Page(page + 1, User("user" + page, "id" + page)));
        await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(endless).Read(default));
        Assert.Equal(100, endless.Calls);
    }

    [Fact]
    public async Task ProviderTimeoutIsRecoverableAndCallerCancellationPropagates()
    {
        using var timeout = new Stub(_ => throw new TaskCanceledException("private timeout details"));
        var failure = await Assert.ThrowsAsync<AuthentikDirectory.DirectoryException>(() => Directory(timeout).Read(default));
        Assert.DoesNotContain("private timeout details", failure.ToString());
        using var caller = new CancellationTokenSource();
        using var cancelled = new Stub(_ =>
        {
            caller.Cancel();
            throw new OperationCanceledException(caller.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Directory(cancelled).Read(caller.Token));
    }

    private sealed class Stub(Func<int, HttpResponseMessage> response) : HttpMessageHandler, IHttpClientFactory
    {
        internal int Calls { get; private set; }
        private int _page;
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("authentik", name);
            _page = 0;
            return new(this, false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.Equal("https://auth.test:8443/api/v3/core/users/", uri.GetLeftPart(UriPartial.Path));
            Assert.DoesNotContain(Token, uri.AbsoluteUri);
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal(Group, query["groups_by_pk"].ToString());
            Assert.Equal("true", query["is_active"].ToString());
            Assert.Collection(query["type"], value => Assert.Equal("internal", value), value => Assert.Equal("external", value));
            Assert.Equal("false", query["include_groups"].ToString());
            Assert.Equal("false", query["include_roles"].ToString());
            Assert.Equal("pk", query["ordering"].ToString());
            Assert.Equal("100", query["page_size"].ToString());
            _page++;
            Assert.Equal(_page.ToString(), query["page"].ToString());
            return Task.FromResult(response(_page));
        }
    }
}
