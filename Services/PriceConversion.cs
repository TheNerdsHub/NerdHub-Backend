using System.Globalization;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>
/// Steam reports prices in the currency's minor unit (cents), as integers: 1999 is $19.99.
/// Both facts were previously lost — the conversion divided by the exchange rate instead
/// of multiplying, and formatted the raw cent count as if it were dollars, so a CAD 26.99
/// game surfaced as "$3697.00".
/// </summary>
public static class PriceConversion
{
    /// <summary>
    /// Rates beyond this are treated as bad data rather than a real exchange rate.
    /// No currency is worth more than a few USD per unit.
    /// </summary>
    private const decimal MaxPlausibleRateToUsd = 100m;

    public static bool IsPlausibleRate(decimal rate) =>
        rate > 0m && rate <= MaxPlausibleRateToUsd;

    /// <summary>
    /// Converts a price in <paramref name="rate"/>'s source currency into USD, in place.
    /// </summary>
    /// <param name="rate">
    /// USD per one unit of the source currency, i.e. exchangerate-api's
    /// <c>/latest/{source}</c> → <c>rates["USD"]</c>. Multiplying by this converts
    /// *to* USD; the old code divided, which inflated every foreign price.
    /// </param>
    public static bool TryConvertToUsd(PriceOverview price, decimal rate)
    {
        ArgumentNullException.ThrowIfNull(price);

        if (!IsPlausibleRate(rate)) return false;

        price.Initial = Math.Round(price.Initial * rate, MidpointRounding.AwayFromZero);
        price.Final = Math.Round(price.Final * rate, MidpointRounding.AwayFromZero);
        price.Currency = "USD";
        price.InitialFormatted = FormatUsd(price.Initial);
        price.FinalFormatted = FormatUsd(price.Final);

        return true;
    }

    /// <summary>
    /// Formats a minor-unit (cent) amount as USD. Written out rather than using "C2"
    /// because the project builds with InvariantGlobalization, where currency formatting
    /// yields the generic ¤ sign instead of "$".
    /// </summary>
    public static string FormatUsd(decimal minorUnits) =>
        "$" + (minorUnits / 100m).ToString("0.00", CultureInfo.InvariantCulture);
}
