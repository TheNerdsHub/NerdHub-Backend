using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

[BsonIgnoreExtraElements]
public class CatalogCard
{
    [BsonId]
    public ObjectId Id { get; set; }
    public int? Appid { get; set; }
    public string? Name { get; set; }
    public string? ShortDescription { get; set; }
    public string? HeaderImage { get; set; }
    public PriceOverview? PriceOverview { get; set; }
    public PriceObservation? PriceObservation { get; set; }
    public bool? IsFree { get; set; }
    public List<Genre>? Genres { get; set; }
    public OwnedBy? OwnedBy { get; set; }
}
