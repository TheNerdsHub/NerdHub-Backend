namespace NerdHub.Models;

/// <summary>
/// Optional filtering and paging for the game list. Every field is optional, so the
/// default request still returns the whole list and existing clients are unaffected.
/// </summary>
public class GameListQuery
{
    /// <summary>Case-insensitive exact match on a genre name, e.g. "Action".</summary>
    public string? Genre { get; set; }

    /// <summary>One of "windows", "mac", or "linux".</summary>
    public string? Platform { get; set; }

    /// <summary>Number of games to skip. Ignored when zero or negative.</summary>
    public int Skip { get; set; }

    /// <summary>Maximum games to return. Ignored when zero or negative, meaning "all".</summary>
    public int Take { get; set; }
}
