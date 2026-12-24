using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MongoDB.Bson;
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

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Solo)
        {
            if (MinPlayers.HasValue || MaxPlayers.HasValue || Mod is not null || SingleCopy ||
                Connection != null || Stores is { Length: > 0 } || EditionIds is { Length: > 0 })
                yield return new("Solo games cannot also have a multiplayer mode.");
            yield break;
        }
        if (MinPlayers.HasValue || MaxPlayers.HasValue || Mod is null)
        {
            if (MinPlayers is null or < 2 || MaxPlayers is null or < 2 || MinPlayers > MaxPlayers)
                yield return new("Enter a valid native range starting at two, or set a mod-only range.");
        }
        foreach (var error in ValidateMode(Connection, Stores, EditionIds)) yield return error;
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
        foreach (var error in ValidateMode(mod.Connection, mod.Stores, mod.EditionIds)) yield return error;
    }

    private static IEnumerable<ValidationResult> ValidateMode(string? connection, string[]? stores, string[]? editions)
    {
        if (connection is not (null or "online" or "remote" or "local" or "lan"))
            yield return new("Select online, remote play, local or LAN.");
        if (stores is { Length: > 32 } || stores?.Any(value => string.IsNullOrWhiteSpace(value) ||
                value.Length > 80 || value.Any(char.IsControl)) == true)
            yield return new("Enter up to 32 compatible stores.");
        if (editions is { Length: > 100 } || editions?.Any(value => !ObjectId.TryParse(value, out _)) == true)
            yield return new("Select valid editions.");
    }
}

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
}
