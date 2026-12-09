using System.Text.Json;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Models.Steam;

namespace NerdHub.Tests;

/// <summary>
/// Shared helpers for flattening an object graph into a stable, comparable list of
/// key paths. Used to pin both wire contracts the service is bound by.
/// </summary>
internal static class ContractSnapshots
{
    /// <summary>The Steam id used in fixtures, so playtime dictionary keys stay stable.</summary>
    public const string FixtureSteamId = "76561198000000001";

    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NerdHub-Backend.csproj")))
                dir = dir.Parent;

            return dir?.FullName
                ?? throw new InvalidOperationException("Could not locate the repository root.");
        }
    }

    public static string ReadFixture(string name) =>
        File.ReadAllText(Path.Combine(RepoRoot, "Tests", "Fixtures", name));

    public static string[] ReadSnapshot(string name) =>
        File.ReadAllLines(Path.Combine(RepoRoot, "Tests", "Fixtures", name))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    /// <summary>
    /// The game as the API serves it, built from the committed Steam fixture and
    /// populated with ownership and playtime so those branches are covered too.
    /// </summary>
    public static GameDetails SampleGameFromFixture()
    {
        var raw = ReadFixture("appdetails.json");
        var envelopes = JsonSerializer.Deserialize<Dictionary<string, Models.Steam.SteamAppDetailsEnvelope>>(
            raw, SteamOptions)!;

        var game = envelopes.Values.Single().Data!.ToGameDetails();
        game.OwnedBy = new OwnedBy { SteamId = [FixtureSteamId] };
        game.PlaytimeByUser = new Dictionary<string, UserPlaytimeData>
        {
            [FixtureSteamId] = new UserPlaytimeData { PlaytimeForever = 1234, RtimeLastPlayed = 1700000000 }
        };
        return game;
    }

    /// <summary>The exact options production parses Steam with, not a copy.</summary>
    public static readonly JsonSerializerOptions SteamOptions = SteamJson.Options;

    public static SortedSet<string> JsonKeyPaths(string json)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);

        void Walk(JsonElement el, string prefix)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in el.EnumerateObject())
                        Walk(p.Value, prefix.Length == 0 ? p.Name : $"{prefix}.{p.Name}");
                    break;
                case JsonValueKind.Array:
                    if (el.GetArrayLength() > 0) Walk(el[0], prefix + "[]");
                    else paths.Add(prefix + "[]");
                    break;
                default:
                    paths.Add($"{prefix} : {el.ValueKind}");
                    break;
            }
        }

        Walk(JsonDocument.Parse(json).RootElement, "");
        return paths;
    }

    public static SortedSet<string> BsonElementPaths(BsonDocument document)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);

        void Walk(BsonValue value, string prefix)
        {
            switch (value)
            {
                case BsonDocument doc:
                    foreach (var e in doc)
                        Walk(e.Value, prefix.Length == 0 ? e.Name : $"{prefix}.{e.Name}");
                    break;
                case BsonArray arr:
                    if (arr.Count > 0) Walk(arr[0], prefix + "[]");
                    else paths.Add(prefix + "[]");
                    break;
                default:
                    paths.Add($"{prefix} : {value.BsonType}");
                    break;
            }
        }

        Walk(document, "");
        return paths;
    }

    /// <summary>Produces a readable diff so a failure says exactly what moved.</summary>
    public static string Describe(IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var missing = expected.Except(actual, StringComparer.Ordinal).ToList();
        var added = actual.Except(expected, StringComparer.Ordinal).ToList();

        var report = new System.Text.StringBuilder();
        if (missing.Count > 0)
            report.AppendLine($"REMOVED from the contract ({missing.Count}):\n  " + string.Join("\n  ", missing));
        if (added.Count > 0)
            report.AppendLine($"ADDED to the contract ({added.Count}):\n  " + string.Join("\n  ", added));
        return report.ToString();
    }
}
