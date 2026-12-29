using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Authorize, Route("api/profile")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProfileController(IMongoClient mongo, IConfiguration settings, UserMappingService users, PlatformRegistry registry) : ControllerBase
{
    private readonly IMongoCollection<MemberProfile> _profiles =
        mongo.GetDatabase("NH-Games").GetCollection<MemberProfile>("memberProfiles");

    private string MemberId => MemberKey.For(User, settings);

    [HttpGet("members")]
    public async Task<ActionResult<MemberSearch>> Members(string? name, CancellationToken token, int page = 1)
    {
        const int size = 25;
        if (page is < 1 or > int.MaxValue / size) return BadRequest("Select a valid page.");
        if (name is { Length: > 80 } || name?.Any(char.IsControl) == true)
            return BadRequest("Search by up to 80 characters of a display name.");
        var map = registry.Current;
        var enabled = map.Entries.Where(entry => entry.HasRole("profile")).ToArray();
        if (enabled.Length == 0) return new MemberSearch([], false);
        var filter = Builders<MemberProfile>.Filter;
        // Use only validated platform IDs. Never search unshared handles or logins.
        var visible = filter.Or(enabled.Select(entry => filter.Eq($"platforms.{entry.Id}.shared", true)));
        if (!string.IsNullOrWhiteSpace(name))
            visible &= filter.Regex(profile => profile.DisplayName, new BsonRegularExpression(Regex.Escape(name.Trim()), "i"));
        var results = await _profiles.Find(visible).SortBy(p => p.DisplayName).ThenBy(p => p.Id)
            .Skip((page - 1) * size).Limit(size + 1).ToListAsync(token);
        var cards = results.Take(size).Select(profile => SharedCard(profile, map)).OfType<MemberCard>().ToArray();
        return new MemberSearch(cards, results.Count > size);
    }

    internal static MemberCard? SharedCard(MemberProfile profile, PlatformMap map)
    {
        var handles = profile.Platforms
            .Where(pair => pair.Value.Shared && map.ById(pair.Key)?.HasRole("profile") == true)
            .ToDictionary(pair => pair.Key, pair => new SharedHandle(pair.Value.Username, pair.Value.Url));
        return handles.Count == 0 ? null : new MemberCard(profile.DisplayName, handles);
    }

    [HttpGet]
    public async Task<MemberProfile> Read(CancellationToken token)
    {
        var id = MemberId;
        var profile = await _profiles.Find(p => p.Id == id).FirstOrDefaultAsync(token)
            ?? new MemberProfile(id, 0, User.Identity?.Name ?? "", []);
        return await WithAccounts(profile, token);
    }

    // Never infer account ownership from an editable name, nickname or URL.
    private async Task<MemberProfile> WithAccounts(MemberProfile profile, CancellationToken token)
    {
        var map = registry.Current;
        profile = profile with { Platforms = profile.Platforms
            .Where(pair => map.ById(pair.Key)?.HasRole("profile") == true).ToDictionary() };
        var steam = User.FindFirstValue("steam_id") ?? User.FindFirstValue("steamId");
        var discord = User.FindFirstValue("discord_id") ?? User.FindFirstValue("discordId");
        if (string.IsNullOrEmpty(steam) && string.IsNullOrEmpty(discord)) return profile;
        var identities = await users.ReadIdentitiesAsync(token);
        var account = !string.IsNullOrEmpty(steam) ? identities.MemberFor(steam)
            : identities.Members.SingleOrDefault(member => member.DiscordId == discord);
        if (account is null || discord != null && account.DiscordId != discord) return profile;
        var accounts = identities.AccountsFor(account.SteamId);
        var linked = accounts.Length == 1 ? null : accounts.Select(id => new LinkedSteamAccount(id,
            identities.Mappings.First(mapping => mapping.SteamId == id).Username)).ToArray();
        return profile with { Accounts = new(account.SteamId, account.Username, account.DiscordId) { SteamAccounts = linked } };
    }

    [HttpPut, RequestSizeLimit(32 * 1024)]
    public async Task<ActionResult<MemberProfile>> Save(ProfileEdit change, CancellationToken token)
    {
        if (change.Revision < 0 || change.Revision == long.MaxValue ||
            change.DisplayName.Trim().Length is < 1 or > 80 || change.DisplayName.Any(char.IsControl))
            return BadRequest("Enter a display name with 1 to 80 characters.");
        var map = registry.Current;
        var previous = change.Revision == 0 ? null :
            await _profiles.Find(p => p.Id == MemberId).FirstOrDefaultAsync(token);
        // Existing clients replace all enabled fields. Preserve hidden values, and any fields
        // enabled after the editor opened, without accepting changes to disabled platforms.
        var platforms = PreservedHandles(previous, change, map);
        foreach (var (platform, link) in change.Platforms)
        {
            if (link is null || map.ById(platform) is not { } entry)
                return BadRequest("Unknown platform.");
            if (!entry.HasRole("profile")) continue;
            var username = Clean(link.Username);
            var url = Clean(link.Url);
            if (username is { Length: > 80 } || username?.Any(char.IsControl) == true)
                return BadRequest($"Invalid {platform} username.");
            if (url != null && (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Host.Length == 0
                || !uri.IsWellFormedOriginalString()))
                return BadRequest($"Enter an HTTP or HTTPS profile link for {platform}.");
            if (username != null || url != null) platforms[platform] = new(username, url) { Shared = link.Shared };
        }
        // Include temporarily disabled fields so they stay private if re-enabled later.
        if (change.MakeAllPrivate)
            platforms = platforms.ToDictionary(pair => pair.Key, pair => pair.Value with { Shared = false });

        var next = new MemberProfile(MemberId, change.Revision + 1, change.DisplayName.Trim(), platforms);
        const string conflict = "This profile changed in another tab. Reload before saving.";
        if (change.Revision == 0)
        {
            try { await _profiles.InsertOneAsync(next, cancellationToken: token); }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return Conflict(conflict);
            }
        }
        else
        {
            var result = await _profiles.ReplaceOneAsync(p => p.Id == next.Id && p.Revision == change.Revision,
                next, cancellationToken: token);
            if (result.MatchedCount == 0) return Conflict(conflict);
        }
        return await WithAccounts(next, token);
    }

    internal static Dictionary<string, PlatformHandle> PreservedHandles(
        MemberProfile? previous, ProfileEdit change, PlatformMap map) =>
        previous?.Platforms.Where(pair => map.ById(pair.Key)?.HasRole("profile") != true ||
            change.PlatformRevision is { } revision && revision != map.Revision && !change.Platforms.ContainsKey(pair.Key))
            .ToDictionary() ?? [];

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal static class MemberKey
{
    internal static string For(ClaimsPrincipal user, IConfiguration settings)
    {
        var subject = user.FindFirstValue("sub") ?? throw new InvalidOperationException("A member subject is required.");
        var issuer = user.FindFirstValue("iss") ?? settings["Auth:Authority"]
            ?? throw new InvalidOperationException("A member issuer is required.");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer.Length}:{issuer}{subject}")));
    }
}
