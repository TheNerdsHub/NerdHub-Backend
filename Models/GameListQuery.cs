namespace NerdHub.Models;

/// <summary>
/// Optional filtering and bounded paging for the legacy game list.
/// </summary>
public class GameListQuery
{
    /// <summary>Case-insensitive exact match on a genre name, e.g. "Action".</summary>
    public string? Genre { get; set; }

    /// <summary>A configured platform or system label, an alias, or an exact unreviewed platform name.</summary>
    public string? Platform { get; set; }

    /// <summary>Number of games to skip. Ignored when zero or negative.</summary>
    public int Skip { get; set; }

    /// <summary>Maximum games to return. Defaults to 100 and caps at 200.</summary>
    public int Take { get; set; }
    internal int PageSize => Take > 0 ? Math.Min(Take, 200) : 100;
}
