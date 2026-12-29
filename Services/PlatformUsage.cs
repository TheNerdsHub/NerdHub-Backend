using System.Security.Cryptography;
using System.Text;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

internal sealed record PlatformLabel(string Role, string Label, string? Platform, string? EntryId, int Games, string[] Examples);
internal sealed record PlatformImpact(int Games, int Compatibility, int Handles, string[] Examples);

/// <summary>Keep source spellings for import review without storing the CSV or the member who uploaded it.</summary>
public sealed class PlatformUsage(IMongoClient client)
{
    private readonly IMongoDatabase _db = client.GetDatabase("NH-Games");
    private IMongoCollection<PlatformObservation> Observations => _db.GetCollection<PlatformObservation>("platformObservations");

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string GameKey(int? appId, string? key, string fallback) =>
        Digest(appId > 0 ? $"steam:{appId}" : key != null ? $"library:{key}" : $"manual:{fallback}");

    internal static PlatformObservation Observe(string role, string label, string? platform, string gameKey, string title) =>
        new(Digest($"{role}\0{label}\0{platform}\0{gameKey}"), role, label, platform, gameKey, title);

    internal async Task Capture(IEnumerable<PlatformObservation> labels, CancellationToken token)
    {
        foreach (var batch in labels.DistinctBy(value => value.Id).Chunk(500))
        {
            var writes = batch.Select(value => new UpdateOneModel<PlatformObservation>(
                Builders<PlatformObservation>.Filter.Eq(o => o.Id, value.Id),
                Builders<PlatformObservation>.Update.SetOnInsert(o => o.Label, value.Label)
                    .SetOnInsert(o => o.Role, value.Role).SetOnInsert(o => o.Platform, value.Platform)
                    .SetOnInsert(o => o.Title, value.Title).SetOnInsert(o => o.GameKey, value.GameKey))
                { IsUpsert = true });
            try { await Observations.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token); }
            catch (MongoBulkWriteException<PlatformObservation> error) when (error.WriteConcernError == null &&
                error.WriteErrors.Count > 0 && error.WriteErrors.All(e => e.Category == ServerErrorCategory.DuplicateKey))
            {
                // Another import inserted the identical observations between the match and the upsert.
            }
        }
    }

    internal async Task<PlatformObservation[]> Current(CancellationToken token)
    {
        var games = _db.GetCollection<GameDetails>("games");
        var fields = Builders<GameDetails>.Projection.Include(g => g.Name).Include(g => g.Appid)
            .Include(g => g.LibrarySource).Include(g => g.LibraryGameKey).Include(g => g.PlatformName)
            .Include(g => g.OwnerLinks).Include(g => g.OwnedBy!.LibraryOwners).Include(g => g.PartyPlay)
            .Include(g => g.Storefronts).Include(g => g.UsPrices);
        var results = new Dictionary<string, PlatformObservation>();
        using var cursor = await games.Find(FilterDefinition<GameDetails>.Empty)
            .Project<GameDetails>(fields).ToCursorAsync(token);
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var game in cursor.Current)
            {
                var key = GameKey(game.Appid, game.LibraryGameKey, game.Id.ToString());
                void Add(string role, string? name, string? context = null)
                {
                    if (string.IsNullOrWhiteSpace(name)) return;
                    var label = Observe(role, name, context, key, game.Name ?? "Untitled game");
                    results.TryAdd(label.Id, label);
                }
                Add("platform", game.PlatformName);
                Add("source", game.LibrarySource, game.PlatformName);
                if (game.Appid > 0) Add("source", "Steam");
                foreach (var copy in game.OwnedBy?.LibraryOwners ?? []) Add("source", copy.Platform, game.PlatformName);
                foreach (var copy in game.OwnerLinks ?? []) Add("copy", copy.Platform);
                foreach (var store in game.Storefronts ?? []) Add("store", store.Name);
                foreach (var offer in game.UsPrices?.Offers ?? []) Add("store", offer.Store.Name);
                if (game.PartyPlay == null) continue;
                foreach (var mode in PartyPlanner.Modes(game.PartyPlay))
                {
                    foreach (var store in mode.Stores) Add("copy", store);
                    foreach (var version in mode.FreeVersions ?? [])
                    {
                        Add("copy", version.Store);
                        foreach (var system in version.Systems ?? []) Add("system", system);
                    }
                }
            }
        }
        return [.. results.Values];
    }

    internal async Task<PlatformLabel[]> Labels(PlatformMap map, CancellationToken token)
    {
        var current = await Current(token);
        var saved = await Observations.Find(FilterDefinition<PlatformObservation>.Empty).ToListAsync(token);
        return Summarize(map, current.Concat(saved));
    }

    internal static PlatformLabel[] Summarize(PlatformMap map, IEnumerable<PlatformObservation> values) =>
        values.GroupBy(o => (o.Role, o.Label, o.Platform)).Select(group =>
        {
            var (role, label, platform) = group.Key;
            var match = map.Resolve(label, role, platform);
            return new PlatformLabel(role, label, platform, match?.Id, group.DistinctBy(o => o.GameKey).Count(),
                group.Select(o => o.Title).Distinct().Take(3).ToArray());
        }).OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Role).ToArray();

    internal async Task<PlatformImpact> Preview(PlatformMap before, PlatformMap after, CancellationToken token)
    {
        var labels = await Current(token);
        var affected = new Dictionary<string, string>();
        var compatibility = new HashSet<string>();
        var used = new HashSet<string>();
        foreach (var item in labels)
        {
            var from = before.Resolve(item.Label, item.Role, item.Platform);
            var to = after.Resolve(item.Label, item.Role, item.Platform);
            if (from != null) used.Add(from.Id);
            if (from?.Id != to?.Id && item.Role is "source" or "copy" or "platform" or "system")
                compatibility.Add(item.GameKey);
            if (from?.Id != to?.Id || from?.Name != to?.Name || from?.CardLabel != to?.CardLabel ||
                from?.SystemLabel != to?.SystemLabel || from?.StoreLabel != to?.StoreLabel ||
                from?.Group != to?.Group || from?.Order != to?.Order || from?.Retired != to?.Retired ||
                from?.Hidden != to?.Hidden || from?.PriceLookup != to?.PriceLookup || from?.PriceOffers != to?.PriceOffers)
                affected[item.GameKey] = item.Title;
        }

        var handles = 0;
        var profiles = await _db.GetCollection<MemberProfile>("memberProfiles")
            .Find(FilterDefinition<MemberProfile>.Empty).Project(p => p.Platforms).ToListAsync(token);
        foreach (var key in profiles.SelectMany(profile => profile.Keys))
        {
            used.Add(key);
            var from = before.ById(key);
            var to = after.ById(key);
            if (from?.HasRole("profile") != to?.HasRole("profile") ||
                (from?.ProfileLabel ?? from?.Name) != (to?.ProfileLabel ?? to?.Name)) handles++;
        }
        if (before.Entries.Any(entry => after.ById(entry.Id) == null))
        {
            var watches = await _db.GetCollection<PriceWatch>("priceWatches")
                .Find(FilterDefinition<PriceWatch>.Empty).ToListAsync(token);
            foreach (var alert in watches.SelectMany(w => w.Inbox.Concat(w.LastDeals ?? [])))
                if ((before.ById(alert.StoreId) ?? before.Resolve(alert.Store, "store")) is { } store) used.Add(store.Id);
            foreach (var id in used)
                if (before.ById(id) is { } entry && after.ById(id) == null)
                    throw new ArgumentException($"Retire {entry.Name} to preserve existing references.");
        }
        return new(affected.Count, compatibility.Count, handles,
            affected.Values.Distinct().Order(StringComparer.OrdinalIgnoreCase).Take(5).ToArray());
    }
}
