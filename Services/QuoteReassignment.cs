using MongoDB.Driver;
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
    // Correction previews need neither Discord metadata nor the full history.
    public static readonly ProjectionDefinition<Quote> Fields = Builders<Quote>.Projection
        .Include(q => q.Id).Include(q => q.Archived).Include(q => q.IngestedAt)
        .Include(q => q.QuotedPersons).Include(q => q.QuoteText).Include(q => q.SpeakerRevision);

    public static string Name(string? input)
    {
        var name = input?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 128 ||
            name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("Enter a single-line name of up to 128 characters for every speaker.");
        return name;
    }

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
            var name = Name(entry?.Name);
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

        return Dialogue(quote, labels, names.Values.ToList(), byLabel, request.UpdateDialogue);
    }

    // A bulk edit targets a stored name, never an alias or a substring. Preserve
    // every other speaker, even if two unrelated names differ only by case.
    public static SpeakerPreview? Replace(Quote quote, QuoteLabels labels, string source, string target, bool updateDialogue)
    {
        if (!quote.QuotedPersons.Contains(source, StringComparer.Ordinal)) return null;
        var existing = quote.QuotedPersons.FirstOrDefault(name =>
            name != source && string.Equals(name, target, StringComparison.OrdinalIgnoreCase));
        var persons = new List<string>();
        var byLabel = new Dictionary<string, string?>(StringComparer.Ordinal);
        var keptExisting = false;
        foreach (var name in quote.QuotedPersons)
        {
            if (name != source)
            {
                byLabel[name] = name;
                if (string.Equals(name, existing, StringComparison.OrdinalIgnoreCase))
                {
                    if (keptExisting) continue;
                    keptExisting = true;
                }
                persons.Add(name);
                continue;
            }
            // If the destination already speaks here, keep its spelling and
            // position. Repeated occurrences of the source collapse into one.
            if (byLabel.TryAdd(name, existing ?? target) && existing == null) persons.Add(target);
        }
        return Dialogue(quote, labels, persons, byLabel, updateDialogue);
    }

    private static SpeakerPreview Dialogue(Quote quote, QuoteLabels labels, List<string> persons,
        Dictionary<string, string?> byLabel, bool updateDialogue)
    {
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
            if (!known || !quoted || replacement == null || replacement.Contains(':') || !updateDialogue)
            {
                if (known || quoted || words.StartsWith("\"") || words.StartsWith("“")) review.Add(i + 1);
                continue;
            }
            // Slice only the exact prefix. Keep speech, spacing, punctuation and line endings byte-for-byte.
            lines[i] = replacement + line[colon..];
            changed.Add(i + 1);
        }

        if (changed.Count == 0 && quote.QuotedPersons.SequenceEqual(persons))
            throw new ArgumentException("Change at least one speaker before previewing.");
        return new(persons, labels.Speakers(persons), string.Join('\n', lines), changed, review);
    }

    // The comparison and both field updates share one document write with its
    // audit entry. Missing revision and speaker fields occur on older imports.
    public static UpdateOneModel<Quote> Write(Quote before, SpeakerPreview after, string actor, string? issuer, DateTime at)
    {
        var filter = Builders<Quote>.Filter;
        var revision = filter.Eq(q => q.SpeakerRevision, before.SpeakerRevision);
        if (before.SpeakerRevision == 0) revision |= filter.Exists(q => q.SpeakerRevision, false);
        var speakers = filter.Eq(q => q.QuotedPersons, before.QuotedPersons);
        if (before.QuotedPersons.Count == 0) speakers |= filter.Exists(q => q.QuotedPersons, false);
        var original = filter.Eq(q => q.Id, before.Id) & revision &
            (before.Archived ? filter.Eq(q => q.Archived, true) : filter.Ne(q => q.Archived, true)) &
            speakers & filter.Eq(q => q.QuoteText, before.QuoteText) & filter.Eq(q => q.IngestedAt, before.IngestedAt);
        var history = new SpeakerCorrection(actor, issuer, at, before.SpeakerRevision, before.QuotedPersons, before.QuoteText);
        var update = Builders<Quote>.Update.Set(q => q.QuotedPersons, after.QuotedPersons)
            .Set(q => q.QuoteText, after.QuoteText)
            .Inc(q => q.SpeakerRevision, 1)
            .Push(q => q.SpeakerHistory!, history);
        return new(original, update);
    }
}
