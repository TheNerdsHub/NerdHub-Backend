using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

internal sealed record WishlistResponse(WishlistPayload? Response);
internal sealed record WishlistPayload(WishlistEntry[]? Items);
internal sealed record WishlistEntry(int AppId, int Priority, [property: JsonPropertyName("date_added")] long DateAdded);

internal sealed record StoreItemsResponse(StoreItemsPayload? Response);
internal sealed record StoreItemsPayload([property: JsonPropertyName("store_items")] StoreItem[]? StoreItems);
internal sealed record StoreItem(int AppId, string? Name);

internal sealed record AchievementSchemaResponse(AchievementGame? Game);
internal sealed record AchievementGame(string? GameName, AchievementStats? AvailableGameStats);
internal sealed record AchievementStats(AchievementEntry[]? Achievements);
internal sealed record AchievementEntry(string? Name, string? DisplayName, string? Description, string? Icon, string? IconGray, int Hidden);

internal sealed record PlayerAchievementsResponse(PlayerStats? PlayerStats);
internal sealed record PlayerStats(bool Success, PlayerAchievement[]? Achievements);
internal sealed record PlayerAchievement(string? ApiName, int Achieved, long UnlockTime);
