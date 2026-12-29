using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace NerdHub.Services;

// A directory lookup can identify people before their first NerdHub sign-in.
// Only the validated sign-in issuer and Authentik's exact subject identify them.
public sealed class AuthentikDirectory(IHttpClientFactory factory, IConfiguration settings)
{
    internal sealed record Entry(string Subject, string Login, string? Name);
    internal sealed class DirectoryException(string message) : Exception(message);

    private readonly string? _token = settings["Authentik:Token"]?.Trim();
    private readonly string? _group = settings["Authentik:GroupId"]?.Trim();
    private readonly string? _mode = settings["Authentik:SubjectMode"]?.Trim();
    internal bool Configured => !string.IsNullOrEmpty(_token) || !string.IsNullOrEmpty(_group) || !string.IsNullOrEmpty(_mode);

    // Ignore all other fields, including email, avatars and custom attributes.
    private sealed record DirectoryUser(string Username, string Type, bool IsActive, string[] Groups,
        string? Name = null, string? Uid = null, long? Pk = null, string? Uuid = null);
    private sealed record Pagination(int Next, int? Current = null, int? Count = null);
    private sealed record Page(Pagination Pagination, DirectoryUser[] Results);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal async Task<Entry[]> Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(_token) || _token.Any(c => c is < '!' or > '~') ||
            !Guid.TryParse(_group, out var group) || group == Guid.Empty)
            throw new DirectoryException("Set the Authentik API token and member group UUID to load the directory.");
        if (_mode is not (null or "" or "hashed_user_id" or "user_id" or "user_uuid"))
            throw new DirectoryException("Set the Authentik subject mode to hashed_user_id, user_id or user_uuid.");
        if (!Uri.TryCreate(settings["Auth:Authority"], UriKind.Absolute, out var authority) ||
            authority.Scheme != Uri.UriSchemeHttps || !authority.IsWellFormedOriginalString() ||
            authority.UserInfo != "" || authority.Query != "" || authority.Fragment != "")
            throw new DirectoryException("Use an HTTPS OIDC authority on the Authentik server to load the directory.");

        using var client = factory.CreateClient("authentik");
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var entries = new List<Entry>();
            var subjects = new HashSet<string>(StringComparer.Ordinal);
            var logins = new HashSet<string>(StringComparer.Ordinal);
            int? expected = null;
            var seen = 0;
            for (var number = 1; number <= 100; number++)
            {
                // Rebuild each request on the configured origin. Never follow provider-supplied links.
                var url = new Uri(authority, $"/api/v3/core/users/?groups_by_pk={group:D}&is_active=true" +
                    $"&type=internal&type=external&include_groups=false&include_roles=false&ordering=pk&page_size=100&page={number}");
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var response = await client.SendAsync(request, timeout.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new DirectoryException("Authentik rejected the directory token. Check its expiry and that its intent is API Token.");
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new DirectoryException("Authentik denied access to the user list. Check that the API token’s owner has “Can view user” on the intended members.");
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new DirectoryException("Could not load the Authentik group. Check the group UUID and try again.");

                var page = await response.Content.ReadFromJsonAsync<Page>(Json, timeout.Token) ?? throw new JsonException();
                var pagination = page.Pagination;
                seen += page.Results.Length;
                expected ??= pagination.Count;
                if (page.Results.Length > 100 || pagination.Current is int current && current != number ||
                    pagination.Count is int count && count != expected || seen > expected ||
                    pagination.Next != 0 && (pagination.Next != number + 1 || page.Results.Length == 0))
                    throw new JsonException();
                foreach (var user in page.Results)
                {
                    if (user == null) throw new JsonException();
                    if (!user.IsActive || user.Type is not ("internal" or "external")) continue;
                    var member = false;
                    foreach (var id in user.Groups)
                    {
                        if (!Guid.TryParse(id, out var key)) throw new JsonException();
                        member |= key == group;
                    }
                    if (!member) continue;
                    var subject = Subject(user);
                    if (string.IsNullOrWhiteSpace(user.Username) || user.Username.Length > 256 ||
                        user.Username.Any(char.IsControl)) throw new JsonException();
                    if (!subjects.Add(subject) || !logins.Add(user.Username))
                        throw new DirectoryException("Authentik returned a duplicate identity. Refresh the list and check the subject mode.");
                    var display = user.Name is { Length: <= 512 } name && !string.IsNullOrWhiteSpace(name) &&
                        !name.Any(char.IsControl) ? name.Trim() : null;
                    entries.Add(new(subject, user.Username, display));
                }
                if (pagination.Next != 0) continue;
                if (expected != null && seen != expected) throw new JsonException();
                return entries.ToArray();
            }
            throw new DirectoryException("The Authentik directory exceeded 100 pages. Select a smaller member group.");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw new DirectoryException("The Authentik directory response was incomplete or invalid. Refresh and check the subject mode.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TimeoutException ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new DirectoryException("Could not reach the Authentik directory. Check the connection and try again.");
        }
    }

    // Match Authentik's OIDC subject mode exactly, including the unmodified uid.
    private string Subject(DirectoryUser user) => _mode switch
    {
        "user_id" => user.Pk is > 0 ? user.Pk.Value.ToString(CultureInfo.InvariantCulture) : throw new JsonException(),
        "user_uuid" => Guid.TryParse(user.Uuid, out var id) && id != Guid.Empty ? id.ToString("D") : throw new JsonException(),
        _ => user.Uid is { Length: > 0 and <= 255 } uid && uid.All(c => c is >= '!' and <= '~') ? uid : throw new JsonException()
    };
}
