using NerdHub.Models;

namespace NerdHub.Services;

internal sealed class SteamAccountIdentities(IReadOnlyList<SteamAccount> mappings)
{
    private readonly Dictionary<string, SteamAccount> _byId = mappings.ToDictionary(account => account.SteamId, StringComparer.Ordinal);
    private readonly ILookup<string, string> _alternates = mappings.Where(account => account.AlternateOf != null)
        .ToLookup(account => account.AlternateOf!, account => account.SteamId, StringComparer.Ordinal);

    internal IReadOnlyList<SteamAccount> Mappings => mappings;
    internal IEnumerable<SteamAccount> Members => mappings.Where(account => account.AlternateOf is null);
    internal string PrimaryId(string steamId) => _byId.GetValueOrDefault(steamId)?.AlternateOf ?? steamId;
    internal SteamAccount? MemberFor(string steamId) => _byId.GetValueOrDefault(PrimaryId(steamId));

    internal string[] AccountsFor(string steamId)
    {
        var primary = PrimaryId(steamId);
        return [primary, .. _alternates[primary].Order(StringComparer.Ordinal)];
    }

    internal void Collapse(OwnedBy? ownership)
    {
        if (_alternates.Count > 0 && ownership?.SteamId is { } owners)
            ownership.SteamId = owners.Select(PrimaryId).Distinct(StringComparer.Ordinal).ToList();
    }

    internal void Collapse(GameDetails game)
    {
        if (_alternates.Count == 0) return;
        Collapse(game.OwnedBy);
        if (game.PlaytimeByUser is { } playtime)
            game.PlaytimeByUser = playtime.GroupBy(entry => PrimaryId(entry.Key), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Skip(1).Any()
                        ? GameMerges.SumPlaytime(group.Select(entry => entry.Value)) : group.First().Value,
                    StringComparer.Ordinal);
        if (game.OwnerPlatforms is { } platforms)
            game.OwnerPlatforms = platforms.GroupBy(entry => PrimaryId(entry.Key), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.SelectMany(entry => entry.Value)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    StringComparer.Ordinal);
    }
}
