using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed class SteamWishlist
{
    [BsonId]
    public required string SteamId { get; init; }
    public string Status { get; init; } = "pending";
    public SteamWishlistItem[] Items { get; init; } = [];
    public DateTime? SyncedAt { get; init; }
}

public sealed record SteamWishlistItem(int AppId, string? Name, int Priority, DateTime? AddedAt);
public sealed record WishlistSyncResult(int Synced, int Unavailable, int Failed, int Items,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? FailedAccounts = null);
public sealed record SteamAchievement(string Id, string Name, string? Description, string? Icon, string? IconGray, bool Hidden);
public sealed record SteamUnlock(string Id, DateTime? UnlockedAt);
public sealed record SteamAchievementProgress(string SteamId, string Name, string Status, SteamUnlock[] Unlocks);
