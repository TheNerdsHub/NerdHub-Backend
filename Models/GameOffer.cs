namespace NerdHub.Models;

/// <summary>A store and region travel with every price, including discounted party purchases.</summary>
public sealed record GameOffer(string Store, PriceOverview? Price, string Status, string? Country,
    DateTime? ObservedAt, DateTime? Expiry, string? Url)
{
    public bool Current => Status is PriceObservation.Free or PriceObservation.Priced;
}
