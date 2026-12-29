using System.Text.Json.Serialization;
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

    internal static Storefront[]? ForEdition(GameDetails game, PlatformMap map)
    {
        if (game.Storefronts == null) return null;
        var manual = game.ManualFields?.Contains("storefronts") == true;
        var links = game.Storefronts.Select(link => link.Resolved(map, game.PlatformName, manual))
            .DistinctBy(link => (link.StoreId, link.Name, link.ProductId, link.Url))
            .OrderBy(link => link.Priority).ToArray();
        // A provider website can resolve to the same seller as a verified product
        // only after applying the edition's platform. Prefer the valid product URL
        // in both the comparison and editor without changing the stored source rows.
        var products = links.Where(link => link.StoreId != null && link.ProductId != null && ValidLink(link.Url) != null)
            .Select(link => link.StoreId).ToHashSet();
        return links.Where(link => link.ProductId != null || !products.Contains(link.StoreId)).ToArray();
    }
}

public sealed record StoreOffer(Storefront Store, PriceOverview Price, DateTime? Expiry);
public sealed record UsPrices(DateTime CheckedAt, bool Stale, StoreOffer[] Offers);

public sealed record StoreListing(Storefront Store, GameOffer? Offer);
