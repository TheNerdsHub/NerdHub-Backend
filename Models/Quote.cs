using System.Text.Json.Serialization;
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

        // Missing on older quotes. Only the admin archive endpoint can change visibility.
        [BsonElement("archived"), BsonIgnoreIfDefault, JsonIgnore]
        public bool Archived { get; set; }

        [BsonElement("speakerRevision"), BsonIgnoreIfDefault, JsonIgnore]
        public long SpeakerRevision { get; set; }

        // Keep the correction and its audit entry atomic. Neither field may be
        // supplied on capture or returned in member and Discord responses.
        [BsonElement("speakerHistory"), BsonIgnoreIfNull, JsonIgnore]
        public List<SpeakerCorrection>? SpeakerHistory { get; set; }

        // A multi-speaker quote can occupy a different position in each speaker's group.
        [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public QuoteGroup? Group { get; private set; }

        public Quote ForDisplay(string submitter, List<string> persons, QuoteGroup? group)
        {
            var copy = (Quote)MemberwiseClone();
            copy.Submitter = submitter;
            copy.QuotedPersons = persons;
            copy.Group = group;
            return copy;
        }
        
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

    public sealed record QuoteArchiveRequest(string[] Ids, bool? Archived);
    public sealed record SpeakerCorrection(string Actor, string? Issuer, DateTime At, long Revision,
        List<string> PreviousPersons, string PreviousText);
    public sealed record QuoteGroup(string Label, int Total,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpeakerGroupId = null);
    // A conversation can appear in several groups. Send its text and source only once.
    public sealed record QuoteCard(string Id, string QuoteText, List<string> QuotedPersons, string Submitter,
        DateTime Timestamp, string? GuildId, string ChannelId, string ChannelName, string MessageId);
    public sealed record QuoteLibraryGroup(string Label, int[] Indexes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpeakerGroupId = null);
    public sealed record QuoteLibrary(QuoteCard[] Items, QuoteLibraryGroup[] Groups, long UnfilteredTotal);
    public sealed record QuotePage(List<Quote> Items, long? Total, bool HasMore, long? UnfilteredTotal, long? GroupedTotal = null)
        : PageResult<Quote>(Items, Total, HasMore, UnfilteredTotal);
}
