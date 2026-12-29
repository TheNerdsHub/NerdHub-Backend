using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConnectionEdit(string SessionId, [property: JsonRequired] long Revision, string Action,
    string Provider, string AccountId, bool Confirmed = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConnectionReview(string SessionId, [property: JsonRequired] long Revision, string Action,
    string Provider, string AccountId, string MemberId, bool Confirmed, string[]? Group = null);

// The profile key is derived from the session, never supplied by a member. A single
// conditional write updates the verified keys, requests and audit trail together.
public sealed record MemberConnections([property: BsonId] string Id, string Login, long Revision,
    ProviderLink[] Links, ConnectionEvent[] History, [property: BsonIgnoreIfNull] string[]? OwnershipKeys = null);

// Older requests may contain obsolete challenge fields. Discard them on read
// so they are never exposed and disappear on the next connection update.
[BsonIgnoreExtraElements]
public sealed record ProviderLink(string Provider, string AccountId, DateTime RequestedAt, bool ClaimMismatch,
    DateTime? VerifiedAt = null, [property: BsonIgnoreIfNull] string[]? Group = null);

public sealed record ConnectionEvent(DateTime At, string ActorId, string ActorLogin, string Action,
    string Provider, string AccountId, string[]? Group);

public sealed record ConnectionStatus(long Revision, string? SuggestedSteamId, string? SuggestedDiscordId,
    bool ClaimMismatch, PersonalLink[] Links, Dictionary<string, string> LastActions);
public sealed record PersonalLink(string Provider, string AccountId, DateTime? VerifiedAt, bool NeedsReview);

public sealed record ConnectionQueueItem(string MemberId, string Login, long Revision, ReviewLink[] Links,
    ConnectionEvent[] History);
public sealed record ReviewLink(string Provider, string AccountId, DateTime RequestedAt, DateTime? VerifiedAt,
    string[] Group, string? Username, bool ClaimMismatch, string? Blocked);
