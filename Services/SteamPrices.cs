using System.Text.Json;
using NerdHub.Models;
using NerdHub.Models.Steam;

namespace NerdHub.Services;

public sealed class SteamStoreRegion
{
    public SteamStoreRegion(IConfiguration configuration)
    {
        Country = (configuration["Steam:StoreCountry"] ?? "us").Trim().ToLowerInvariant();
        Currency = (configuration["Steam:StoreCurrency"] ?? "USD").Trim().ToUpperInvariant();
        if (Country.Length != 2 || Currency.Length != 3 ||
            !Country.All(char.IsAsciiLetter) || !Currency.All(char.IsAsciiLetter))
            throw new InvalidOperationException("Set Steam store country and currency to valid two- and three-letter codes.");
    }

    public string Country { get; }
    public string Currency { get; }
}

internal static class SteamPrices
{
    // A missing batch, malformed price or currency mismatch says nothing about store availability.
    public static bool StoreLookupFailed(JsonElement root, int appId) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(appId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var app) &&
        app.ValueKind == JsonValueKind.Object &&
        app.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False;

    public static bool IsValid(PriceOverview price, string currency) =>
        string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase) &&
        price is { Final: >= 0, Initial: >= 0, DiscountPercent: >= 0 and <= 100 };

    public static (PriceOverview? Price, string Status) Read(JsonElement root, int appId, bool isFree, string currency)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(appId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var app) ||
            app.ValueKind != JsonValueKind.Object ||
            !app.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
            !app.TryGetProperty("data", out var data))
            return (null, PriceObservation.Failed);

        if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 0)
            return NoPrice(isFree);
        if (data.ValueKind != JsonValueKind.Object)
            return (null, PriceObservation.Failed);
        if (!data.TryGetProperty("price_overview", out var value))
            return NoPrice(isFree);
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("initial", out _) || !value.TryGetProperty("final", out _))
            return (null, PriceObservation.Failed);

        try
        {
            var price = value.Deserialize<SteamPriceOverview>(SteamJson.Options).ToPriceOverview();
            if (price is null || !IsValid(price, currency)) return (null, PriceObservation.Failed);
            price.Currency = currency;
            return (price, PriceObservation.Priced);
        }
        catch (JsonException)
        {
            return (null, PriceObservation.Failed);
        }
    }

    public static (PriceOverview? Price, string Status) NoPrice(bool isFree) =>
        (null, isFree ? PriceObservation.Free : PriceObservation.Unavailable);
}
