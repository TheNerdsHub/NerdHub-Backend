using System.Text.RegularExpressions;
using NerdHub.Models;

namespace NerdHub.Services;

internal static partial class GameMergeSuggestions
{
    private sealed record ReviewEdition(GameDetails Game, Candidate Root, string Title);

    // Both providers also point demos, DLC and other products at a parent. A
    // parent alone is not evidence of a mod. Keep the original editions for
    // Party Play, even when the suggested merge operates on two larger groups.
    private static Dictionary<string, GameMergeSuggestion> FindMods(
        List<ReviewEdition> editions, HashSet<string> ignored, PlatformMap platforms)
    {
        var bases = editions.Where(item => IsBase(item.Game)).ToArray();
        var steam = bases.Where(item => item.Game.Appid > 0).ToLookup(item => item.Game.Appid!.Value);
        var igdb = bases.Where(item => item.Game.IgdbId > 0).ToLookup(item => item.Game.IgdbId!.Value);
        var titles = bases.ToLookup(item => item.Title, StringComparer.Ordinal);
        var configured = bases.Where(item => !string.IsNullOrWhiteSpace(item.Game.PartyPlay?.Mod?.Name))
            .ToLookup(item => Normalize(item.Game.PartyPlay!.Mod!.Name!), StringComparer.Ordinal);
        var results = new Dictionary<string, GameMergeSuggestion>();

        foreach (var item in editions)
        {
            var game = item.Game;
            var type = game.Type?.Trim().ToLowerInvariant();
            var kind = game.IgdbType?.Trim().ToLowerInvariant();
            if (type is not (null or "" or "game" or "mod") || kind is not (null or "" or "mod")) continue;
            var declared = type == "mod" || kind == "mod";
            // Manual and imported entries often have only the mod's own name.
            // Permit an exact configured name, but don't override a provider
            // that identifies an independent game or a different parent.
            var named = string.IsNullOrEmpty(type) && string.IsNullOrEmpty(kind) &&
                game.FullGame == null && game.IgdbParentId is not > 0 && configured.Contains(item.Title);
            if (!declared && !named && !item.Title.Contains("MOD", StringComparison.Ordinal)) continue;
            var words = item.Title.Split(' ');
            if (!declared && !named && !words.Contains("MOD") && !words.Contains("MODIFICATION")) continue;
            if (words.Any(word => word is "STANDALONE" or "DLC" or "DEMO" or "SOUNDTRACK" or "TOOLS") ||
                item.Title.Contains("STAND ALONE", StringComparison.Ordinal)) continue;

            // A known ID that is missing or points to two editions is a reason
            // to skip this pair. Never substitute an unrelated namesake.
            ReviewEdition? parent;
            string evidence;
            if (game.FullGame?.AppId is > 0)
            {
                parent = Unique(steam[game.FullGame.AppId]);
                if (game.IgdbParentId > 0 && parent?.Game.IgdbId != game.IgdbParentId) continue;
                evidence = "steam";
            }
            else if (game.IgdbParentId is > 0)
            {
                parent = Unique(igdb[game.IgdbParentId.Value]);
                evidence = "igdb";
            }
            else if (!string.IsNullOrWhiteSpace(game.FullGame?.Name))
            {
                parent = Unique(titles[WithoutPlatform(Normalize(game.FullGame.Name), platforms.MergeSuffixes)]);
                evidence = "parentName";
            }
            else if (configured.Contains(item.Title))
            {
                parent = Unique(configured[item.Title]);
                evidence = "partyPlay";
            }
            else
            {
                // A Steam game with no parent can be a standalone release
                // whose name still ends in "Mod". Require stronger evidence.
                if (!declared && game.Appid > 0 && type == "game" && game.NeedsSteamMetadata != true) continue;
                parent = Unique(ParentTitles(item, declared).Distinct().SelectMany(title => titles[title]));
                evidence = "title";
            }
            if (parent == null || parent.Root == item.Root) continue;
            var key = GameMergeDismissal.Key(item.Root.Game.Id, parent.Root.Game.Id);
            if (ignored.Contains(key)) continue;
            var match = new GameModMatch(ToEntry(game), ToEntry(parent.Game), evidence);
            if (!results.TryGetValue(key, out var existing) || Confidence(evidence) > Confidence(existing.Mod!.Evidence))
                results[key] = new(ToEntry(item.Root.Game), ToEntry(parent.Root.Game), GameMergeSuggestion.ModMatch) { Mod = match };
        }
        return results;

        static int Confidence(string evidence) => evidence switch
        {
            "steam" or "igdb" => 3, "partyPlay" or "parentName" => 2, _ => 1
        };

        static ReviewEdition? Unique(IEnumerable<ReviewEdition> matches) =>
            matches.Take(2).ToArray() is [var only] ? only : null;

        static bool IsBase(GameDetails game) =>
            game.Type?.Trim().ToLowerInvariant() is null or "" or "game" &&
            game.IgdbType?.Trim().ToLowerInvariant() is null or "" or "main game" or "remake" or "remaster" or "port" &&
            game.FullGame?.AppId is not > 0 && game.IgdbParentId is not > 0;
    }

    [GeneratedRegex(@"\b(?:MOD|MODIFICATION) FOR ")]
    private static partial Regex ModFor();

    // Only try whole, unambiguous base titles. A common first word, a store
    // match, "mod support" in a description or a shared franchise is insufficient.
    private static IEnumerable<string> ParentTitles(ReviewEdition item, bool declared)
    {
        var title = item.Title;
        // Keep "for" inside the title, as in "A Mod for Need for Speed".
        var explicitBase = ModFor().Match(title);
        if (explicitBase.Success)
        {
            yield return title[(explicitBase.Index + explicitBase.Length)..];
            yield break;
        }
        var marker = title.IndexOf(" FOR ", StringComparison.Ordinal);
        if (declared && marker >= 0)
        {
            yield return title[(marker + 5)..];
            yield break;
        }
        var suffix = title.EndsWith(" MOD", StringComparison.Ordinal) ? 4 :
            title.EndsWith(" MODIFICATION", StringComparison.Ordinal) ? 13 : 0;
        if (!declared && suffix == 0) yield break;
        var name = item.Game.Name!;
        var cut = Math.Max(name.LastIndexOf(" - ", StringComparison.Ordinal), name.LastIndexOfAny([':', '–', '—', '(']));
        if (cut > 0) yield return Normalize(name[..cut]);
        if (suffix == 0) yield break;
        var stem = title[..^suffix];
        yield return stem;
        foreach (var kind in new[] { " CO OP", " COOP", " MULTIPLAYER", " VR", " ONLINE", " SPLIT SCREEN" })
            if (stem.EndsWith(kind, StringComparison.Ordinal)) yield return stem[..^kind.Length];
    }
}
