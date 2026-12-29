using MongoDB.Bson.Serialization.Attributes;
using System.Text.Json.Serialization;

namespace NerdHub.Models
{
    [BsonIgnoreExtraElements]
    public sealed class UserMapping
    {
        [BsonElement("steamId"), BsonIgnoreIfNull]
        public string? SteamId { get; set; }

        [BsonElement("username")]
        public required string Username { get; set; }

        [BsonElement("nickname")]
        public string? Nickname { get; set; } // Optional nickname

        [BsonElement("discordId")]
        public string? DiscordId { get; set; } // Optional Discord ID

        // A self reference reserves this account as a primary, so concurrent links cannot form a chain.
        [BsonElement("primarySteamId"), BsonIgnoreIfNull, JsonIgnore]
        public string? PrimarySteamId { get; set; }

        internal string? AlternateOf => PrimarySteamId == SteamId ? null : PrimarySteamId;
    }

    // Game and sync callers only receive accounts with a usable Steam ID.
    public sealed record SteamAccount(string SteamId, string Username, string? Nickname, string? DiscordId)
    {
        internal string? AlternateOf { get; init; }
    }

    // Keep the original identifiers separate from the proposed values. Null
    // means the field was empty when reviewed, never "skip this comparison".
    public sealed record UserMappingSnapshot(
        [property: JsonRequired] string? SteamId,
        [property: JsonRequired] string Username,
        [property: JsonRequired] string? Nickname,
        [property: JsonRequired] string? DiscordId,
        [property: JsonRequired] string? PrimarySteamId);

    public sealed record UserMappingEdit(
        [property: JsonRequired] string Username,
        string? SteamId = null, string? Nickname = null, string? DiscordId = null,
        UserMappingSnapshot? Expected = null, bool CreateOnly = false);
}
