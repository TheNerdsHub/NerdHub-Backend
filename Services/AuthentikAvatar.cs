using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NerdHub.Authentication;

namespace NerdHub.Services;

internal sealed class AuthentikAvatar(IMongoClient mongo, IHttpClientFactory clients, IConfiguration settings,
    ILogger<AuthentikAvatar> logger)
{
    internal const string Scope = "goauthentik.io/api";
    internal const string SessionKey = "authentikAvatar";
    internal const string ImagePath = "/api/session/avatar";
    private const int MaxUploadBytes = 2 * 1024 * 1024;
    private readonly IMongoCollection<Avatar> _avatars =
        mongo.GetDatabase("NH-Games").GetCollection<Avatar>("memberAvatars");

    private sealed record Avatar([property: BsonId] string Id, byte[] Image);

    internal static Uri? Endpoint(string? authority)
    {
        var url = Access.ProfileUrl(authority);
        if (url == null) return null;
        var issuer = new Uri(url);
        var path = issuer.AbsolutePath;
        const string providerPath = "/application/o/";
        var providerIndex = path.LastIndexOf(providerPath, StringComparison.Ordinal);
        if ((path != "/" && providerIndex < 0) || issuer.Query.Length != 0 || issuer.Fragment.Length != 0)
            return null;
        var prefix = providerIndex < 0 ? "/" : path[..(providerIndex + 1)];
        return new UriBuilder(issuer) { Path = prefix + "api/v3/core/users/me/" }.Uri;
    }

    internal async Task<bool> Import(ClaimsPrincipal user, Uri endpoint, string accessToken, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = clients.CreateClient("authentik");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var profile = document.RootElement.GetProperty("user");
            var avatar = profile.GetProperty("avatar").GetString();
            var id = MemberKey.For(user, settings);
            var image = Encode(avatar, timeout.Token);
            if (image == null)
            {
                await _avatars.DeleteOneAsync(row => row.Id == id, timeout.Token);
                return false;
            }
            await _avatars.ReplaceOneAsync(row => row.Id == id, new Avatar(id, image),
                new ReplaceOptions { IsUpsert = true }, timeout.Token);
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException
            or JsonException or KeyNotFoundException or InvalidOperationException or MongoException
            or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Unable to import the Authentik profile picture ({FailureType}).", error.GetType().Name);
            return false;
        }
    }

    internal async Task<byte[]?> Read(ClaimsPrincipal user, CancellationToken token)
    {
        var id = MemberKey.For(user, settings);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var avatar = await _avatars.Find(row => row.Id == id).FirstOrDefaultAsync(timeout.Token);
            return avatar?.Image;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is MongoException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Unable to read the imported profile picture.");
            return null;
        }
    }

    internal static byte[]? Encode(string? avatar, CancellationToken token)
    {
        if (avatar == null || avatar.Length > ((MaxUploadBytes + 2) / 3) * 4 + 32) return null;
        var separator = avatar.IndexOf(',');
        if (separator < 0 || avatar[..separator] is not
            ("data:image/jpeg;base64" or "data:image/png;base64" or "data:image/webp;base64"))
            return null;

        try
        {
            var bytes = Convert.FromBase64String(avatar[(separator + 1)..]);
            if (bytes.Length is 0 or > MaxUploadBytes) return null;
            using var input = new MemoryStream(bytes, writable: false);
            var mime = avatar[5..(separator - ";base64".Length)];
            return GameCover.Encode(input, bytes.Length, token, expectedMime: mime, maxOutputSide: 256).Bytes;
        }
        catch (Exception error) when (error is FormatException or InvalidDataException)
        {
            return null;
        }
    }
}
