using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.Text.Json.Serialization;

namespace NerdHub.Models
{
    public class UserMapping
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)] // Use string to store Steam IDs as strings
        public required string SteamId { get; set; }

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
}
