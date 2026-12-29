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
    internal Task<List<MemberConnections>> All(CancellationToken token) =>
        _connections.Find(_ => true).ToListAsync(token);

    // Accounts needs only reservations, never the sign-in directory or audit history.
    internal async Task<HashSet<string>> ClaimedKeys(IReadOnlyList<UserMapping> rows, CancellationToken token)
    {
        using var cursor = await _connections.DistinctAsync<string>(nameof(MemberConnections.OwnershipKeys),
            Builders<MemberConnections>.Filter.Exists(row => row.OwnershipKeys), cancellationToken: token);
        var keys = (await cursor.ToListAsync(token)).ToHashSet(StringComparer.Ordinal);
        // A newly added alt is also reserved while the owner reconfirms the group.
        foreach (var group in Groups(rows))
            if (group.Keys.Any(keys.Contains)) keys.UnionWith(group.Keys);
        return keys;
    }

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
        var key = $"{provider}:{id}";
        return Groups(rows).FirstOrDefault(group => group.Keys.Contains(key));
    }

    // Reviews and assignments resolve many providers against the same snapshot.
    internal sealed class MappingIndex
    {
        internal Mapping[] All { get; }
        private readonly Dictionary<string, Mapping> _byKey;

        internal MappingIndex(IReadOnlyList<UserMapping> rows)
        {
            All = Groups(rows).ToArray();
            _byKey = All.SelectMany(group => group.Keys.Select(key => (key, group)))
                .ToDictionary(item => item.key, item => item.group);
        }

        internal Mapping? Find(string key) => _byKey.GetValueOrDefault(key);
        internal Mapping? Find(ProviderLink link) => Find($"{link.Provider}:{link.AccountId}");
    }

    // Build the picker from one snapshot. An alternate is always part of its
    // primary mapping, never a second selectable owner.
    private static IEnumerable<Mapping> Groups(IReadOnlyList<UserMapping> rows)
    {
        var alts = rows.Where(row => row.AlternateOf != null).ToLookup(row => row.AlternateOf);
        var steam = rows.Where(row => !string.IsNullOrEmpty(row.SteamId)).ToLookup(row => row.SteamId);
        var discord = rows.Where(row => !string.IsNullOrEmpty(row.DiscordId)).ToLookup(row => row.DiscordId);
        foreach (var primary in rows.Where(row => row.AlternateOf == null))
        {
            if (primary.DiscordId is { Length: > 0 } id && (!ValidId("discord", id) || discord[id].Count() != 1))
                continue;
            var mapping = Group(primary, alts[primary.SteamId]);
            if (mapping is { Keys.Length: > 0 } && mapping.Steam.All(account =>
                    ValidId("steam", account.SteamId) && steam[account.SteamId].Count() == 1 &&
                    (account.SteamId == primary.SteamId || !alts.Contains(account.SteamId))))
                yield return mapping;
        }
    }

    private static Mapping? Group(UserMapping primary, IEnumerable<UserMapping> alternates)
    {
        List<LinkedSteamAccount> steam = [];
        if (primary.SteamId is { Length: > 0 } main)
        {
            steam.Add(new(main, primary.Username, primary.Nickname));
            foreach (var alt in alternates.OrderBy(row => row.SteamId, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(alt.SteamId) || !string.IsNullOrEmpty(alt.DiscordId)) return null;
                steam.Add(new(alt.SteamId, alt.Username, alt.Nickname));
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
            Ambiguous || mapping == null && (provider == "steam" ? Steam : Discord) is { } hint && hint != id ||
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
        var groups = new MappingIndex(rows);
        var mismatch = hints.Ambiguous || hints is { Steam: { } steamHint, Discord: not null } &&
            hints.Mismatch("steam", steamHint, groups.Find($"steam:{steamHint}"));
        List<PersonalLink> status = [];
        Mapping? steam = null, discord = null;
        foreach (var link in links)
        {
            var mapping = groups.Find(link);
            mismatch |= hints.Mismatch(link.Provider, link.AccountId, mapping);
            var changed = link.VerifiedAt != null && !Current(link, mapping);
            status.Add(new(link.Provider, link.AccountId, link.VerifiedAt, changed));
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
        MappingIndex groups)
    {
        if (link.VerifiedAt != null)
            return Current(link, mapping) ? null : "Mapping changed. Reconfirm the group in Link Profiles, or revoke the old link if this account moved.";
        if (mapping == null) return "No unique mapping. Check the ID in Linked Accounts and refresh.";
        foreach (var other in owner.Links)
        {
            if (other.VerifiedAt == null)
            {
                if (mapping.Keys.Any(key => key.StartsWith(other.Provider + ':', StringComparison.Ordinal)) &&
                    !mapping.Keys.Contains($"{other.Provider}:{other.AccountId}"))
                    return "This profile has a different pending request. Check Review Profile Links first.";
                continue;
            }
            if (!Current(other, groups.Find(other)))
                return "Review this member’s changed mapping first.";
            if (!other.Group!.SequenceEqual(mapping.Keys) &&
                (mapping.Keys.Any(key => key.StartsWith(other.Provider + ':', StringComparison.Ordinal)) ||
                 other.Group!.Any(key => key.StartsWith(link.Provider + ':', StringComparison.Ordinal))))
                return "This member has a different mapping for one of these accounts.";
        }
        return null;
    }

    internal async Task<ConnectionQueueItem[]> ReviewQueue(CancellationToken token)
    {
        var records = await All(token);
        var groups = new MappingIndex(await users.GetAllUserMappingsAsync(token));
        var owners = records.SelectMany(owner => (owner.OwnershipKeys ?? []).Select(key => (key, owner.Id)))
            .ToDictionary(item => item.key, item => item.Id);
        ReviewLink DescribeLink(MemberConnections record, ProviderLink link)
        {
            var mapping = groups.Find(link);
            var blocked = Blocked(link, record, mapping, groups);
            if (mapping?.Keys.Any(key => owners.TryGetValue(key, out var id) && id != record.Id) == true)
                blocked = "Another member owns this mapping. Investigate before revoking any link.";
            return new(link.Provider, link.AccountId, link.RequestedAt, link.VerifiedAt,
                mapping?.Keys ?? [], mapping?.Primary.Username, link.ClaimMismatch, blocked);
        }
        return records.OrderByDescending(record => record.Links.Any(link => link.VerifiedAt == null))
            .ThenBy(record => record.Login).Select(record => new ConnectionQueueItem(record.Id, record.Login,
                record.Revision, record.Links.Select(link => DescribeLink(record, link)).ToArray(),
                record.History.Reverse().Take(20).ToArray())).ToArray();
    }

    // Linking both accounts is one revision and one ownership check, with an
    // audit entry for each provider the administrator selected.
    internal static MemberConnections Changed(MemberConnections record, string actorId, string login, DateTime now,
        string action, params ProviderLink[] updates)
    {
        var providers = updates.Select(link => link.Provider).ToHashSet(StringComparer.Ordinal);
        if (updates.Length is < 1 or > 2 || providers.Count != updates.Length)
            throw new ArgumentException("Supply one update per selected provider.", nameof(updates));
        var links = record.Links.Where(item => !providers.Contains(item.Provider)).ToList();
        if (action is "request" or "approve" or "assign") links.AddRange(updates);
        var keys = links.SelectMany(item => item.Group ?? []).Distinct().ToArray();
        var events = updates.Select(link =>
            new ConnectionEvent(now, actorId, login, action, link.Provider, link.AccountId, link.Group));
        return record with
        {
            Revision = record.Revision + 1,
            Login = actorId == record.Id ? login : record.Login,
            Links = links.ToArray(),
            OwnershipKeys = keys.Length == 0 ? null : keys,
            History = [.. record.History, .. events]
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
