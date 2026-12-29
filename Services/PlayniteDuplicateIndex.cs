using System.Text;
using MongoDB.Bson;

namespace NerdHub.Services;

internal sealed class PlayniteDuplicateIndex
{
    private readonly Dictionary<string, List<Match>> _titles = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Segment, bool IsSuffix), List<Match>> _segments = [];
    private readonly HashSet<(int?, string?)> _identities = [];

    public bool ContainsIdentity(LibraryGame game) => _identities.Contains((game.AppId, game.Key));

    public void Add(string name, string? source, string? platform, int? appId, string? key, ObjectId? id = null)
    {
        if (appId is not null) _identities.Add((appId, null));
        if (key is not null) _identities.Add((null, key));
        var title = Normalize(name);
        if (title.Length == 0) return;
        var match = new Match(title, new Candidate(name, source, platform, appId, id?.ToString()));
        Add(_titles, title, match);
        // A single edit leaves either the first or the last three characters intact.
        // Index both so an import does not compare every row with the entire catalog.
        if (title.Length >= 8)
        {
            Add(_segments, (title[..3], false), match);
            Add(_segments, (title[^3..], true), match);
        }
    }

    public Candidate[] Find(string name)
    {
        var title = Normalize(name);
        var exact = _titles.GetValueOrDefault(title) ?? [];
        if (exact.Count >= 3 || title.Length < 8)
            return exact.Take(3).Select(match => match.Game).ToArray();

        var prefix = _segments.GetValueOrDefault((title[..3], false)) ?? [];
        var suffix = _segments.GetValueOrDefault((title[^3..], true)) ?? [];
        return exact.Concat(prefix.Concat(suffix).Distinct().Where(match =>
                match.Title != title && IsCloseTitle(title, match.Title)))
            .Take(3).Select(match => match.Game).ToArray();
    }

    private static void Add<TKey>(Dictionary<TKey, List<Match>> index, TKey key, Match match) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var matches))
            index[key] = matches = [];
        matches.Add(match);
    }

    internal static int TitleMatch(string left, string right)
    {
        left = Normalize(left);
        right = Normalize(right);
        if (left.Length == 0 || right.Length == 0) return 0;
        if (left == right) return 2;
        return left.Length >= 8 && IsCloseTitle(left, right) ? 1 : 0;
    }

    internal static bool IsCloseTitle(string left, string right) =>
        IsOneEditAway(left, right) && left.Where(char.IsDigit).SequenceEqual(right.Where(char.IsDigit));

    internal static string Normalize(string value)
    {
        var result = new StringBuilder();
        foreach (var rune in value.Replace("™", "").Normalize(NormalizationForm.FormKD).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) result.Append(Rune.ToUpperInvariant(rune));
        return result.ToString();
    }

    private static bool IsOneEditAway(string left, string right)
    {
        if (left.Length > right.Length) (left, right) = (right, left);
        var difference = right.Length - left.Length;
        if (difference > 1) return false;
        var index = 0;
        while (index < left.Length && left[index] == right[index]) index++;
        if (difference == 1)
            return left.AsSpan(index).SequenceEqual(right.AsSpan(index + 1));
        if (index == left.Length) return false;
        return left.AsSpan(index + 1).SequenceEqual(right.AsSpan(index + 1)) ||
            (index + 1 < left.Length && left[index] == right[index + 1] &&
                left[index + 1] == right[index] && left.AsSpan(index + 2).SequenceEqual(right.AsSpan(index + 2)));
    }

    private sealed record Match(string Title, Candidate Game);
    internal sealed record Candidate(string Name, string? Source, string? Platform, int? AppId, string? Id);
}
