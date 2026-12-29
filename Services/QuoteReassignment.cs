using NerdHub.Models;

namespace NerdHub.Services;

// Original indexes disambiguate a replacement from a removal followed by an
// addition. Never infer a dialogue mapping from the positions in the new list.
public sealed record AssignedSpeaker(int? SourceIndex, string Name);
public sealed record ReassignSpeakers(long? Revision, long? AliasRevision, AssignedSpeaker[] Speakers, bool UpdateDialogue);
internal sealed record SpeakerPreview(List<string> QuotedPersons, List<string> ResolvedPersons,
    string QuoteText, List<int> ChangedLines, List<int> ReviewLines);

internal static class QuoteReassignment
{
    public static SpeakerPreview Preview(Quote quote, QuoteLabels labels, ReassignSpeakers request)
    {
        // An explicitly empty list clears the last incorrect attribution. The
        // archive and Discord already show an empty speaker list as Unknown.
        if (request.Speakers is not { Length: <= 128 })
            throw new ArgumentException("Supply a list of up to 128 speakers.");

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var replacements = new Dictionary<int, string>();
        foreach (var entry in request.Speakers)
        {
            var name = entry?.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 128 ||
                name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                throw new ArgumentException("Enter a single-line name of up to 128 characters for every speaker.");
            names.TryAdd(name, name);
            if (entry!.SourceIndex is { } source && (source < 0 || source >= quote.QuotedPersons.Count ||
                !replacements.TryAdd(source, names[name])))
                throw new ArgumentException("Each original speaker can be replaced only once.");
        }

        var byLabel = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var index = 0; index < quote.QuotedPersons.Count; index++)
        {
            var original = quote.QuotedPersons[index];
            var replacement = replacements.GetValueOrDefault(index);
            if (!byLabel.TryAdd(original, replacement) && byLabel[original] != replacement)
                byLabel[original] = null; // The same byline has more than one possible destination.
        }

        var changed = new List<int>();
        var review = new List<int>();
        var lines = quote.QuoteText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var prefix = line[..colon];
            var words = line.AsSpan(colon + 1).Trim();
            var quoted = words.Length >= 2 && (words[0], words[^1]) is ('"', '"') or ('“', '”');
            var known = byLabel.TryGetValue(prefix, out var replacement);
            if (known && replacement == prefix) continue;
            if (!known || !quoted || replacement == null || replacement.Contains(':') || !request.UpdateDialogue)
            {
                if (known || quoted || words.StartsWith("\"") || words.StartsWith("“")) review.Add(i + 1);
                continue;
            }
            // Slice only the exact prefix. Keep speech, spacing, punctuation and line endings byte-for-byte.
            lines[i] = replacement + line[colon..];
            changed.Add(i + 1);
        }

        var persons = names.Values.ToList();
        if (changed.Count == 0 && quote.QuotedPersons.SequenceEqual(persons))
            throw new ArgumentException("Change at least one speaker before previewing.");
        return new(persons, labels.Speakers(persons), string.Join('\n', lines), changed, review);
    }
}
