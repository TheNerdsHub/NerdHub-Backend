using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

internal sealed record PlatformLabel(string Role, string Label, string? Platform, string? EntryId, int Games,
    string[] Examples, bool Ambiguous);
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

    internal async Task<PlatformObservation[]> Current(CancellationToken token, Action<GameDetails, string>? examine = null,
        bool includeProviderStores = false)
    {
        var games = _db.GetCollection<GameDetails>("games");
        var fields = Builders<GameDetails>.Projection.Include(g => g.Name).Include(g => g.Appid)
            .Include(g => g.LibrarySource).Include(g => g.LibraryGameKey).Include(g => g.PlatformName)
            .Include(g => g.OwnerLinks).Include(g => g.OwnedBy!.LibraryOwners).Include(g => g.PartyPlay)
            .Include(g => g.Storefronts).Include(g => g.ManualFields).Include(g => g.UsPrices).Include(g => g.Platforms)
            .Include(g => g.IgdbPlatforms);
        // Only the impact check needs saved references. Skip saved descriptions, URLs and images.
        if (examine != null)
            fields = fields.Include(g => g.ExcludedStoreIds)
                .Include("providerDefaults.platformName").Include("providerDefaults.librarySource")
                .Include("providerDefaults.platforms").Include("providerDefaults.storefronts.storeId")
                .Include("providerDefaults.storefronts.name").Include("providerDefaults.storefronts.productId")
                .Include("providerDefaults.storefronts.providerSource").Include("providerDefaults.storefronts.providerPlatform");
        else if (includeProviderStores)
            fields = fields.Include("providerDefaults.storefronts");
        var results = new Dictionary<string, PlatformObservation>();
        using var cursor = await games.Find(FilterDefinition<GameDetails>.Empty)
            .Project<GameDetails>(fields).ToCursorAsync(token);
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var game in cursor.Current)
            {
                var key = GameKey(game.Appid, game.LibraryGameKey, game.Id.ToString());
                examine?.Invoke(game, key);
                void Add(string role, string? name, string? context = null)
                {
                    if (string.IsNullOrWhiteSpace(name)) return;
                    var label = Observe(role, name, context, key, game.Name ?? "Untitled game");
                    results.TryAdd(label.Id, label);
                }
                Add("platform", game.PlatformName);
                // Preview examines these separately because their aliases do not affect compatible copies.
                if (examine == null)
                    foreach (var platform in game.IgdbPlatforms ?? []) Add("platform", platform);
                Add("source", game.LibrarySource, game.PlatformName);
                foreach (var copy in game.OwnedBy?.LibraryOwners ?? []) Add("source", copy.Platform, game.PlatformName);
                foreach (var copy in game.OwnerLinks ?? []) Add("copy", copy.Platform);
                // Manual links already reference stable IDs. Offer only the underlying
                // provider spellings for mapping, including after a manual correction.
                if (includeProviderStores || game.ManualFields?.Contains("storefronts") != true)
                    foreach (var store in Storefront.ProviderLinks(game) ?? [])
                        Add("store", store.ProviderSource ?? store.Name,
                            store.ProviderPlatform ?? (store.ProductId == null ? game.PlatformName : null));
                foreach (var offer in game.UsPrices?.Offers ?? [])
                    Add("store", offer.Store.ProviderSource ?? offer.Store.Name, offer.Store.ProviderPlatform);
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
        var current = await Current(token, includeProviderStores: true);
        var saved = await Observations.Find(FilterDefinition<PlatformObservation>.Empty).ToListAsync(token);
        return Summarize(map, current.Concat(saved));
    }

    internal static PlatformLabel[] Summarize(PlatformMap map, IEnumerable<PlatformObservation> values) =>
        values.GroupBy(o => (o.Role, o.Label, o.Platform)).Select(group =>
        {
            var (role, label, platform) = group.Key;
            var match = map.Resolve(label, role, platform);
            return new PlatformLabel(role, label, platform, match?.Id, group.DistinctBy(o => o.GameKey).Count(),
                group.Select(o => o.Title).Distinct().Take(3).ToArray(), map.NeedsPlatform(role, label, platform));
        }).OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Role).ToArray();

    internal async Task<PlatformImpact> Preview(PlatformMap before, PlatformMap after, CancellationToken token)
    {
        var affected = new Dictionary<string, string>();
        var compatibility = new HashSet<string>();
        var used = new HashSet<string>();
        var suffixesChanged = !before.MergeSuffixes.SequenceEqual(after.MergeSuffixes);
        void KeepStore(PlatformEntry? entry)
        {
            if (entry is { Store: true } && after.ById(entry.Id) is { Store: false })
                throw new ArgumentException($"Keep the Storefront role for {entry.Name} to preserve saved links, exclusions and prices. " +
                    "Retire the entry to hide it from new choices.");
        }
        static bool Changed(PlatformEntry? from, PlatformEntry? to) =>
            from?.Id != to?.Id || from?.Name != to?.Name || from?.CardLabel != to?.CardLabel ||
            from?.SystemLabel != to?.SystemLabel || from?.StoreLabel != to?.StoreLabel ||
            from?.AvailabilityGroup != to?.AvailabilityGroup || from?.Icon != to?.Icon ||
            from?.Group != to?.Group || from?.Order != to?.Order || from?.Retired != to?.Retired ||
            from?.Hidden != to?.Hidden || from?.PriceLookup != to?.PriceLookup || from?.PriceOffers != to?.PriceOffers ||
            from?.Store != to?.Store || from?.System != to?.System ||
            from != null && to != null && (!from.Domains.SequenceEqual(to.Domains) ||
                !from.PricePlatforms.SequenceEqual(to.PricePlatforms));
        void CheckLabel(string role, string? label, string? platform, string key, string title, bool availabilityOnly = false)
        {
            if (string.IsNullOrWhiteSpace(label)) return;
            var from = before.Resolve(label, role, platform);
            var to = after.Resolve(label, role, platform);
            if (from != null) used.Add(from.Id);
            if (role == "store") KeepStore(from);
            if (!availabilityOnly && from?.Id != to?.Id && role is "source" or "copy" or "platform" or "system")
                compatibility.Add(key);
            if (Changed(from, to)) affected[key] = title;
        }
        var labels = await Current(token, (game, key) =>
        {
            // Native provider keys and saved seller IDs remain references even after
            // removing a display alias. Do not present those IDs as raw CSV spellings.
            void Reference(string? id)
            {
                if (id == null) return;
                used.Add(id);
                if (Changed(before.ById(id), after.ById(id))) affected[key] = game.Name ?? "Untitled game";
            }
            void StoreReference(string? id)
            {
                KeepStore(before.ById(id));
                Reference(id);
            }
            if (game.Appid > 0) StoreReference("steam");
            foreach (var platform in game.IgdbPlatforms ?? [])
                CheckLabel("platform", platform, null, key, game.Name ?? "Untitled game", availabilityOnly: true);
            if (game.Platforms != null)
                foreach (var field in game.Platforms.ToBsonDocument())
                    if (field.Value.IsBoolean && field.Value.AsBoolean) Reference(field.Name);
            foreach (var store in game.Storefronts ?? [])
                StoreReference(store.StoreId ?? (game.ManualFields?.Contains("storefronts") == true
                    ? before.Resolve(store.Name, "store")?.Id : null));
            foreach (var id in game.ExcludedStoreIds ?? []) StoreReference(id);
            foreach (var offer in game.UsPrices?.Offers ?? []) StoreReference(offer.Store.StoreId);
            if (game.ProviderDefaults is { ElementCount: > 0 } defaults)
                CheckDefaults(game, defaults, Reference, StoreReference,
                    (role, label, platform) => CheckLabel(role, label, platform, key, game.Name ?? "Untitled game"));
            if (suffixesChanged && !string.IsNullOrWhiteSpace(game.Name))
            {
                var title = GameMergeSuggestions.Normalize(game.Name);
                if (GameMergeSuggestions.WithoutPlatform(title, before.MergeSuffixes) !=
                    GameMergeSuggestions.WithoutPlatform(title, after.MergeSuffixes)) affected[key] = game.Name;
            }
        });
        foreach (var item in labels) CheckLabel(item.Role, item.Label, item.Platform, item.GameKey, item.Title);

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
        if (before.Entries.Any(after.RemovesEntryOrStore))
        {
            var watches = await _db.GetCollection<PriceWatch>("priceWatches")
                .Find(FilterDefinition<PriceWatch>.Empty).ToListAsync(token);
            foreach (var alert in watches.SelectMany(w => w.Inbox.Concat(w.LastDeals ?? [])
                .Concat(w.Discord?.Pending ?? []).Concat(w.Discord?.Digest?.Alerts ?? [])))
                if ((before.ById(alert.StoreId) ?? before.Resolve(alert.Store, "store")) is { } store)
                {
                    KeepStore(store);
                    used.Add(store.Id);
                }
            foreach (var id in used)
                if (before.ById(id) is { } entry && after.ById(id) == null)
                    throw new ArgumentException($"Retire {entry.Name} to preserve existing references.");
        }
        return new(affected.Count, compatibility.Count, handles,
            affected.Values.Distinct().Order(StringComparer.OrdinalIgnoreCase).Take(5).ToArray());
    }

    private static void CheckDefaults(GameDetails game, BsonDocument defaults, Action<string?> reference,
        Action<string?> storeReference, Action<string, string?, string?> checkLabel)
    {
        static string? Text(BsonDocument row, string key) =>
            row.GetValue(key, BsonNull.Value) is BsonString value ? value.Value : null;

        // Each field restores independently. A source can map to different entries on the two platforms.
        var source = Text(defaults, "librarySource");
        var platform = defaults.Contains("platformName") ? Text(defaults, "platformName") : game.PlatformName;
        checkLabel("source", source, game.PlatformName);
        if (platform != game.PlatformName)
        {
            checkLabel("platform", platform, null);
            checkLabel("source", source, platform);
            checkLabel("source", game.LibrarySource, platform);
        }
        if (defaults.GetValue("platforms", BsonNull.Value) is BsonDocument systems)
            foreach (var field in systems)
                if (field.Value.IsBoolean && field.Value.AsBoolean) reference(field.Name);
        if (defaults.GetValue("storefronts", BsonNull.Value) is not BsonArray stores) return;
        foreach (var store in stores.OfType<BsonDocument>())
        {
            storeReference(Text(store, "storeId"));
            var name = Text(store, "providerSource") ?? Text(store, "name");
            var evidence = Text(store, "providerPlatform");
            if (evidence != null || Text(store, "productId") != null) checkLabel("store", name, evidence);
            else
            {
                checkLabel("store", name, game.PlatformName);
                if (platform != game.PlatformName) checkLabel("store", name, platform);
            }
        }
    }
}
