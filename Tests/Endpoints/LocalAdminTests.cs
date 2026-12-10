using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NerdHub.Authentication;

namespace NerdHub.Tests.Endpoints;

public sealed class LocalAdminTests
{
    private const string LoginPath = "/api/session/login";
    private static readonly string Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static readonly string PasswordHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Password)));

    [Theory]
    [InlineData("http://localhost", false, true)]
    [InlineData("http://10.69.1.105", true, false)]
    [InlineData("https://10.69.1.105", true, true)]
    public async Task LocalLoginGrantsAdminAccessWithTheExistingCsrfPolicy(
        string address, bool allowLanHttp, bool secureCookie)
    {
        using var host = new EndpointHost();
        using var app = LocalAdminApp(host, allowLanHttp, "10.69.1.50");
        using var client = CreateClient(app, address);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.True(session.GetProperty("loginEnabled").GetBoolean());

        using var unprotected = await client.PostAsync(LoginPath, LoginBody(Password, ""));
        Assert.Equal(HttpStatusCode.BadRequest, unprotected.StatusCode);
        var (formToken, formCookie) = await ReadLoginForm(client);
        client.DefaultRequestHeaders.Add("Cookie", formCookie);
        using var wrongPassword = await client.PostAsync(LoginPath, LoginBody(new string('0', 64), formToken));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);

        using var login = await client.PostAsync(LoginPath, LoginBody(Password, formToken));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/admin", login.Headers.Location?.OriginalString);
        var authCookie = login.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith("NerdHub.Session="));
        Assert.Equal(secureCookie, authCookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("; httponly", authCookie, StringComparison.OrdinalIgnoreCase);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"{formCookie}; {authCookie.Split(';')[0]}");

        session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.True(session.GetProperty("user").GetProperty("isAdmin").GetBoolean());
        using var missingCsrf = await client.PostAsJsonAsync("/api/update-jobs", new { kind = "prices" });
        Assert.Equal(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
        client.DefaultRequestHeaders.Add(Access.CsrfHeader, session.GetProperty("csrfToken").GetString());
        using var allowed = await client.PostAsJsonAsync("/api/update-jobs", new { kind = "prices" });
        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);

        using var logout = await client.PostAsync("/api/session/logout", null);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        var deletion = Assert.Single(logout.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("NerdHub.Session=;"));
        Assert.Equal(secureCookie, deletion.Contains("; secure", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, "10.69.1.105", "10.69.1.50")]
    [InlineData(true, "192.0.2.10", "10.69.1.50")]
    [InlineData(true, "10.69.1.105", "192.0.2.50")]
    public async Task PlainHttpRequiresOptInAndPrivateAddresses(bool allowLanHttp, string hostAddress, string remoteAddress)
    {
        using var host = new EndpointHost();
        using var app = LocalAdminApp(host, allowLanHttp, remoteAddress);
        using var client = CreateClient(app, $"http://{hostAddress}");
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.False(session.GetProperty("loginEnabled").GetBoolean());
        using var form = await client.GetAsync(LoginPath);
        Assert.Equal(HttpStatusCode.NotFound, form.StatusCode);
        using var login = await client.PostAsync(LoginPath, LoginBody(Password, ""));
        Assert.Equal(HttpStatusCode.NotFound, login.StatusCode);
    }

    [Fact]
    public async Task ConfiguringOidcDisablesLocalLogin()
    {
        using var host = new EndpointHost();
        using var app = host.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Auth:LocalAdminPasswordSha256", PasswordHash);
            builder.UseSetting("Auth:LocalAdminAllowLanHttp", "true");
            builder.UseSetting("Auth:Authority", "https://oidc.example.test");
            builder.UseSetting("Auth:ClientId", "client");
            builder.UseSetting("Auth:ClientSecret", "test-secret");
        });
        using var client = CreateClient(app, "https://localhost");
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.True(session.GetProperty("loginEnabled").GetBoolean());
        using var login = await client.PostAsync(LoginPath, LoginBody(Password, ""));
        Assert.Equal(HttpStatusCode.NotFound, login.StatusCode);
    }

    [Fact]
    public async Task ReplacingThePasswordRevokesExistingLocalSessions()
    {
        using var host = new EndpointHost();
        using var app = LocalAdminApp(host);
        using var client = CreateClient(app, "https://localhost");
        var (formToken, formCookie) = await ReadLoginForm(client);
        client.DefaultRequestHeaders.Add("Cookie", formCookie);
        using var login = await client.PostAsync(LoginPath, LoginBody(Password, formToken));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var authCookie = login.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith("NerdHub.Session="));
        var dataProtection = app.Services.GetRequiredService<IDataProtectionProvider>();

        using var replacement = host.WithWebHostBuilder(builder => builder
            .UseSetting("Auth:LocalAdminPasswordSha256", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))
            .ConfigureTestServices(services => services.AddSingleton(dataProtection)));
        using var revoked = CreateClient(replacement, "https://localhost");
        revoked.DefaultRequestHeaders.Add("Cookie", authCookie.Split(';')[0]);
        var session = await revoked.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.Equal(JsonValueKind.Null, session.GetProperty("user").ValueKind);
    }

    [Fact]
    public async Task LocalPasswordAttemptsAreRateLimited()
    {
        using var host = new EndpointHost();
        using var app = LocalAdminApp(host);
        using var client = CreateClient(app, "https://localhost");
        var (formToken, formCookie) = await ReadLoginForm(client);
        client.DefaultRequestHeaders.Add("Cookie", formCookie);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var response = await client.PostAsync(LoginPath, LoginBody(new string('0', 64), formToken));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var limited = await client.PostAsync(LoginPath, LoginBody(new string('0', 64), formToken));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    private static WebApplicationFactory<Program> LocalAdminApp(EndpointHost host, bool allowLanHttp = false,
        string remoteAddress = "127.0.0.1") =>
        host.WithWebHostBuilder(builder => builder.UseEnvironment("Production")
            .UseSetting("Auth:LocalAdminPasswordSha256", PasswordHash)
            .UseSetting("Auth:LocalAdminAllowLanHttp", allowLanHttp.ToString())
            .ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter>(new RemoteAddressFilter(IPAddress.Parse(remoteAddress)))));

    private sealed class RemoteAddressFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuePipeline) =>
            {
                context.Connection.RemoteIpAddress = address;
                await continuePipeline(context);
            });
            next(app);
        };
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> app, string address) =>
        app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(address),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

    private static FormUrlEncodedContent LoginBody(string password, string token) =>
        new(new Dictionary<string, string> { ["password"] = password, ["__RequestVerificationToken"] = token });

    private static async Task<(string Token, string Cookie)> ReadLoginForm(HttpClient client)
    {
        using var form = await client.GetAsync(LoginPath);
        form.EnsureSuccessStatusCode();
        Assert.True(form.Headers.CacheControl?.NoStore);
        var html = await form.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return (WebUtility.HtmlDecode(token), form.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }
}
