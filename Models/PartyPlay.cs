using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using NerdHub.Services;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

// Old documents have a native range and, optionally, just a higher mod maximum.
// An absent profile is unreviewed. Solo is an explicit decision and a mod can stand alone.
public sealed record PartyPlay(
    [property: BsonIgnoreIfNull] int? MinPlayers,
    [property: BsonIgnoreIfNull] int? MaxPlayers,
    bool SingleCopy,
    [property: BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PartyPlayMod? Mod = null)
    : IValidatableObject
{
    [BsonIgnoreIfDefault] public bool Solo { get; init; }
    [BsonIgnoreIfNull] public string? Connection { get; init; }
    [BsonIgnoreIfNull] public string[]? Stores { get; init; }
    [BsonIgnoreIfNull] public string[]? EditionIds { get; init; }
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyFreeVersion[]? FreeVersions { get; init; }
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyNativeMode[]? AdditionalModes { get; init; }

    internal PartyPlay Normalized(PlatformMap? platforms = null) => this with
    {
        Connection = NormalizeConnection(Connection),
        Stores = platforms?.Distinct(Stores) ?? Stores,
        FreeVersions = NormalizeVersions(FreeVersions, platforms),
        AdditionalModes = AdditionalModes is { Length: > 0 } ? AdditionalModes.Select(mode => mode with
        {
            Connection = NormalizeConnection(mode.Connection)!,
            Stores = platforms?.Distinct(mode.Stores) ?? mode.Stores,
            FreeVersions = NormalizeVersions(mode.FreeVersions, platforms)
        }).ToArray() : null,
        Mod = Mod is null ? null : Mod with
        {
            Connection = NormalizeConnection(Mod.Connection),
            Stores = platforms?.Distinct(Mod.Stores) ?? Mod.Stores,
            FreeVersions = NormalizeVersions(Mod.FreeVersions, platforms)
        }
    };

    internal static string? NormalizeConnection(string? connection) => connection == "wireless" ? "lan" : connection;

    private static PartyFreeVersion[]? NormalizeVersions(PartyFreeVersion[]? versions, PlatformMap? platforms) =>
        versions is { Length: > 0 } ? versions.Select(item => item with
        {
            Store = platforms?.Label(item.Store) ?? item.Store,
            Systems = item.Systems?.Select(s => platforms?.Resolve(s, "system")?.Name ?? s).Distinct().ToArray(),
            AdFreePrice = string.IsNullOrWhiteSpace(item.AdFreePrice) ? null : item.AdFreePrice.Trim()
        }).ToArray() : null;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        var platforms = (context.GetService(typeof(PlatformRegistry)) as PlatformRegistry)?.Current;
        if (Solo)
        {
            if (MinPlayers.HasValue || MaxPlayers.HasValue || Mod is not null || SingleCopy ||
                Connection != null || Stores is { Length: > 0 } || EditionIds is { Length: > 0 } ||
                FreeVersions is { Length: > 0 } || AdditionalModes is { Length: > 0 })
                yield return new("Solo games cannot also have a multiplayer mode.");
            yield break;
        }
        if (MinPlayers.HasValue || MaxPlayers.HasValue || Mod is null)
        {
            if (MinPlayers is null or < 2 || MaxPlayers is null or < 2 || MinPlayers > MaxPlayers)
                yield return new("Enter a valid native range starting at two, or set a mod-only range.");
        }
        if (!MinPlayers.HasValue && FreeVersions is { Length: > 0 })
            yield return new("Add free versions to a playable mode.");
        foreach (var error in ValidateMode(platforms, Connection, Stores, EditionIds, FreeVersions)) yield return error;
        if (AdditionalModes is { } modes)
        {
            if (modes.Length > 12) yield return new("Add up to 12 additional native modes.");
            if (modes.Length > 0 && MinPlayers == null)
                yield return new("Set the first native mode before adding another.");
            foreach (var mode in modes.Take(12))
            {
                if (mode is null || mode.MinPlayers < 2 || mode.MaxPlayers < mode.MinPlayers ||
                    string.IsNullOrWhiteSpace(mode.Connection))
                {
                    yield return new("Choose a connection and a valid range starting at two for each additional mode.");
                    continue;
                }
                foreach (var error in ValidateMode(platforms, mode.Connection, mode.Stores, mode.EditionIds, mode.FreeVersions))
                    yield return error;
            }
        }
        if (Mod is not { } mod) yield break;
        if (mod.MinPlayers is null && (MaxPlayers is null || mod.MaxPlayers <= MaxPlayers))
            yield return new("Set the mod minimum or increase its maximum above the native maximum.");
        if (mod.MinPlayers is < 2 || mod.MinPlayers > mod.MaxPlayers || mod.MaxPlayers < 2)
            yield return new("Enter a valid modded range starting at two or more players.");
        if (mod.MinPlayers.HasValue && string.IsNullOrWhiteSpace(mod.Name))
            yield return new("Name the mod for this mode.");
        if (mod.SetupUrl is not null && (!Uri.TryCreate(mod.SetupUrl, UriKind.Absolute, out var link) ||
            link.Scheme != Uri.UriSchemeHttps || link.UserInfo.Length != 0))
            yield return new("Enter an HTTPS setup URL.");
        foreach (var error in ValidateMode(platforms, mod.Connection, mod.Stores ?? Stores, mod.EditionIds, mod.FreeVersions)) yield return error;
    }

    private static IEnumerable<ValidationResult> ValidateMode(PlatformMap? platforms, string? connection, string[]? stores, string[]? editions,
        PartyFreeVersion[]? versions)
    {
        if (connection is not (null or "online" or "remote" or "local" or "wireless" or "lan"))
            yield return new("Select online, remote play, same-system play or LAN.");
        if (stores is { Length: > 32 } || stores?.Any(value => string.IsNullOrWhiteSpace(value) ||
                value.Length > 80 || value.Any(char.IsControl)) == true)
            yield return new("Enter up to 32 compatible stores.");
        if (editions is { Length: > 100 } || editions?.Any(value => !ObjectId.TryParse(value, out _)) == true)
            yield return new("Select valid editions.");
        if (versions == null) yield break;
        if (versions.Length > 32)
        {
            yield return new("Add up to 32 free versions per mode.");
            yield break;
        }
        var allowed = stores?.Select(name => platforms?.Id(name) ?? name).ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in versions)
        {
            if (version is null || string.IsNullOrWhiteSpace(version.Store) ||
                version.Store.Length > 80 || version.Store.Any(char.IsControl) || version.Store.Contains(','))
            {
                yield return new("Enter one store or platform per free version, up to 80 characters.");
                continue;
            }
            var store = platforms?.Id(version.Store) ?? version.Store;
            if (!seen.Add(store)) yield return new("Only add one free version per store.");
            if (allowed is { Length: > 0 } && !allowed.Contains(store, StringComparer.OrdinalIgnoreCase))
                yield return new("A free version must match a compatible store when the store list is restricted.");
            if (version.AdFreePrice is { } price && (price.Length > 40 || price.Any(char.IsControl) ||
                !version.WithAds && !string.IsNullOrWhiteSpace(price)))
                yield return new("An optional ad-free price is only available for ad-supported versions, up to 40 characters.");
            if (version.Systems?.Any(system => platforms?.Resolve(system, "system") is not { Retired: false }) == true)
                yield return new("Choose a supported system configured in Platforms & Stores.");
        }
    }
}

