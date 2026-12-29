using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using NerdHub.Models;

namespace NerdHub.Services;

internal static partial class GameMergeSuggestions
{
    private static readonly HashSet<string> VersionWords = new(StringComparer.Ordinal)
    {
        "ALPHA", "BETA", "DEMO", "DLC", "PACK", "PROLOGUE", "PLAYTEST", "REMASTERED", "REMAKE",
        "MOD", "MODIFICATION", "SOUNDTRACK", "TEST", "TRIAL", "VR"
    };

    [GeneratedRegex(@"[^\p{L}\p{M}\p{Nd}]+")]
    private static partial Regex Separators();

    internal static IReadOnlyList<GameMergeSuggestion> Find(
        IReadOnlyList<GameDetails> games, GameMergeState state, IEnumerable<GameMergeDismissal> dismissals, PlatformMap platforms)
    {
        var roots = games.Where(game => state.Root(game.Id) == game.Id)
            .OrderBy(Authority).ThenBy(game => game.Name?.Length ?? int.MaxValue).ThenBy(game => game.Id)
            .Select((game, rank) => new Candidate(game, rank)).ToDictionary(item => item.Game.Id);
        var ignored = dismissals.Select(item => GameMergeDismissal.Key(state.Root(item.First), state.Root(item.Second)))
            .ToHashSet(StringComparer.Ordinal);
        var titles = new Dictionary<string, Dictionary<ObjectId, TitleMatch>>(StringComparer.Ordinal);
        var editions = new List<ReviewEdition>(games.Count);
        foreach (var game in games)
        {
            if (!roots.TryGetValue(state.Root(game.Id), out var root) || string.IsNullOrWhiteSpace(game.Name)) continue;
            var title = Normalize(game.Name);
            if (title.Length == 0) continue;
            var basic = WithoutPlatform(title, platforms.MergeSuffixes);
            editions.Add(new(game, root, basic));
            if (!titles.TryGetValue(basic, out var group))
                titles[basic] = group = [];
            var match = new TitleMatch(root, title, platforms.Id(Source(game), game.PlatformName));
            if (!group.TryGetValue(root.Game.Id, out var prior) || (prior.Title != basic && title == basic))
                group[root.Game.Id] = match;
        }

        var mods = FindMods(editions, ignored, platforms);
        var results = new Dictionary<ObjectId, GameMergeSuggestion>();
        foreach (var (title, group) in titles)
        {
            var ordered = group.Values.OrderBy(item => item.Root.Rank).ToArray();
            for (var index = 1; index < ordered.Length; index++)
            {
                var source = ordered[index];
                for (var target = 0; target < index; target++)
                {
                    var match = ordered[target];
                    var reason = match.Title == source.Title ? GameMergeSuggestion.Exact : GameMergeSuggestion.Platform;
                    if (Offer(source.Root, match.Root, reason)) break;
                }
            }

            // A long single-word title with one extra word on another store can be a
            // renamed edition. Keep these below the stronger matches for review.
            var separator = title.IndexOf(' ');
            if (separator < 7 || separator != title.LastIndexOf(' ')) continue;
            var extra = title[(separator + 1)..];
            if (extra.Length < 3 || extra.Any(char.IsDigit) || VersionWords.Contains(extra) ||
                !titles.TryGetValue(title[..separator], out var shorter)) continue;
            foreach (var edition in ordered)
            {
                foreach (var possible in shorter.Values.OrderBy(item => item.Root.Rank))
                {
                    if (edition.Source.Length == 0 || possible.Source.Length == 0 ||
                        edition.Source.Equals(possible.Source, StringComparison.OrdinalIgnoreCase) ||
                        edition.Root == possible.Root) continue;
                    if (Offer(edition.Root, possible.Root, GameMergeSuggestion.Similar)) break;
                }
            }
        }

        return results.Values.Concat(mods.Values).OrderBy(item => item.Reason)
            .ThenBy(item => item.Target.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Source.Id).ToArray();

        bool Offer(Candidate one, Candidate two, int reason)
        {
            var keep = one.Rank < two.Rank ? one : two;
            var merge = one.Rank < two.Rank ? two : one;
            var pair = GameMergeDismissal.Key(keep.Game.Id, merge.Game.Id);
            if (ignored.Contains(pair) || mods.ContainsKey(pair)) return false;
            if (!results.TryGetValue(merge.Game.Id, out var existing) || reason < existing.Reason ||
                (reason == existing.Reason && keep.Rank < roots[existing.Target.Id].Rank))
                results[merge.Game.Id] = new GameMergeSuggestion(ToEntry(merge.Game), ToEntry(keep.Game), reason);
            return true;
        }
    }

    internal static string Normalize(string title) =>
        Separators().Replace(title.Replace("™", "").Replace("®", "")
            .Normalize(NormalizationForm.FormKC).ToUpperInvariant(), " ").Trim();

    internal static string WithoutPlatform(string title, string[] suffixes)
    {
        foreach (var platform in suffixes)
        {
            if (!title.EndsWith(" " + platform, StringComparison.Ordinal)) continue;
            var name = title[..^(platform.Length + 1)];
            return name.EndsWith(" FOR", StringComparison.Ordinal) ? name[..^4] : name;
        }
        return title;
    }

    private static int Authority(GameDetails game)
    {
        if (game.ManualFields is { Count: > 0 } ||
            (game.Appid is null && game.LibraryGameKey is null && game.IsPlayniteImport != true)) return 0;
        return game.Appid is > 0 && game.NeedsSteamMetadata != true && game.IsPlayniteImport != true ? 1 : 2;
    }

    private static string Source(GameDetails game) => game.Appid is > 0 ? "Steam" : game.LibrarySource ?? "";
    private static GameEdition ToEntry(GameDetails game) =>
        new(game.Id, game.Appid, game.Name, game.PlatformName, game.LibrarySource) { IgdbId = game.IgdbId };

    private sealed record Candidate(GameDetails Game, int Rank);
    private sealed record TitleMatch(Candidate Root, string Title, string Source);
}

public sealed record GameMergeSuggestion(GameEdition Source, GameEdition Target, int Reason)
{
    internal const int Exact = 0;
    internal const int Platform = 1;
    internal const int Similar = 2;
    internal const int ModMatch = 3;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameModMatch? Mod { get; init; }
}

public sealed record GameModMatch(GameEdition Edition, GameEdition BaseEdition, string Evidence);

public sealed record GameMergeDismissal([property: BsonId] string Id, ObjectId First, ObjectId Second)
{
    internal static string Key(ObjectId first, ObjectId second) =>
        first.CompareTo(second) < 0 ? $"{first}:{second}" : $"{second}:{first}";
}
