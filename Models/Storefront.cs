namespace NerdHub.Models;

public sealed record Storefront(string Name, string? ProductId, string? Url, int Priority)
{
    public string Group => Priority < 100 ? "PC" : Priority < 200 ? "Console" : "Third-party PC";

    internal static Storefront? Create(string? source, string? platform, string? uid, string? url, bool retailer = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps)
            url = null;
        if (string.IsNullOrWhiteSpace(uid)) uid = null;
        if (uid is null && url is null) return null;
        var key = string.Concat(StoreNames.Canonical(source).Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        bool Host(string domain) => url != null && (link!.Host == domain || link.Host.EndsWith("." + domain, StringComparison.Ordinal));
        var xbox = platform?.Contains("Xbox", StringComparison.OrdinalIgnoreCase) == true;
        if (key == "steam" || Host("steampowered.com")) return new("Steam", uid, url, 0);
        if (key is "epic" or "epicgames" or "epicgamestore" or "epicgamesstore" || Host("epicgames.com"))
            return new("Epic Games Store", uid, url, 1);
        if (key is "gog" or "gogcom" || Host("gog.com")) return new("GOG", uid, url, 2);
        if (key.StartsWith("playstation") || Host("store.playstation.com")) return new("PlayStation", uid, url, 100);
        if (key.StartsWith("nintendo") || Host("nintendo.com")) return new("Nintendo", uid, url, 102);
        if (key.Contains("gamepass")) return null;
        if (key.StartsWith("xbox") || Host("xbox.com") || key is "microsoft" or "microsoftstore" or "windowsstore" || Host("microsoft.com"))
        {
            if (xbox || (platform is null && (key.StartsWith("xbox") || Host("xbox.com"))))
                return new("Xbox", uid, url, 101);
            return new("Microsoft Store", uid, url, 3);
        }
        if (key is "oculus" or "metaquest") return new("Meta Quest", uid, url, 103);
        if (key is "itchio" || Host("itch.io")) return new("itch.io", uid, url, 4);
        if (key is "humble" or "humblestore" or "humblebundle" || Host("humblebundle.com"))
            return new("Humble Bundle", uid, url, 200);
        if (key == "greenmangaming" || Host("greenmangaming.com")) return new("Green Man Gaming", uid, url, 201);
        return retailer && !string.IsNullOrWhiteSpace(source) ? new(source, uid, url, 202) : null;
    }
}

public sealed record StoreOffer(Storefront Store, PriceOverview Price, DateTime? Expiry);
public sealed record UsPrices(DateTime CheckedAt, bool Stale, StoreOffer[] Offers);