public sealed record PartyNativeMode(int MinPlayers, int MaxPlayers, bool SingleCopy, string Connection)
{
    [BsonIgnoreIfNull] public string[]? Stores { get; init; }
    [BsonIgnoreIfNull] public string[]? EditionIds { get; init; }
    [BsonIgnoreIfNull] public PartyFreeVersion[]? FreeVersions { get; init; }
}

// A curated way into a specific mode. It does not change store prices or ownership.
public sealed record PartyFreeVersion(string Store, bool WithAds = false,
    [property: BsonIgnoreIfNull] string? AdFreePrice = null, [property: BsonIgnoreIfNull] string[]? Systems = null);

public sealed record PartyPlayMod(int MaxPlayers, [property: JsonRequired] bool AllPlayers)
{
    [BsonIgnoreIfNull] public int? MinPlayers { get; init; }
    [BsonIgnoreIfNull, StringLength(100)] public string? Name { get; init; }
    [BsonIgnoreIfNull, StringLength(500)] public string? SetupUrl { get; init; }
    [BsonIgnoreIfNull, StringLength(80)] public string? Version { get; init; }
    [BsonIgnoreIfNull] public bool? SingleCopy { get; init; }
    [BsonIgnoreIfNull] public string? Connection { get; init; }
    [BsonIgnoreIfNull] public string[]? Stores { get; init; }
    [BsonIgnoreIfNull] public string[]? EditionIds { get; init; }
    [BsonIgnoreIfNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyFreeVersion[]? FreeVersions { get; init; }
}
