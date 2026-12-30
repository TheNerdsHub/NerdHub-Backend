using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

/// <summary>A scoped spelling overrides the general alias for one role and, optionally, one platform.</summary>
public sealed record PlatformRule(string Role, string Alias, string? PlatformId = null);

public sealed record PlatformEntry(string Id, string Name)
{
    public bool Platform { get; init; }
    public bool Source { get; init; }
    public bool Store { get; init; }
    public bool System { get; init; }
    public bool ShowOnProfile { get; init; }
    public bool Hidden { get; init; }
    public bool Retired { get; init; }
    public int Order { get; init; }
    public string? CardLabel { get; init; }
    public string? SystemLabel { get; init; }
    public string? ProfileLabel { get; init; }
    public string? StoreLabel { get; init; }
    public string? Hint { get; init; }
    public string? Group { get; init; }
    // A hardware family used for browsing. Store grouping and compatible copies are independent.
    public string? AvailabilityGroup { get; init; }
    public string? Icon { get; init; }
    public string[] Aliases { get; init; } = [];
    public PlatformRule[] Rules { get; init; } = [];
    public string[] Domains { get; init; } = [];
    public string[] MergeSuffixes { get; init; } = [];
    public string[] PricePlatforms { get; init; } = [];
    public bool PriceLookup { get; init; }
    public bool PriceOffers { get; init; }
    public bool OtherRetailers { get; init; }

    internal string? AvailabilityLabel => AvailabilityGroup ?? (Platform || System ? CardLabel ?? Name : null);

    internal bool HasRole(string role) => role switch
    {
        "platform" => Platform,
        "source" => Source,
        "store" => Store,
        "system" => System,
        "copy" => Source || Store || Platform,
        "profile" => ShowOnProfile && !Retired,
        _ => false
    };
}

public sealed record PlatformDocument([property: BsonId] string Id, long Revision, PlatformEntry[] Entries,
    PlatformEntry[]? Previous = null, bool Collected = false, bool AvailabilityConfigured = false,
    bool ProfileFieldsConfigured = false);

// Import observations live separately from editable aliases. Re-scanning a file can never recreate an alias.
public sealed record PlatformObservation([property: BsonId] string Id, string Role, string Label,
    string? Platform, string GameKey, string Title);
