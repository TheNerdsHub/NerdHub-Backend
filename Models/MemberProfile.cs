using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

// Only display values belong here. Provider identity and sync permissions stay in UserMappings.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlatformHandle(
    [param: MaxLength(80)] string? Username,
    [param: MaxLength(2048)] string? Url)
{
    [BsonIgnoreIfDefault, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }
}

// Keep an explicit allowlist for the member directory. A profile contains owner-only data.
public sealed record SharedHandle(string? Username, string? Url);
public sealed record MemberCard(string DisplayName, Dictionary<string, SharedHandle> Platforms);
public sealed record MemberSearch(MemberCard[] Members, bool HasMore);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProfileEdit(
    [property: JsonRequired] long Revision,
    string DisplayName,
    Dictionary<string, PlatformHandle> Platforms)
{
    public long? PlatformRevision { get; init; }
    public bool MakeAllPrivate { get; init; }
    public bool ClearHiddenShares { get; init; }
}

public sealed record MemberProfile(
    [property: BsonId] string Id,
    long Revision,
    string DisplayName,
    Dictionary<string, PlatformHandle> Platforms)
{
    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinkedAccounts? Accounts { get; init; }
    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConnectionStatus? Connections { get; init; }
}

public sealed record LinkedAccounts(string? SteamId, string Username, string? DiscordId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinkedSteamAccount[]? SteamAccounts { get; init; }
}

public sealed record LinkedSteamAccount(string SteamId, string Username,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Nickname = null);
