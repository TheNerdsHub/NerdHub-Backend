using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.Text.Json.Serialization;

namespace NerdHub.Models;

/// <summary>Resolved display labels only. A linked store says nothing about anyone's copies.</summary>
public sealed record GameAvailability(string[] Platforms, string[] Stores);

[BsonIgnoreExtraElements]
public class CatalogCard
{
    [BsonId]
    public ObjectId Id { get; set; }
    public long EditRevision { get; set; }
    public int? Appid { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MatchedAppId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? PriceExpiry { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? MergedAppIds { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EditionCount { get; set; }
    public string? Name { get; set; }
    [JsonConverter(typeof(GameSummaryConverter))]
    public string? ShortDescription { get; set; }
    public string? HeaderImage { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlatformName { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LibrarySource { get; set; }
    [BsonIgnore, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameAvailability? Availability { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ManualOwnerNames { get; set; }
    // Only the resolved seller label belongs in the public card response.
    [JsonIgnore]
    public Storefront? PriceSource { get; set; }
    [BsonIgnore]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceStore { get; set; }
    public PriceOverview? PriceOverview { get; set; }
    public PriceObservation? PriceObservation { get; set; }
    public bool? IsFree { get; set; }
    public List<Genre>? Genres { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyPlay? PartyPlay { get; set; }
    public int OwnerCount { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OwnedBy? OwnedBy { get; set; }
}
