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
        var selected = labels.Speakers(query.Persons.Select(person => person.Trim()));
        var rows = headers.Select(header => header with
        {
            Persons = labels.Speakers(header.Persons),
            Submitter = labels.Logger(header.DiscordUserId, header.Submitter)
        });
        var sorted = query.Sort switch
        {
            "submitter" => rows.OrderBy(row => row.Submitter, StringComparer.OrdinalIgnoreCase),
            "quotedPersons" => rows.OrderBy(row => row.Persons.FirstOrDefault(), StringComparer.OrdinalIgnoreCase),
            _ => rows.OrderBy(row => row.Timestamp)
        };
        var ordered = sorted.ThenBy(row => row.Id, StringComparer.Ordinal);
        var entries = query.Descending ? ordered.Reverse() : ordered.AsEnumerable();
        if (query.GroupBy is null) return entries.Select(row => new QuotePlacement(row.Id, null)).ToList();

        IEnumerable<string> Groups(QuoteHeader row) => query.GroupBy switch
        {
            "channel" => [string.IsNullOrEmpty(row.Channel) ? "Unknown Channel" : row.Channel],
            "submitter" => [string.IsNullOrEmpty(row.Submitter) ? "Unknown" : row.Submitter],
            _ when row.Persons.Count == 0 => ["Unknown"],
            _ when selected.Count == 0 => row.Persons,
            _ => row.Persons.Where(name => selected.Contains(name, StringComparer.OrdinalIgnoreCase))
        };

        // GroupBy preserves both the first appearance of each group and the order within
        // it. A conversation appears once per participating speaker, once in the total.
        var groups = entries.SelectMany(row => Groups(row).Select(label => (label, row.Id)))
            .GroupBy(item => item.label, StringComparer.OrdinalIgnoreCase);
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
            return group.Select(item => new QuotePlacement(item.Id, info));
        }).ToList();
    }
}
