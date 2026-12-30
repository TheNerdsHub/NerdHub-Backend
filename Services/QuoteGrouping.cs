using NerdHub.Models;

namespace NerdHub.Services;

// The paged API can order the full result set without fetching every quote body.
public sealed record QuoteHeader(string Id, DateTime Timestamp, List<string> Persons, string Submitter,
    string DiscordUserId, string Channel);
public sealed record QuotePlacement(string Id, QuoteGroup? Group);

public static class QuoteGrouping
{
    public static QuoteLibrary Library(List<Quote> quotes, QuoteQuery query, QuoteLabels labels, long unfilteredTotal)
    {
        var headers = quotes.Select(q => new QuoteHeader(q.Id!, q.Timestamp, q.QuotedPersons, q.Submitter,
            q.DiscordUserId, q.ChannelName));
        var items = quotes.Select(q => new QuoteCard(q.Id!, q.QuoteText, labels.Speakers(q.QuotedPersons),
            labels.Logger(q.DiscordUserId, q.Submitter), q.Timestamp, q.GuildId, q.ChannelId, q.ChannelName, q.MessageId)).ToArray();
        var indexes = items.Select((item, index) => (item.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        var groups = Groups(Sorted(headers, query, labels), query, labels)
            .Select(group => new QuoteLibraryGroup(group.Key, group.Select(id => indexes[id]).ToArray())).ToArray();
        return new QuoteLibrary(items, groups, unfilteredTotal);
    }

    public static List<QuotePlacement> Order(IEnumerable<QuoteHeader> headers, QuoteQuery query, QuoteLabels labels)
    {
        var entries = Sorted(headers, query, labels);
        if (query.GroupBy is null) return entries.Select(row => new QuotePlacement(row.Id, null)).ToList();
        return Groups(entries, query, labels).SelectMany(group =>
        {
            var info = new QuoteGroup(group.Key, group.Count());
            return group.Select(id => new QuotePlacement(id, info));
        }).ToList();
    }

    private static IEnumerable<QuoteHeader> Sorted(IEnumerable<QuoteHeader> headers, QuoteQuery query, QuoteLabels labels)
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
        return query.Descending ? ordered.Reverse() : ordered;
    }

    private static IEnumerable<IGrouping<string, string>> Groups(IEnumerable<QuoteHeader> entries, QuoteQuery query, QuoteLabels labels)
    {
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
                    var logger = labels.Logger(row.DiscordUserId, row.Submitter);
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

        return groups;
    }
}
