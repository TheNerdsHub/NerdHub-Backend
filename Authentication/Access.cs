using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace NerdHub.Authentication;

public static class Access
{
    public const string Admin = "Admin";
    public const string MemberOrBot = "MemberOrBot";
    public const string AdminOrBot = "AdminOrBot";
    public const string BotScheme = "DiscordBot";
    public const string OidcScheme = "NerdHubOidc";
    public const string CsrfHeader = "X-CSRF-TOKEN";

    public static void AddNerdHubAccess(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var authority = configuration["Auth:Authority"];
        var clientId = configuration["Auth:ClientId"];
        var clientSecret = configuration["Auth:ClientSecret"];
        var adminSubject = configuration["Auth:AdminSubject"];
        var oidcEnabled = !string.IsNullOrWhiteSpace(authority) &&
            !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
        var localAdmin = new LocalAdmin(oidcEnabled ? null : configuration["Auth:LocalAdminPasswordSha256"],
            !oidcEnabled && configuration.GetValue<bool>("Auth:LocalAdminAllowLanHttp"));
        builder.Services.AddSingleton(localAdmin);
        localAdmin.AddRateLimiter(builder.Services);

        var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "NerdHub.Session";
                options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() || localAdmin.AllowLanHttp
                    ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                options.Events.OnValidatePrincipal = context =>
                {
                    if (LocalAdmin.IsLocal(context.Principal) && !localAdmin.IsSessionValid(context))
                        context.RejectPrincipal();
                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, DiscordBotAuthenticationHandler>(BotScheme, _ => { });

        if (oidcEnabled)
        {
            authentication.AddOpenIdConnect(OidcScheme, options =>
            {
                options.Authority = authority;
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.ResponseType = "code";
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.Scope.Add("email");
                options.TokenValidationParameters.NameClaimType = "preferred_username";
            });
        }

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Admin, policy => policy.RequireAuthenticatedUser()
                .RequireAssertion(context => IsAdmin(context.User, adminSubject)))
            .AddPolicy(MemberOrBot, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, BotScheme)
                .RequireAuthenticatedUser())
            .AddPolicy(AdminOrBot, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, BotScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => IsAdmin(context.User, adminSubject) || IsBot(context.User)));

        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = CsrfHeader;
            options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() || localAdmin.Enabled
                ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        });
    }

    public static void MapNerdHubSession(this WebApplication app)
    {
        app.MapGet("/api/session", async (HttpContext http, IAntiforgery antiforgery,
            IAuthenticationSchemeProvider schemes, LocalAdmin localAdmin) =>
        {
            var user = http.User;
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                loginEnabled = localAdmin.CanSignIn(http.Request) ||
                    await schemes.GetSchemeAsync(OidcScheme) is not null,
                csrfToken = user.Identity?.IsAuthenticated is true ? antiforgery.GetAndStoreTokens(http).RequestToken : null,
                communityLinks = new
                {
                    calendar = CommunityLink(app.Configuration["Community:Calendar"]),
                    fileShare = CommunityLink(app.Configuration["Community:FileShare"]),
                    knowledgeBase = CommunityLink(app.Configuration["Community:KnowledgeBase"]),
                    bracketMaker = CommunityLink(app.Configuration["Community:BracketMaker"])
                },
                user = user.Identity?.IsAuthenticated is true ? new
                {
                    username = user.Identity.Name ?? user.FindFirstValue("sub") ?? "",
                    email = user.FindFirstValue("email"),
                    firstName = user.FindFirstValue("given_name"),
                    lastName = user.FindFirstValue("family_name"),
                    avatar = user.FindFirstValue("picture"),
                    isAdmin = IsAdmin(user, app.Configuration["Auth:AdminSubject"])
                } : null
            });
        });

        app.MapGet("/api/session/login", async (HttpContext http, IAntiforgery antiforgery,
            IAuthenticationSchemeProvider schemes, LocalAdmin localAdmin) =>
        {
            if (await schemes.GetSchemeAsync(OidcScheme) is not null)
                return Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OidcScheme]);
            return localAdmin.CanSignIn(http.Request) ? LocalAdmin.LoginForm(http, antiforgery) : Results.NotFound();
        });
        app.MapPost("/api/session/login", (HttpContext http, IAntiforgery antiforgery, LocalAdmin localAdmin) =>
            localAdmin.SignIn(http, antiforgery)).RequireRateLimiting(LocalAdmin.RateLimitPolicy);

        app.MapPost("/api/session/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        }).RequireAuthorization();
    }

    private static string? CommunityLink(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri.AbsoluteUri : null;

    public static bool IsBot(ClaimsPrincipal user) =>
        user.Identities.Any(identity => identity.IsAuthenticated && identity.AuthenticationType == BotScheme);

    public static bool IsAdmin(ClaimsPrincipal user, string? subject) =>
        LocalAdmin.IsLocal(user) ||
        (!string.IsNullOrWhiteSpace(subject) && user.Identities.Any(identity =>
            identity.IsAuthenticated && identity.AuthenticationType != BotScheme &&
            string.Equals(identity.FindFirst("sub")?.Value, subject, StringComparison.Ordinal)));
}

public sealed class DiscordBotAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var expected = configuration["Auth:DiscordApiToken"];
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(expected) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        var supplied = header["Bearer ".Length..];
        var matches = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
        if (!matches) return Task.FromResult(AuthenticateResult.Fail("Invalid Discord API credential."));

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "NerdHub Discord")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
