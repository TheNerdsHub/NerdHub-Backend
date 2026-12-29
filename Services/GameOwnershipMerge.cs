using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Reads imported and editor-linked copies, including legacy ownership records.</summary>
internal static class GameOwnershipMerge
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
}
