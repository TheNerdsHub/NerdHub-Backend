namespace NerdHub.Models;

/// <summary>Aliases for compatibility checks only. Preserve import IDs, labels and distinct platform generations.</summary>
internal static class StoreNames
{
    public static string Canonical(string? name)
    {
        var label = name?.Trim() ?? "";
        var key = string.Concat(label.Where(c => !char.IsWhiteSpace(c) && c is not ('.' or '-' or '_')))
            .ToLowerInvariant();
        return key switch
        {
            "steam" or "steamstore" => "Steam",
            "epic" or "epicgames" or "epicgamestore" or "epicgamesstore" or "egs" => "Epic Games Store",
            "gog" or "gogcom" or "goodoldgames" => "GOG",
            "itch" or "itchio" => "itch.io",
            "xbox" or "xboxstore" => "Xbox",
            "ps" or "psn" or "psstore" or "playstation" or "playstationstore" or "playstationnetwork" => "PlayStation",
            "ps4" or "playstation4" => "PlayStation 4",
            "ps5" or "playstation5" => "PlayStation 5",
            "switch" or "nintendoswitch" => "Nintendo Switch",
            "windowsstore" or "microsoftstore" => "Microsoft Store",
            "googleplay" or "googleplaystore" => "Google Play",
            "appstore" or "appleappstore" or "iosappstore" => "App Store",
            "humble" or "humblestore" or "humblebundle" => "Humble Bundle",
            "greenmangaming" or "gmg" => "Green Man Gaming",
            "metaquest" or "oculus" => "Meta Quest",
            _ => label
        };
    }

    public static string[]? Distinct(string[]? stores) =>
        stores?.Select(Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
