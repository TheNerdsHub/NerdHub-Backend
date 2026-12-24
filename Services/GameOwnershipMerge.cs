using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>
/// Ownership and playtime are local state: Steam's appdetails endpoint knows nothing
/// about them, and a request only ever knows about the Steam IDs it was given. Every
/// write path must therefore merge rather than replace, or it destroys the data
/// belonging to users who happen not to be part of the current request.
/// </summary>
public static class GameOwnershipMerge
{
    internal static IEnumerable<OwnerLink> LibraryLinks(GameDetails game)
    {
        var fallback = !string.IsNullOrWhiteSpace(game.LibrarySource) ? game.LibrarySource
            : game.Appid is > 0 ? "Steam" : game.PlatformName;
        if (game.OwnedBy?.LibraryOwners is { } recorded)
            return recorded.Select(link => link.Platform is null ? link with { Platform = fallback } : link);
        return (game.OwnedBy?.SteamId ?? []).Select(id => new OwnerLink(id, fallback));
    }

    internal static Dictionary<string, string[]> Platforms(IEnumerable<GameDetails> editions) =>
        editions.SelectMany(game => LibraryLinks(game).Concat(game.OwnerLinks ?? []))
            .GroupBy(link => link.SteamId)
            .ToDictionary(group => group.Key, group => group.Select(link => link.Platform)
                .OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray());

    internal static bool IsSteam(OwnerLink link) =>
        string.Equals(link.Platform, "Steam", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Carries locally-owned state from the stored document onto freshly fetched Steam
    /// metadata, so refreshing a game's details never costs us ownership or playtime.
    /// </summary>
    public static GameDetails PreserveLocalState(GameDetails refreshed, GameDetails? existing)
    {
        ArgumentNullException.ThrowIfNull(refreshed);

        if (existing is null) return refreshed;

        // Carry the stored identity across. Freshly-mapped Steam metadata arrives with a
        // newly generated id, and _id is immutable — replacing a document with a different
        // one is rejected by the server.
        refreshed.Id = existing.Id;
        refreshed.Appid ??= existing.Appid;

        if (existing.OwnedBy is not null) refreshed.OwnedBy = existing.OwnedBy;
        if (existing.PlaytimeByUser is not null) refreshed.PlaytimeByUser = existing.PlaytimeByUser;
        refreshed.OwnerLinks = existing.OwnerLinks;

        return refreshed;
    }

    /// <summary>
    /// Records the owners named in the current request, leaving every other owner and
    /// their playtime untouched.
    /// </summary>
    /// <returns>True when something actually changed, so callers can skip no-op writes.</returns>
    public static bool ApplyOwnership(
        GameDetails game,
        int appId,
        IReadOnlyDictionary<string, List<int>> ownedGamesBySteamId,
        IReadOnlyDictionary<string, Dictionary<int, UserPlaytimeData>> playtimeBySteamId)
    {
        ArgumentNullException.ThrowIfNull(game);

        game.OwnedBy ??= new OwnedBy();
        game.OwnedBy.SteamId ??= [];
        game.PlaytimeByUser ??= [];

        var changed = false;

        foreach (var (steamId, ownedAppIds) in ownedGamesBySteamId)
        {
            if (!ownedAppIds.Contains(appId)) continue;

            if (!LibraryLinks(game).Any(link => link.SteamId == steamId && IsSteam(link)))
            {
                game.OwnedBy.LibraryOwners ??= LibraryLinks(game).ToList();
                game.OwnedBy.LibraryOwners.Add(new OwnerLink(steamId, "Steam"));
                changed = true;
            }

            if (!game.OwnedBy.SteamId.Contains(steamId))
            {
                game.OwnedBy.SteamId.Add(steamId);
                changed = true;
            }

            if (playtimeBySteamId.TryGetValue(steamId, out var byAppId)
                && byAppId.TryGetValue(appId, out var playtime))
            {
                // Only a real difference counts as a change; the previous code flagged
                // every game as dirty on every run and rewrote the whole collection.
                if (!Equals(game.PlaytimeByUser.GetValueOrDefault(steamId), playtime))
                {
                    game.PlaytimeByUser[steamId] = playtime;
                    changed = true;
                }
            }
        }

        return changed;
    }
}
