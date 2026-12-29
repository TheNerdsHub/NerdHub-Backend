using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using NerdHub.Services;

namespace NerdHub.Models;

public sealed record Storefront(string Name, string? ProductId, string? Url, int Priority)
{
    public string Group { get; init; } = "";
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StoreId { get; init; }
    [BsonIgnoreIfNull, JsonIgnore] public string? ProviderPlatform { get; init; }
    [BsonIgnoreIfNull, JsonIgnore] public string? ProviderSource { get; init; }
    // Origin of the resolved destination. This is separate from the source
    // spelling supplied by IGDB and never part of stored provider products.
    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    private static Uri? ProductLink(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString()
            ? uri : null;

    internal static string? ValidLink(string? url) => ProductLink(url)?.AbsoluteUri;

    internal static Storefront? Create(PlatformMap map, string? source, string? platform, string? uid,
        string? url, bool retailer = false)
    {
        var link = ProductLink(url);
        if (link == null) url = null;
        if (string.IsNullOrWhiteSpace(uid)) uid = null;
        if (uid is null && url is null) return null;
        var entry = map.Resolve(source, "store", platform);
        if (entry == null && link != null && map.ByHost(link.Host) is { } host)
            entry = map.Resolve(host.Name, "store", platform) ?? host;
        if (entry is { Retired: true } || retailer && entry is { PriceOffers: false }) return null;
        if (entry == null && (!retailer || string.IsNullOrWhiteSpace(source) ||
            map.Retailers is not { Retired: false })) return null;
        var group = entry ?? map.Retailers!;
        return new(entry?.StoreLabel ?? entry?.Name ?? source!, uid, url, group.Order)
        {
            StoreId = entry?.Id, Group = group.Group!, ProviderSource = source, ProviderPlatform = platform
        };
    }

    // Older documents only have a label. A verified product keeps its own platform evidence.
    // A generic website can use the edition's platform to disambiguate a shared store domain.
    internal Storefront Resolved(PlatformMap map, string? editionPlatform = null, bool selectedByAdmin = false)
    {
        var platform = ProviderPlatform ?? (ProductId == null ? editionPlatform : null);
        // An explicit choice in Store Links identifies the seller, even when a
        // shared provider domain would default to a different seller on this PC.
        var entry = selectedByAdmin
            ? map.ById(StoreId) ?? map.Resolve(Name, "store")
            : map.Resolve(ProviderSource ?? Name, "store", platform) ?? map.ById(StoreId);
        if (entry != null)
            return this with { Name = entry.StoreLabel ?? entry.Name, StoreId = entry.Id,
                Group = entry.Group ?? "", Priority = entry.Order };
        return map.Retailers is { Retired: false } group ? this with { Group = group.Group!, Priority = group.Order } : this;
    }

    // The pricing worker must only use original product identifiers, even if a
    // human corrected the URL. Never feed the merged display rows back to it.
    internal static Storefront[]? ProviderLinks(GameDetails game)
    {
        if (game.ManualFields?.Contains("storefronts") != true) return game.Storefronts;
        return game.ProviderDefaults?.GetValue("storefronts", BsonNull.Value) is BsonArray stores
            ? stores.Where(value => value.IsBsonDocument)
                .Select(value => BsonSerializer.Deserialize<Storefront>(value.AsBsonDocument)).ToArray()
            : null;
    }

    // Older versions saved an empty manual list to clear the entire field.
    // Preserve that intent until the administrator edits or restores the links.
    internal static bool Cleared(GameDetails game) => game.ManualFields?.Contains("storefronts") == true &&
        game.ExcludedStoreIds == null && game.Storefronts is { Length: 0 };

    internal static Storefront[]? ForEdition(GameDetails game, PlatformMap map, Storefront[]? preview = null)
    {
        if (Cleared(game)) return [];
        var automatic = preview ?? ProviderLinks(game);
        if (automatic == null && game.Storefronts == null) return null;
        var links = new Dictionary<string, Storefront>(StringComparer.OrdinalIgnoreCase);
        if (game.ManualFields?.Contains("storefronts") == true)
        {
            foreach (var row in game.Storefronts ?? [])
            {
                if (row.Source == "IGDB") continue; // Already resolved for display.
                var link = row.Resolved(map, game.PlatformName, selectedByAdmin: true);
                links.TryAdd(map.StoreKey(link.Name, link.StoreId), link with { Source = "Manual" });
            }
        }
        // A provider website can resolve to the same seller as a verified product
        // only after applying the edition's platform. Prefer a working product
        // URL, then a website, then a linkless product. Keep the raw identifiers
        // intact for pricing even when the editor only needs the website.
        static int PriorityOf(Storefront link) => ValidLink(link.Url) == null ? 0 : link.ProductId == null ? 1 : 2;
        foreach (var row in automatic ?? [])
        {
            var link = row.Resolved(map, game.PlatformName);
            if (link.StoreId != null && game.ExcludedStoreIds?.Contains(link.StoreId) == true) continue;
            var key = map.StoreKey(link.Name, link.StoreId);
            if (links.TryGetValue(key, out var current) &&
                (current.Source == "Manual" || PriorityOf(current) >= PriorityOf(link))) continue;
            links[key] = link with { Source = "IGDB" };
        }
        return links.Values.OrderBy(row => row.Priority).ToArray();
    }
}

public sealed record StoreOffer(Storefront Store, PriceOverview Price, DateTime? Expiry);
public sealed record UsPrices(DateTime CheckedAt, bool Stale, StoreOffer[] Offers);

public sealed record StoreListing(Storefront Store, GameOffer? Offer);
