using System.Security.Claims;
using NerdHub.Models;
using Mapping = NerdHub.Services.AccountConnections.Mapping;

namespace NerdHub.Services;

// A directory read suggests pairs only. On save, re-read both the sign-ins and
// the account groups and compare them with exactly what the administrator saw.
public sealed class ProfileAssignments(MemberDirectory directory, AccountConnections accounts, UserMappingService users)
{
    internal async Task<Snapshot> Read(ClaimsPrincipal user, CancellationToken token) =>
        new(await directory.Read(user, token), await users.GetAllUserMappingsAsync(token), await accounts.All(token));

    internal sealed class Snapshot
    {
        private readonly MemberDirectory.Roster _roster;
        private readonly Dictionary<string, MemberLogin> _members;
        private readonly Dictionary<string, MemberConnections> _connections;
        private readonly Dictionary<string, MemberConnections> _owners;
        private readonly AccountConnections.MappingIndex _groups;

        internal Snapshot(MemberDirectory.Roster roster, IReadOnlyList<UserMapping> rows,
            IReadOnlyList<MemberConnections> records)
        {
            _roster = roster;
            _members = roster.Members.ToDictionary(member => member.Id);
            _connections = records.ToDictionary(record => record.Id);
            _owners = records.SelectMany(record => (record.OwnershipKeys ?? []).Select(key => (key, record)))
                .ToDictionary(item => item.key, item => item.record);
            _groups = new(rows);
        }

        private MemberConnections Record(MemberLogin member) => _connections.GetValueOrDefault(member.Id)
            ?? new(member.Id, member.Login, 0, [], []);

        private AssignmentMember Member(MemberLogin member)
        {
            var record = Record(member);
            return new(member.Id, member.Login, member.Name, member.Id == _roster.Self.Id, record.Revision,
                record.Links.Select(link => new PersonalLink(link.Provider, link.AccountId, link.VerifiedAt,
                    link.VerifiedAt != null && !AccountConnections.Current(link, _groups.Find(link)))).ToArray());
        }

        // Names are only a convenience for the reviewer. Ambiguity on either
        // side, even via an alternate account, rules out a suggestion.
        private Dictionary<Mapping, string> Suggestions()
        {
            var names = _roster.Members.SelectMany(member => new[] { member.Login, member.Name }
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => (name: name!.Trim(), member.Id)))
                .ToLookup(item => item.name, item => item.Id, StringComparer.OrdinalIgnoreCase);
            var candidates = new Dictionary<Mapping, string>();
            var seen = new HashSet<string>();
            var ambiguous = new HashSet<string>();
            foreach (var group in _groups.All)
            {
                var matches = group.Steam.SelectMany(item => new[] { item.Username, item.Nickname }).Append(group.Primary.Username)
                    .Append(group.Primary.Nickname).Where(label => !string.IsNullOrWhiteSpace(label))
                    .SelectMany(label => names[label!.Trim()]).Distinct().ToArray();
                foreach (var match in matches)
                    if (!seen.Add(match)) ambiguous.Add(match);
                if (matches is [var id] && !group.Keys.Any(_owners.ContainsKey) &&
                    _connections.GetValueOrDefault(id)?.Links.Length is not > 0)
                    candidates.Add(group, id);
            }
            return candidates.Where(item => !ambiguous.Contains(item.Value)).ToDictionary();
        }

        internal AssignmentDirectory Describe()
        {
            var suggestions = Suggestions();
            AssignmentMapping DescribeGroup(Mapping group)
            {
                var owners = group.Keys.Select(key => _owners.GetValueOrDefault(key)).OfType<MemberConnections>()
                    .DistinctBy(owner => owner.Id).ToArray();
                var owner = owners.FirstOrDefault();
                var visible = owner == null || _members.ContainsKey(owner.Id);
                // A newly combined group may still have reservations held by two profiles.
                var split = owners.Length > 1;
                return new(group.Primary.Username, group.Primary.Nickname, group.Steam, group.Keys,
                    split ? "multiple" : visible ? owner?.Id : "unavailable",
                    split ? "Multiple profiles" : visible ? owner?.Login : "Another profile",
                    owner?.Links.Where(link => link.VerifiedAt != null && AccountConnections.Current(link, group))
                        .Select(link => link.Provider).ToArray() ?? [], suggestions.GetValueOrDefault(group));
            }
            return new(_roster.Source, _roster.Warning,
                _roster.Members.Select(Member).OrderByDescending(member => member.IsSelf)
                    .ThenBy(member => member.Login, StringComparer.OrdinalIgnoreCase).ToArray(),
                _groups.All.OrderBy(group => group.Primary.Nickname ?? group.Primary.Username, StringComparer.OrdinalIgnoreCase)
                    .Select(DescribeGroup).ToArray());
        }

        internal MemberConnections Prepare(ProfileAssignment edit, string source, DateTime now)
        {
            if (source != _roster.Source || !_members.TryGetValue(edit.MemberId, out var target) || target.Login != edit.Login)
                throw new Conflict("The sign-in list changed. Refresh and check the selected profile.");
            var record = Record(target);
            if (edit.Revision != record.Revision)
                throw new Conflict("The member’s links changed. Refresh and review them again.");
            if (_groups.Find(edit.Group[0]) is not { } group || !edit.Group.SequenceEqual(group.Keys) ||
                edit.Username != group.Primary.Username)
                throw new Conflict("The mapped accounts changed. Refresh and check the primary, alts and Discord account.");
            if (group.Keys.Any(key => _owners.TryGetValue(key, out var owner) && owner.Id != target.Id))
                throw new Conflict("Another profile already owns part of this group. Review Profile Links first.");

            var remaining = record with { Links = record.Links.Where(link => !edit.Providers.Contains(link.Provider)).ToArray() };
            var updates = new List<ProviderLink>();
            foreach (var provider in edit.Providers)
            {
                var existing = record.Links.SingleOrDefault(link => link.Provider == provider);
                var account = existing?.AccountId ?? (provider == "steam" ? group.Primary.SteamId : group.Primary.DiscordId);
                if (account == null || !group.Keys.Contains($"{provider}:{account}"))
                    throw new Conflict("This provider is missing or the member has a different request or link. Review Profile Links first.");
                if (existing?.VerifiedAt != null && AccountConnections.Current(existing, group))
                    throw new Conflict("This account is already linked. Refresh the list.");
                var pending = new ProviderLink(provider, account, existing?.RequestedAt ?? now, existing?.ClaimMismatch ?? false);
                if (AccountConnections.Blocked(pending, remaining, group, _groups) is { } error)
                    throw new Conflict(error);
                updates.Add(pending with { VerifiedAt = now, Group = group.Keys });
            }
            return AccountConnections.Changed(record with { Login = target.Login }, _roster.Self.Id, _roster.Self.Login,
                now, "assign", updates.ToArray());
        }
    }

    internal sealed class Conflict(string message) : Exception(message);

    internal async Task<AssignmentResult> Assign(ClaimsPrincipal user, AssignmentRequest request, CancellationToken token)
    {
        var snapshot = await Read(user, token);
        var now = accounts.Now;
        // Check all visible conflicts before writing. Each member's providers,
        // reservations and audit entries then commit in one conditional write.
        var changes = request.Assignments.Select(edit => snapshot.Prepare(edit, request.Source, now)).ToArray();
        var assigned = new List<string>();
        var conflicts = new List<string>();
        foreach (var change in changes)
        {
            if (await accounts.Save(change, token)) assigned.Add(change.Id);
            else conflicts.Add(change.Id);
        }
        return new(assigned.ToArray(), conflicts.ToArray());
    }
}
