using System.Security.Claims;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

// Profile linking never mutates Steam libraries, alternate groups, Discord bylines or roles.
public sealed class AccountConnections(IMongoClient mongo, UserMappingService users, TimeProvider clock)
{
    private readonly IMongoCollection<MemberConnections> _connections =
        mongo.GetDatabase("NH-Games").GetCollection<MemberConnections>("memberConnections");

    internal DateTime Now => clock.GetUtcNow().UtcDateTime;
    internal Task<MemberConnections?> Find(string id, CancellationToken token) =>
        _connections.Find(record => record.Id == id).FirstOrDefaultAsync(token)!;

    internal static bool ValidId(string provider, string id) => provider switch
    {
        "steam" => id is { Length: 17 } && id.All(char.IsAsciiDigit),
        "discord" => id is { Length: > 0 and <= 20 } && id[0] != '0' && id.All(char.IsAsciiDigit) && ulong.TryParse(id, out _),
        _ => false
    };

    // A Steam alternate and the primary's Discord account reserve the same group.
    // Keep the primary first so a change of primary also invalidates an approval.
    internal sealed record Mapping(UserMapping Primary, LinkedSteamAccount[] Steam, string[] Keys);

    internal static Mapping? Resolve(IReadOnlyList<UserMapping> rows, string provider, string id)
    {
        var matches = rows.Where(row => provider == "steam" ? row.SteamId == id : row.DiscordId == id).ToArray();
        if (matches.Length != 1) return null;
        var primary = matches[0];
        if (primary.AlternateOf is { } parent)
        {
            var parents = rows.Where(row => row.SteamId == parent && row.AlternateOf == null).ToArray();
            if (parents.Length != 1) return null;
            primary = parents[0];
        }
        List<LinkedSteamAccount> steam = [];
        if (primary.SteamId is { Length: > 0 } main)
        {
            steam.Add(new(main, primary.Username));
            foreach (var alt in rows.Where(row => row.AlternateOf == main).OrderBy(row => row.SteamId, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(alt.SteamId) || !string.IsNullOrEmpty(alt.DiscordId)) return null;
                steam.Add(new(alt.SteamId, alt.Username));
            }
        }
        List<string> keys = steam.Select(account => $"steam:{account.SteamId}").ToList();
        if (!string.IsNullOrEmpty(primary.DiscordId)) keys.Add($"discord:{primary.DiscordId}");
        return new(primary, steam.ToArray(), keys.ToArray());
    }

    internal sealed record Hints(string? Steam, string? Discord, bool Ambiguous)
    {
        // Neither an ID-token claim nor a handle is proof of ownership. An Authentik
        // installation can populate custom claims from user-editable fields.
        internal static Hints From(ClaimsPrincipal user)
        {
            bool ambiguous = false;
            string? Read(string provider)
            {
                var values = user.FindAll(provider + "_id").Concat(user.FindAll(provider + "Id"))
                    .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).ToArray();
                if (values.Length == 0) return null;
                if (values.Length == 1 && ValidId(provider, values[0])) return values[0];
                ambiguous = true;
                return null;
            }
            return new(Read("steam"), Read("discord"), ambiguous);
        }

