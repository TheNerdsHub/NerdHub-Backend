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

    internal static Storefront? Create(PlatformMap map, string? source, string? platform, string? uid,
        string? url, bool retailer = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps ||
            link.UserInfo.Length != 0 || !link.IsWellFormedOriginalString())
            url = null;
        if (string.IsNullOrWhiteSpace(uid)) uid = null;
        if (uid is null && url is null) return null;
        var entry = map.Resolve(source, "store", platform);
        if (entry == null && url != null && map.ByHost(link!.Host) is { } host)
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
    internal Storefront Resolved(PlatformMap map, string? editionPlatform = null)
    {
        var platform = ProviderPlatform ?? (ProductId == null ? editionPlatform : null);
        var entry = map.Resolve(ProviderSource ?? Name, "store", platform) ?? map.ById(StoreId);
        if (entry != null)
            return this with { Name = entry.StoreLabel ?? entry.Name, StoreId = entry.Id,
                Group = entry.Group ?? "", Priority = entry.Order };
        return map.Retailers is { Retired: false } group ? this with { Group = group.Group!, Priority = group.Order } : this;
    }
}

public sealed record StoreOffer(Storefront Store, PriceOverview Price, DateTime? Expiry);
public sealed record UsPrices(DateTime CheckedAt, bool Stale, StoreOffer[] Offers);

public sealed record StoreListing(Storefront Store, GameOffer? Offer);
