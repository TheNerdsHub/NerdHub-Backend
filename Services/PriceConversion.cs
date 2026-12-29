using System.Globalization;

namespace NerdHub.Services;

public static class PriceConversion
{
    /// <summary>
    /// Formats a minor-unit (cent) amount as USD. Written out rather than using "C2"
    /// because the project builds with InvariantGlobalization, where currency formatting
    /// yields the generic ¤ sign instead of "$".
    /// </summary>
    public static string FormatUsd(decimal minorUnits) =>
        "$" + (minorUnits / 100m).ToString("0.00", CultureInfo.InvariantCulture);
}
