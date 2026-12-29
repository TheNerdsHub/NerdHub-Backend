using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NerdHub.Authentication;
using NerdHub.Services;
using SkiaSharp;

namespace NerdHub.Tests.Endpoints;

public sealed class ProfilePictureTests
{
    [Fact]
    public void AuthentikUploadIsValidatedAndResizedToWebp()
    {
        using var source = new SKBitmap(512, 256);
        using var png = source.Encode(SKEncodedImageFormat.Png, 100);
        var data = Convert.ToBase64String(png.ToArray());
        var encoded = AuthentikAvatar.Encode("data:image/png;base64," + data, default);
        Assert.NotNull(encoded);
        using var codec = SKCodec.Create(new MemoryStream(encoded));
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(256, codec.Info.Width);
        Assert.Equal(128, codec.Info.Height);
        Assert.Null(AuthentikAvatar.Encode("data:image/jpeg;base64," + data, default));
        Assert.Null(AuthentikAvatar.Encode("data:image/svg+xml;base64," + data, default));
        Assert.Null(AuthentikAvatar.Encode("data:image/png;base64,", default));
    }

    [Theory]
    [InlineData("https://auth.example.test/application/o/nerdhub/", "https://auth.example.test/api/v3/core/users/me/")]
    [InlineData("https://auth.example.test/sso/application/o/nerdhub/", "https://auth.example.test/sso/api/v3/core/users/me/")]
    [InlineData("https://auth.example.test", "https://auth.example.test/api/v3/core/users/me/")]
    [InlineData("http://auth.example.test", null)]
    public void AuthentikAvatarEndpointUsesTheConfiguredIssuer(string authority, string? expected) =>
        Assert.Equal(expected, AuthentikAvatar.Endpoint(authority)?.AbsoluteUri);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("data:image/png;base64,QUJD")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/if/user/#/settings")]
    [InlineData("//untrusted.invalid/photo")]
    [InlineData("http://identity.example.test/avatar")]
    [InlineData("https://user:pass@identity.example.test/avatar")]
    [InlineData("https://identity.example.test/\\path")]
    public void PictureAndSettingsRequireAnAbsoluteHttpsUrl(string? value)
    {
        Assert.Null(Access.ProfileUrl(value));
        Assert.Null(Access.ProfileUrl("https://example.test/" + new string('a', 2048)));
        Assert.Equal("https://example.test/if/user/#/settings", Access.ProfileUrl("https://example.test/if/user/#/settings"));
    }

    [Fact]
    public void InlineImagesNeverEnterTheCookieAndOtherProviderClaimsSurvive()
    {
        var identity = new ClaimsIdentity([
            new Claim("sub", "fixture"), new Claim("groups", "nerdhub-admins"),
            new Claim("steam_id", "1234"), new Claim("discord_id", "5678"),
            new Claim("picture", "data:image/png;base64," + new string('a', 30000)),
            new Claim("picture", "https://images.example.test/avatar.png?v=2"),
            new Claim("picture", "https://images.example.test/duplicate.png")
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);
        Access.FilterPictures(principal);
        Assert.Equal("https://images.example.test/avatar.png?v=2", Assert.Single(identity.FindAll("picture")).Value);
        Assert.Equal("1234", principal.FindFirstValue("steam_id"));
        Assert.Equal("5678", principal.FindFirstValue("discord_id"));
        Assert.Equal("fixture", principal.FindFirstValue("sub"));
        Assert.True(Access.IsAdmin(principal, null, "nerdhub-admins"));
    }

    [Fact]
    public async Task ProfileClaimsUseTheIdTokenAndSettingsStayOptional()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        var oidc = host.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Access.OidcScheme);
        Assert.Contains("profile", oidc.Scope);
        Assert.False(oidc.GetClaimsFromUserInfoEndpoint);
        var session = await member.GetFromJsonAsync<JsonElement>("/api/session");
        var user = session.GetProperty("user");
        Assert.Equal(JsonValueKind.Null, user.GetProperty("avatar").ValueKind);
        Assert.Equal(JsonValueKind.Null, user.GetProperty("profileSettingsUrl").ValueKind);

        using var configured = host.WithWebHostBuilder(builder =>
            builder.UseSetting("Auth:ProfileSettingsUrl", "https://auth.example.test/if/user/#/settings"));
        using var guest = configured.CreateClient();
        var signedOut = await guest.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.Equal(JsonValueKind.Null, signedOut.GetProperty("user").ValueKind);
        Assert.DoesNotContain("auth.example.test", signedOut.GetRawText());
    }
}
