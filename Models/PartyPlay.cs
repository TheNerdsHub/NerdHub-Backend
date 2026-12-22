using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NerdHub.Models;

public sealed record PartyPlay(
    [Range(2, int.MaxValue)] int MinPlayers,
    [Range(2, int.MaxValue)] int MaxPlayers,
    bool SingleCopy,
    [property: BsonIgnoreIfNull]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PartyPlayMod? Mod = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MinPlayers > MaxPlayers)
            yield return new ValidationResult("Maximum players must be at least the minimum.", [nameof(MaxPlayers)]);
        if (Mod is not null && Mod.MaxPlayers <= MaxPlayers)
            yield return new ValidationResult("The modded maximum must be higher than the standard maximum.", [nameof(Mod)]);
    }
}

public sealed record PartyPlayMod([Range(3, int.MaxValue)] int MaxPlayers, [property: JsonRequired] bool AllPlayers);
