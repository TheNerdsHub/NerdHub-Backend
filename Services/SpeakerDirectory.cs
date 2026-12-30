using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

// Admin counts span current and archived quotes. Neither the full directory nor
// its counts belong in the member-facing filter response.
internal sealed class SpeakerDirectory
{
    private readonly QuoteLabels _labels;
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _groupCounts = new();

    public SpeakerDirectory(QuoteAliases book, IEnumerable<List<string>> rows)
    {
        _labels = new QuoteLabels(book, []);
        var seen = new HashSet<string>();
        foreach (var row in rows)
        {
            seen.Clear();
            foreach (var name in _labels.Speakers(row))
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                _counts[name] = _counts.GetValueOrDefault(name) + 1;
                if (_labels.GroupFor(name) is { } group && seen.Add(group.Id))
                    _groupCounts[group.Id] = _groupCounts.GetValueOrDefault(group.Id) + 1;
            }
        }
    }

    public IEnumerable<KeyValuePair<string, int>> Speakers => _counts.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase);
    public IEnumerable<SpeakerGroup> Groups => _labels.Groups.OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase);
    public int Count(SpeakerGroup group) => _groupCounts.GetValueOrDefault(group.Id);

    public string? ValidateMerge(string source, string target)
    {
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
            || !_counts.Keys.Contains(source, StringComparer.Ordinal)
            || !_counts.Keys.Contains(target, StringComparer.Ordinal))
            return "Choose two different speakers from the list.";
        if (_labels.GroupFor(source) is { } first && _labels.GroupFor(target) is { } second && first.Id != second.Id)
            return "These speakers belong to different groups. Remove one from its group before merging.";
        return null;
    }

    public string? Edit(SpeakerGroupEdit edit, List<SpeakerGroup> groups, out SpeakerGroup? saved)
    {
        saved = null;
        var previous = groups.FirstOrDefault(group => group.Id == edit.Id);
        if (edit.Id != null && previous == null) return "This group does not exist.";
        var name = edit.Name.Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl))
            return "Enter a group name of 1 to 80 characters.";
        if (groups.Any(group => group.Id != edit.Id && string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
            return "A group already uses this name.";

        // Keep the original membership keys on rename and unrelated edits so
        // undoing a merge also restores the prior membership of each person.
        var originals = (previous?.Members ?? []).ToLookup(_labels.Speaker, StringComparer.OrdinalIgnoreCase);
        var members = new List<string>();
        foreach (var member in edit.Members.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(member)) return "Choose speakers from the list.";
            if (originals.Contains(member))
            {
                members.AddRange(originals[member]);
                continue;
            }
            if (!_counts.ContainsKey(member)) return "Choose speakers from the list.";
            if (_labels.GroupFor(member) is { } other)
                return $"“{member}” already belongs to “{other.Name}”. Remove them from that group first.";
            members.Add(member);
        }
        saved = new SpeakerGroup(edit.Id ?? ObjectId.GenerateNewId().ToString(), name, members);
        if (previous != null) groups.Remove(previous);
        groups.Add(saved);
        return null;
    }
}
