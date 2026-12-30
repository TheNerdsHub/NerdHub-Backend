namespace NerdHub.Models;

public class QuoteQuery
{
    public const int PageSize = 48;
    public const string SortByQuoteCount = "quoteCount";

    public string? GuildId { get; set; }
    public string? Quote { get; set; }
    public string? Search { get; set; }
    public string? GroupBy { get; set; }
    public string[] Persons { get; set; } = [];
    public string[] SpeakerGroups { get; set; } = [];
    public string[] Submitters { get; set; } = [];
    public string[] Channels { get; set; } = [];
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? Before { get; set; }
    public string Sort { get; set; } = "timestamp";
    public bool Descending { get; set; } = true;
    public bool IncludeTotal { get; set; } = true;
    public int Page { get; set; } = 1;
}
