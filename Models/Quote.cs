using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models
{
    public class Quote
    {
        [BsonId]
        [BsonRepresentation(BsonType.ObjectId)]
        public string? Id { get; set; }
        
        [BsonElement("quoteText")]
        public string QuoteText { get; set; } = string.Empty;
        
        [BsonElement("quotedPersons")]
        public List<string> QuotedPersons { get; set; } = new List<string>();
        
        [BsonElement("submitter")]
        public string Submitter { get; set; } = string.Empty;
        
        [BsonElement("discordUserId")]
        public string DiscordUserId { get; set; } = string.Empty;
        
        // Older quotes may lack a server ID. Never infer a guild from a channel name.
        [BsonElement("guildId"), BsonIgnoreIfNull]
        public string? GuildId { get; set; }

        [BsonElement("channelId")]
        public string ChannelId { get; set; } = string.Empty;
        
        [BsonElement("channelName")]
        public string ChannelName { get; set; } = string.Empty;
        
        [BsonElement("messageId")]
        public string MessageId { get; set; } = string.Empty;
        
        [BsonIgnoreIfNull]
        public DateTime? IngestedAt { get; set; }

        [BsonElement("timestamp")]
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }
}
