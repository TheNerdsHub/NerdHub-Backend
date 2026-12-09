using MongoDB.Bson.Serialization.Conventions;

namespace NerdHub.Models;

/// <summary>
/// Mongo mapping conventions for the domain model.
/// <para>
/// This lives with the models rather than in startup because it defines how documents
/// are named on disk: anything that serializes these types — the app, tests, tooling —
/// must apply it, or it will read and write the wrong element names.
/// </para>
/// </summary>
public static class MongoMapping
{
    private static readonly Lock Gate = new();
    private static bool _registered;

    /// <summary>
    /// Registers the camel-case element-name convention. Idempotent, and must run before
    /// the first class map is built — once a type has been serialized its map is frozen.
    /// </summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (_registered) return;

            ConventionRegistry.Register(
                "NerdHub camelCase element names",
                new ConventionPack { new CamelCaseElementNameConvention() },
                type => type.Namespace?.StartsWith("NerdHub.Models", StringComparison.Ordinal) == true);

            _registered = true;
        }
    }
}
