using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NerdHub.Tests.Endpoints;

public class SessionLifetimeTests
{
    [Theory]
    [InlineData("/api/session", false)]
    [InlineData("/api/catalog/revision", false)]
    [InlineData("/api/platforms", false)]
    [InlineData("/api/scheduled-tasks", false)]
    [InlineData("/api/update-jobs?limit=100", false)]
    [InlineData("/api/brackets", false)]
    [InlineData("/api/catalog/owners", true)]
    public async Task BackgroundReadsDoNotRenewAnIdleSessionButUserActionsStillCan(string path, bool renew)
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Admin, csrf: false);
        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var prefix = options.Cookie.Name + "=";
        var original = client.DefaultRequestHeaders.GetValues("Cookie").Single();
        var ticket = options.TicketDataFormat.Unprotect(original[prefix.Length..])!;
        // A valid cookie past the halfway point normally gets renewed on each successful read.
        ticket.Properties.IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-40);
        ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(20);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", prefix + options.TicketDataFormat.Protect(ticket));

        if (path == "/api/brackets") client.DefaultRequestHeaders.IfNoneMatch.ParseAdd("\"fixture\"");
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        var reissued = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(cookie => cookie.StartsWith(prefix, StringComparison.Ordinal));
        Assert.Equal(renew, reissued);
    }
}
