using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;

namespace NerdHub.Authentication;

internal sealed class LocalAdmin
{
    internal const string RateLimitPolicy = "local-admin-login";
    private const string IdentityType = "NerdHubLocalAdmin";
    private const string StampClaim = "nerdhub_local_admin_stamp";
    private static readonly IPNetwork[] PrivateNetworks =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
            IPNetwork.Parse("fc00::/7")];
    private readonly byte[]? _passwordHash;
    private readonly string? _sessionStamp;

    public LocalAdmin(string? passwordHash, bool allowLanHttp)
    {
        if (string.IsNullOrWhiteSpace(passwordHash)) return;
        if (passwordHash.Length != 64 || !passwordHash.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Auth:LocalAdminPasswordSha256 must contain 64 hexadecimal characters.");

        _passwordHash = Convert.FromHexString(passwordHash);
        _sessionStamp = Convert.ToHexString(SHA256.HashData(_passwordHash));
        AllowLanHttp = allowLanHttp;
    }

    public bool Enabled => _passwordHash is not null;
    public bool AllowLanHttp { get; }

    public bool CanSignIn(HttpRequest request)
    {
        if (!Enabled) return false;
        if (request.IsHttps || string.Equals(request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(request.Host.Host.Trim('[', ']'), out var address)) return false;
        return IPAddress.IsLoopback(address) ||
            (AllowLanHttp && IsPrivate(address) && IsPrivate(request.HttpContext.Connection.RemoteIpAddress));
    }

    private static bool IsPrivate(IPAddress? address)
    {
        if (address is null) return false;
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return PrivateNetworks.Any(network => network.Contains(normalized));
    }

    public static bool IsLocal(ClaimsPrincipal? principal) =>
        principal?.Identities.Any(identity => identity.IsAuthenticated && identity.AuthenticationType == IdentityType) is true;

    public bool IsSessionValid(CookieValidatePrincipalContext context) =>
        CanSignIn(context.Request) &&
        string.Equals(context.Principal?.FindFirstValue(StampClaim), _sessionStamp, StringComparison.Ordinal);

    public void AddRateLimiter(IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy(RateLimitPolicy, context => CanSignIn(context.Request)
            ? RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "", _ => new()
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            })
            : RateLimitPartition.GetNoLimiter(""));
    });

    public async Task<IResult> SignIn(HttpContext http, IAntiforgery antiforgery)
    {
        if (_passwordHash is null || !CanSignIn(http.Request)) return Results.NotFound();
        if (!http.Request.HasFormContentType) return Results.BadRequest();

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 4096;
        if (!await antiforgery.IsRequestValidAsync(http)) return Results.BadRequest();

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var password = form["password"].ToString();
        if (password.Length != 64 || !CryptographicOperations.FixedTimeEquals(_passwordHash,
                SHA256.HashData(Encoding.UTF8.GetBytes(password))))
            return LoginForm(http, antiforgery, invalidPassword: true);

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "Local administrator"), new Claim(StampClaim, _sessionStamp!)], IdentityType);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8), AllowRefresh = false });
        return Results.Redirect("/admin");
    }

    public static IResult LoginForm(HttpContext http, IAntiforgery antiforgery, bool invalidPassword = false)
    {
        var tokens = antiforgery.GetAndStoreTokens(http);
        var field = HtmlEncoder.Default.Encode(tokens.FormFieldName);
        var token = HtmlEncoder.Default.Encode(tokens.RequestToken!);
        var message = invalidPassword ? """<p role="alert">Incorrect local admin password.</p>""" : "";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

        return Results.Content($$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Local admin sign-in · NerdHub</title>
              <style>
                :root { color-scheme: light dark; font: 1rem system-ui, sans-serif; }
                main { max-width: 26rem; margin: 12vh auto; padding: 1rem; }
                form { display: grid; gap: .75rem; }
                input, button { font: inherit; padding: .65rem; }
                button { justify-self: start; }
              </style>
            </head>
            <body>
              <main>
                <h1>Local admin sign-in</h1>
                {{message}}
                <form method="post" action="/api/session/login">
                  <input type="hidden" name="{{field}}" value="{{token}}">
                  <label for="password">Local admin password</label>
                  <input id="password" name="password" type="password" autocomplete="current-password" required>
                  <button type="submit">Sign in</button>
                </form>
              </main>
            </body>
            </html>
            """, "text/html; charset=utf-8", statusCode: invalidPassword ? 401 : 200);
    }
}
