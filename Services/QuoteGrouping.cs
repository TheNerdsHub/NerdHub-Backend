using NerdHub.Models;

namespace NerdHub.Services;

// Only this projection is needed to order the full result set. Quote text is fetched
// for the visible window of 48 cards after groups and their sizes are known.
public sealed record QuoteHeader(string Id, DateTime Timestamp, List<string> Persons, string Submitter,
    string DiscordUserId, string Channel);
public sealed record QuotePlacement(string Id, QuoteGroup? Group);

public static class QuoteGrouping
{
    public static List<QuotePlacement> Order(IEnumerable<QuoteHeader> headers, QuoteQuery query, QuoteLabels labels)
    {
        string Logger(QuoteHeader row) => labels.Logger(row.DiscordUserId, row.Submitter);
        string? FirstSpeaker(QuoteHeader row) => row.Persons.Count == 0 ? null : labels.Speaker(row.Persons[0]);
        var sorted = query.Sort switch
        {
            "submitter" => headers.OrderBy(Logger, StringComparer.OrdinalIgnoreCase),
            "quotedPersons" => headers.OrderBy(FirstSpeaker, StringComparer.OrdinalIgnoreCase),
            _ => headers.OrderBy(row => row.Timestamp)
        };
        var ordered = sorted.ThenBy(row => row.Id, StringComparer.Ordinal);
        var entries = query.Descending ? ordered.Reverse() : ordered.AsEnumerable();
        if (query.GroupBy is null) return entries.Select(row => new QuotePlacement(row.Id, null)).ToList();

        IEnumerable<(string Label, string Id)> Placements()
        {
            var selected = query.Persons.Select(name => labels.Speaker(name.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in entries)
            {
                if (query.GroupBy == "channel")
                    yield return (string.IsNullOrEmpty(row.Channel) ? "Unknown Channel" : row.Channel, row.Id);
                else if (query.GroupBy == "submitter")
                {
                    var logger = Logger(row);
                    yield return (string.IsNullOrEmpty(logger) ? "Unknown" : logger, row.Id);
                }
                else if (row.Persons.Count == 0)
                    yield return ("Unknown", row.Id);
                else
                {
                    // Reuse one set to collapse aliases in each conversation.
                    seen.Clear();
                    foreach (var original in row.Persons)
                    {
                        var name = labels.Speaker(original);
                        if ((selected.Count == 0 || selected.Contains(name)) && seen.Add(name))
                            yield return (name, row.Id);
                    }
                }
            }
        }

        // GroupBy preserves both the first appearance of each group and the order within
        // it. A conversation appears once per participating speaker, once in the total.
        var groups = Placements().GroupBy(item => item.Label, item => item.Id, StringComparer.OrdinalIgnoreCase);
        if (query.Sort == QuoteQuery.SortByQuoteCount)
            groups = (query.Descending ? groups.OrderByDescending(group => group.Count()) : groups.OrderBy(group => group.Count()))
                .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase);
        else if (query.GroupBy == "quotedPersons" && query.Sort == "quotedPersons")
            groups = query.Descending
                ? groups.OrderByDescending(group => group.Key, StringComparer.OrdinalIgnoreCase)
                : groups.OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        return groups.SelectMany(group =>
        {
            var info = new QuoteGroup(group.Key, group.Count());
            return group.Select(id => new QuotePlacement(id, info));
        }).ToList();
    }
}
