using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using NerdHub.Services;

namespace NerdHub.Authentication;

public static class Access
{
    public const string Admin = "Admin";
    public const string Member = "Member";
    public const string MemberOrBot = "MemberOrBot";
    public const string AdminOrBot = "AdminOrBot";
    public const string BotScheme = "DiscordBot";
    public const string OidcScheme = "NerdHubOidc";
    public const string CsrfHeader = "X-CSRF-TOKEN";

    public static bool AddNerdHubAccess(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var authority = configuration["Auth:Authority"];
        var clientId = configuration["Auth:ClientId"];
        var clientSecret = configuration["Auth:ClientSecret"];
        var adminSubject = configuration["Auth:AdminSubject"];
        var adminGroup = configuration["Auth:AdminGroup"];
        var oidcEnabled = !string.IsNullOrWhiteSpace(authority) &&
            !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
        if (!oidcEnabled && new[] { authority, clientId, clientSecret }.Any(value => !string.IsNullOrWhiteSpace(value)))
            throw new InvalidOperationException("Configure Auth:Authority, Auth:ClientId and Auth:ClientSecret together or leave all three blank.");
        var avatarEndpoint = oidcEnabled && configuration.GetValue<bool>("Auth:ImportAuthentikAvatar")
            ? AuthentikAvatar.Endpoint(authority)
                ?? throw new InvalidOperationException("Authentik avatar import requires an HTTPS Authentik OIDC authority.")
            : null;

        var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "NerdHub.Session";
                options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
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
                // An idle tab polls for expiry, catalog changes and live job or bracket status.
                // Checking whether a session has expired must not keep it alive indefinitely.
                options.Events.OnCheckSlidingExpiration = context =>
                {
                    var request = context.Request;
                    var path = request.Path;
                    if (HttpMethods.IsGet(request.Method) && (
                        path.StartsWithSegments("/api/session") ||
                        path.StartsWithSegments("/api/catalog/revision") ||
                        path.StartsWithSegments("/api/platforms") ||
                        path.StartsWithSegments("/api/scheduled-tasks") ||
                        path.StartsWithSegments("/api/update-jobs") ||
                        path.StartsWithSegments("/api/brackets") && request.Headers.IfNoneMatch.Count > 0))
                        context.ShouldRenew = false;
                    return Task.CompletedTask;
                };
                // Opaque, non-credential scope for browser drafts. Cookie renewal retains it.
                options.Events.OnSigningIn = async context =>
                {
                    context.Properties.Items["sessionId"] = Guid.NewGuid().ToString("N");
                    // Authentik file prompts may contain an entire data URI. Never
                    // carry those bytes in the browser authentication cookie.
                    if (context.Principal == null) return;
                    FilterPictures(context.Principal);
                    if (oidcEnabled && !string.IsNullOrWhiteSpace(context.Principal.FindFirstValue("sub")))
                        await context.HttpContext.RequestServices.GetRequiredService<MemberDirectory>()
                            .Remember(context.Principal, context.HttpContext.RequestAborted);
                };
                options.Events.OnValidatePrincipal = context =>
                {
                    if (!oidcEnabled || string.IsNullOrWhiteSpace(context.Principal?.FindFirstValue("sub")))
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
                if (avatarEndpoint != null)
                {
                    options.Scope.Add(AuthentikAvatar.Scope);
                    options.SaveTokens = true;
                    options.Events.OnTicketReceived = async context =>
                    {
                        var accessToken = context.Properties?.GetTokenValue("access_token");
                        // Only the sign-in request needs the token. Keep credentials out of the session cookie.
                        context.Properties?.StoreTokens([]);
                        if (context.Principal == null || string.IsNullOrWhiteSpace(context.Principal.FindFirstValue("sub"))
                            || string.IsNullOrWhiteSpace(accessToken)) return;
                        var avatars = context.HttpContext.RequestServices.GetRequiredService<AuthentikAvatar>();
                        if (await avatars.Import(context.Principal, avatarEndpoint, accessToken, context.HttpContext.RequestAborted))
                            context.Properties?.SetString(AuthentikAvatar.SessionKey, "true");
                    };
                }
                options.Events.OnAccessDenied = context =>
                {
                    context.HandleResponse();
                    context.Response.Redirect(ReturnPath(context.Properties?.RedirectUri));
                    return Task.CompletedTask;
                };
                options.TokenValidationParameters.NameClaimType = "preferred_username";
            });
        }

        // Open access applies to browsers only. A supplied bot token still needs to be valid.
        bool OpenBrowser(AuthorizationHandlerContext context) =>
            !oidcEnabled && context.Resource is HttpContext http && !http.Request.Headers.ContainsKey("Authorization");

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Member, policy => policy.RequireAssertion(context =>
                OpenBrowser(context) || context.User.Identity?.IsAuthenticated == true))
            .AddPolicy(Admin, policy => policy.RequireAssertion(context =>
                OpenBrowser(context) || IsAdmin(context.User, adminSubject, adminGroup)))
            .AddPolicy(MemberOrBot, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, BotScheme)
                .RequireAssertion(context => OpenBrowser(context) || context.User.Identity?.IsAuthenticated == true))
            .AddPolicy(AdminOrBot, policy => policy
                .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, BotScheme)
                .RequireAssertion(context => OpenBrowser(context) ||
                    IsAdmin(context.User, adminSubject, adminGroup) || IsBot(context.User)));

        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = CsrfHeader;
            options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() || !oidcEnabled
                ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        });
        return oidcEnabled;
    }

    public static void MapNerdHubSession(this WebApplication app, bool oidcEnabled)
    {
        var adminSubject = app.Configuration["Auth:AdminSubject"];
        var adminGroup = app.Configuration["Auth:AdminGroup"];
        var importAvatar = oidcEnabled && app.Configuration.GetValue<bool>("Auth:ImportAuthentikAvatar");
        app.MapGet("/api/session", async (HttpContext http, IAntiforgery antiforgery) =>
        {
            var user = http.User;
            var authentication = await http.AuthenticateAsync();
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                loginEnabled = oidcEnabled,
                sessionId = authentication.Properties?.GetString("sessionId"),
                csrfToken = !oidcEnabled || user.Identity?.IsAuthenticated is true
                    ? antiforgery.GetAndStoreTokens(http).RequestToken : null,
                communityLinks = new
                {
                    calendar = CommunityLink(app.Configuration["Community:Calendar"]),
                    fileShare = CommunityLink(app.Configuration["Community:FileShare"]),
                    knowledgeBase = CommunityLink(app.Configuration["Community:KnowledgeBase"])
                },
                user = user.Identity?.IsAuthenticated is true ? new
                {
                    username = user.Identity.Name ?? user.FindFirstValue("sub") ?? "",
                    email = user.FindFirstValue("email"),
                    firstName = user.FindFirstValue("given_name"),
                    lastName = user.FindFirstValue("family_name"),
                    avatar = importAvatar && authentication.Properties?.GetString(AuthentikAvatar.SessionKey) == "true"
                        ? AuthentikAvatar.ImagePath : ProfileUrl(user.FindFirstValue("picture")),
                    profileSettingsUrl = ProfileUrl(app.Configuration["Auth:ProfileSettingsUrl"]),
                    isAdmin = IsAdmin(user, adminSubject, adminGroup)
                } : null
            });
        });

        if (!oidcEnabled) return;

        if (importAvatar)
            app.MapGet(AuthentikAvatar.ImagePath, async (HttpContext http, AuthentikAvatar avatars) =>
            {
                var session = await http.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                if (session.Principal == null || session.Properties?.GetString(AuthentikAvatar.SessionKey) != "true")
                    return Results.NotFound();
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.XContentTypeOptions = "nosniff";
                var image = await avatars.Read(session.Principal, http.RequestAborted);
                return image == null ? Results.NotFound() : Results.Bytes(image, "image/webp");
            }).RequireAuthorization().ExcludeFromDescription();

        app.MapGet("/api/session/login", (string? returnUrl) =>
            Results.Challenge(new AuthenticationProperties { RedirectUri = ReturnPath(returnUrl) }, [OidcScheme]));

        app.MapPost("/api/session/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        }).RequireAuthorization();
    }

    internal static string ReturnPath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != '/' || value.Length > 4096 || value.Any(c => c < '!' || c > '~') ||
            !RedirectHttpResult.IsLocalUrl(value) || value.Contains('\\')) return "/";
        // Match real browser routes only. Never send a member to an API endpoint,
        // another login challenge or a path interpreted differently after decoding.
        var path = value.Split('?', '#')[0];
        if (path is "/" or "/games" or "/games/add" or "/quotes" or "/wishlists" or "/profile" or "/admin" or "/game-night" or "/brackets")
            return value;
        // Both detail routes accept MongoDB IDs. Only games also support
        // numeric Steam app IDs, with the same bounds as the detail loader.
        if (path.Split('/') is not ["", "games" or "brackets", var id]) return "/";
        if (id.Length == 24 && id.All(char.IsAsciiHexDigit)) return value;
        return path.StartsWith("/games/", StringComparison.Ordinal) && id.All(char.IsAsciiDigit) &&
            int.TryParse(id, out var appId) && appId > 0 ? value : "/";
    }

    internal static string? ProfileUrl(string? value) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString() &&
        uri.AbsoluteUri.Length <= 2048 ? uri.AbsoluteUri : null;

    internal static void FilterPictures(ClaimsPrincipal principal)
    {
        var kept = false;
        foreach (var identity in principal.Identities)
        {
            foreach (var picture in identity.FindAll("picture").ToArray())
            {
                if (kept || ProfileUrl(picture.Value) == null) identity.RemoveClaim(picture);
                else kept = true;
            }
        }
    }

    private static string? CommunityLink(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri.AbsoluteUri : null;

    // Use the same trusted-network exception as the member-only routes.
    public static async Task<bool> CanReadOwners(this HttpContext http) =>
        (await http.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(http.User, http, Member)).Succeeded;

    public static bool IsBot(ClaimsPrincipal user) =>
        user.Identities.Any(identity => identity.IsAuthenticated && identity.AuthenticationType == BotScheme);

    public static bool IsAdmin(ClaimsPrincipal user, string? subject, string? group = null) =>
        user.Identities.Any(identity =>
            identity.IsAuthenticated && identity.AuthenticationType != BotScheme &&
            ((!string.IsNullOrWhiteSpace(subject) &&
                string.Equals(identity.FindFirst("sub")?.Value, subject, StringComparison.Ordinal)) ||
             (!string.IsNullOrWhiteSpace(group) && identity.HasClaim("groups", group))));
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
