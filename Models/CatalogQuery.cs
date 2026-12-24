namespace NerdHub.Models;

public class CatalogQuery
{
    public const int PageSize = 48;

    public string? Search { get; set; }
    public string[] Genres { get; set; } = [];
    public string[] Categories { get; set; } = [];
    public string[] Owners { get; set; } = [];
    public string Sort { get; set; } = "owners";
    public bool Descending { get; set; } = true;
    public bool HideNoPrice { get; set; }
    public bool OnlyOnSale { get; set; }
    public bool MultiOwner { get; set; }
    public bool IncludeTotal { get; set; } = true;
    public int Page { get; set; } = 1;
}

public record PageResult<T>(List<T> Items, long? Total, bool HasMore = false, long? UnfilteredTotal = null);
