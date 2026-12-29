using System.ComponentModel.DataAnnotations;

namespace NerdHub.Models;

public class CatalogQuery
{
    public const int PageSize = 48;

    public string? Search { get; set; }
    public string[] Genres { get; set; } = [];
    public string[] Categories { get; set; } = [];
    public string[] Owners { get; set; } = [];
    public string[] AvailableOn { get; set; } = [];
    public string[] AvailableFrom { get; set; } = [];
    public string[] OwnedOn { get; set; } = [];
    internal bool HasAvailabilityFilters => AvailableOn.Length != 0 || AvailableFrom.Length != 0 || OwnedOn.Length != 0;
    public string Sort { get; set; } = "owners";
    public bool Descending { get; set; } = true;
    public bool HideNoPrice { get; set; }
    public bool OnlyOnSale { get; set; }
    public bool MultiOwner { get; set; }
    [Range(2, int.MaxValue)] public int? PartyPlayers { get; set; }
    [RegularExpression("online|remote|local|wireless|lan")] public string? PartyConnection { get; set; }
    [RegularExpression("native|modded|unverified")] public string? PartyMode { get; set; }
    public bool PartySingleCopy { get; set; }
    public bool PartyCrossplay { get; set; }

    internal bool HasPartyFilters => PartyPlayers.HasValue || PartyConnection != null || PartyMode != null ||
        PartySingleCopy || PartyCrossplay;
    public bool IncludeTotal { get; set; } = true;
    public int Page { get; set; } = 1;
}

public record PageResult<T>(List<T> Items, long? Total, bool HasMore = false, long? UnfilteredTotal = null);
