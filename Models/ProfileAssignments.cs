using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

// Kept apart from memberProfiles. A directory entry never publishes a handle
// or grants access. The browser sees neither the issuer nor the raw subject.
public sealed record MemberLogin([property: BsonId] string Id, string Issuer, string Login, string? Name);

public sealed record AssignmentMember(string MemberId, string Login, string? Name, bool IsSelf,
    long Revision, PersonalLink[] Links);
public sealed record AssignmentMapping(string Username, string? Nickname, LinkedSteamAccount[] SteamAccounts,
    string[] Group, string? OwnerId, string? OwnerLogin, string[] Linked, string? SuggestedMemberId);
public sealed record AssignmentDirectory(string Source, string? Warning, AssignmentMember[] Members,
    AssignmentMapping[] Mappings);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProfileAssignment(string MemberId, string Login, [property: JsonRequired] long Revision,
    string Username, string[] Group, string[] Providers);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AssignmentRequest(string SessionId, bool Confirmed, string Source, ProfileAssignment[] Assignments);

public sealed record AssignmentResult(string[] Assigned, string[] Conflicts);