        internal bool Mismatch(string provider, string id, Mapping? mapping) =>
            Ambiguous || (provider == "steam" ? Steam : Discord) is { } hint && hint != id ||
            mapping != null && (Steam != null && mapping.Steam.Length > 0 && !mapping.Keys.Contains($"steam:{Steam}") ||
                Discord != null && mapping.Primary.DiscordId is { Length: > 0 } existing && existing != Discord);
    }

    internal async Task<MemberProfile> Describe(MemberProfile profile, ClaimsPrincipal user, CancellationToken token)
    {
        var record = await Find(profile.Id, token);
        var hints = Hints.From(user);
        var links = record?.Links ?? [];
        var rows = links.Length != 0 || hints is { Steam: not null, Discord: not null }
            ? await users.GetAllUserMappingsAsync(token) : [];
        var mismatch = hints.Ambiguous || hints is { Steam: { } steamHint, Discord: not null } &&
            hints.Mismatch("steam", steamHint, Resolve(rows, "steam", steamHint));
        List<PersonalLink> status = [];
        Mapping? steam = null, discord = null;
        foreach (var link in links)
        {
            var mapping = Resolve(rows, link.Provider, link.AccountId);
            mismatch |= hints.Mismatch(link.Provider, link.AccountId, mapping);
            var changed = link.VerifiedAt != null && !Current(link, mapping);
            status.Add(new(link.Provider, link.AccountId, link.VerifiedAt, changed,
                link.ExpiresAt > Now ? link.Code : null, link.ExpiresAt));
            if (changed || link.VerifiedAt == null) continue;
            if (link.Provider == "steam") steam = mapping;
            else discord = mapping;
        }
        var last = record?.History.GroupBy(entry => entry.Provider).ToDictionary(g => g.Key, g => g.Last().Action) ?? [];
        return profile with
        {
            Connections = new(record?.Revision ?? 0, hints.Steam, hints.Discord, mismatch, status.ToArray(), last),
            Accounts = (steam ?? discord) is { } approved
                ? new(steam?.Primary.SteamId, approved.Primary.Username, discord?.Primary.DiscordId)
                    { SteamAccounts = steam?.Steam is { Length: > 1 } group ? group : null } : null
        };
    }

    internal static bool Current(ProviderLink link, Mapping? mapping) =>
        mapping != null && link.Group != null && link.Group.SequenceEqual(mapping.Keys);

    internal sealed record DiscordLink(long Revision, string AccountId, DateTime VerifiedAt);

    internal async Task<DiscordLink?> VerifiedDiscord(string member, CancellationToken token)
    {
        var record = await Find(member, token);
        if (record == null || record.Links.Where(link => link.Provider == "discord").ToArray()
            is not [{ VerifiedAt: { } verified } link] || !ValidId("discord", link.AccountId) ||
            record.OwnershipKeys?.Contains("discord:" + link.AccountId) != true) return null;
        var mapping = Resolve(await users.GetAllUserMappingsAsync(token), "discord", link.AccountId);
        return Current(link, mapping) && mapping?.Primary.DiscordId == link.AccountId
            ? new(record.Revision, link.AccountId, verified) : null;
    }

    internal static string? Blocked(ProviderLink link, MemberConnections owner, Mapping? mapping,
        IReadOnlyList<UserMapping> rows, DateTime now)
    {
        if (link.VerifiedAt != null)
            return Current(link, mapping) ? null : "Mapping changed. Revoke and verify the new group.";
        if (link.ExpiresAt <= now) return "Request expired. Reject it and ask the member to start again.";
        if (mapping == null) return "No unique mapping. Check the ID in Linked Accounts and refresh.";
        foreach (var other in owner.Links.Where(item => item.VerifiedAt != null))
        {
            if (!Current(other, Resolve(rows, other.Provider, other.AccountId)))
                return "Review this member’s changed mapping first.";
            if (!other.Group!.SequenceEqual(mapping.Keys) &&
                (mapping.Keys.Any(key => key.StartsWith(other.Provider + ':', StringComparison.Ordinal)) ||
                 other.Group!.Any(key => key.StartsWith(link.Provider + ':', StringComparison.Ordinal))))
                return "This member has a different mapping for one of these accounts.";
        }
        return null;
    }

    internal async Task<ConnectionQueueItem[]> ReviewQueue(string actorId, CancellationToken token)
    {
        var records = await _connections.Find(_ => true).ToListAsync(token);
        var rows = await users.GetAllUserMappingsAsync(token);
        var owners = records.SelectMany(owner => (owner.OwnershipKeys ?? []).Select(key => (key, owner.Id)))
            .ToDictionary(item => item.key, item => item.Id);
        ReviewLink DescribeLink(MemberConnections record, ProviderLink link)
        {
            var mapping = Resolve(rows, link.Provider, link.AccountId);
            var blocked = Blocked(link, record, mapping, rows, Now);
            if (link.VerifiedAt == null && actorId == record.Id) blocked = "A different administrator must verify your account.";
            if (mapping?.Keys.Any(key => owners.TryGetValue(key, out var id) && id != record.Id) == true)
                blocked = "Another member owns this mapping. Investigate before revoking any link.";
            return new(link.Provider, link.AccountId, link.RequestedAt, link.ExpiresAt, link.VerifiedAt,
                mapping?.Keys ?? [], mapping?.Primary.Username, link.ClaimMismatch, blocked);
        }
        return records.OrderByDescending(record => record.Links.Any(link => link.VerifiedAt == null))
            .ThenBy(record => record.Login).Select(record => new ConnectionQueueItem(record.Id, record.Login,
                record.Revision, record.Links.Select(link => DescribeLink(record, link)).ToArray(),
                record.History.Reverse().Take(20).ToArray())).ToArray();
    }

    internal static MemberConnections Changed(MemberConnections record, string actorId, string login, DateTime now,
        string action, ProviderLink link)
    {
        var links = record.Links.Where(item => item.Provider != link.Provider).ToList();
        if (action is "request" or "approve") links.Add(link);
        var keys = links.SelectMany(item => item.Group ?? []).Distinct().ToArray();
        return record with
        {
            Revision = record.Revision + 1,
            Login = actorId == record.Id ? login : record.Login,
            Links = links.ToArray(),
            OwnershipKeys = keys.Length == 0 ? null : keys,
            History = [.. record.History, new(now, actorId, login, action, link.Provider, link.AccountId, link.Group)]
        };
    }

    internal async Task<bool> Save(MemberConnections next, CancellationToken token)
    {
        try
        {
            if (next.Revision == 1)
            {
                await _connections.InsertOneAsync(next, cancellationToken: token);
                return true;
            }
            var result = await _connections.ReplaceOneAsync(record =>
                record.Id == next.Id && record.Revision == next.Revision - 1, next, cancellationToken: token);
            return result.MatchedCount == 1;
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // A second member won the unique ownership index, or another tab inserted first.
            return false;
        }
    }
}
