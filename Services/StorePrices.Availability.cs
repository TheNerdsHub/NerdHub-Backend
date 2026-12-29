using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

internal sealed partial class StorePrices
{
    // Identity changes through Add Game and Metadata Review must check the
    // same saved products, including defaults behind an admin's corrected URL.
    internal static readonly ProjectionDefinition<GameDetails> ProductFields =
        Builders<GameDetails>.Projection.Include(item => item.Appid).Include(item => item.IgdbId)
            .Include(item => item.EditRevision).Include(item => item.Storefronts).Include(item => item.ManualFields)
            .Include(item => item.StorefrontsCheckedAt).Include(item => item.SteamIgdbConflictAt)
            .Include(item => item.ItadId).Include(item => item.ItadProducts).Include("usPrices.checkedAt").Include("providerDefaults.storefronts");

    internal static FilterDefinition<GameDetails> ProductGuard(GameDetails game) =>
        DiscoveryGuard(game) & Builders<GameDetails>.Filter.Eq(row => row.ItadId, game.ItadId) &
            Builders<GameDetails>.Filter.Eq("usPrices.checkedAt", game.UsPrices?.CheckedAt);

    // The regular price job and the on-demand job can run on separate replicas.
    // Never let an older response overwrite a newer discovery or a manual edit.
    internal static FilterDefinition<GameDetails> DiscoveryGuard(GameDetails game)
    {
        var filter = Builders<GameDetails>.Filter;
        var manual = filter.AnyEq(g => g.ManualFields, "storefronts");
        return filter.Eq(g => g.StorefrontsCheckedAt, game.StorefrontsCheckedAt) &
            filter.Eq(g => g.SteamIgdbConflictAt, game.SteamIgdbConflictAt) &
            (game.ManualFields?.Contains("storefronts") == true ? manual : !manual);
    }

    // A null discovery is a conflicting edition. A verified empty result is
    // different and may legitimately remove old automatic store listings.
    private static IgdbDiscovery? Discover(GameDetails game, IgdbGame match, PlatformMap map) =>
        SteamIgdbMatcher.RequiresReview(game, match) ? null : match.Discover(map);

    private static UpdateDefinition<GameDetails> DiscoveryUpdate(GameDetails game, IgdbGame match,
        IgdbDiscovery? discovery, DateTime checkedAt)
    {
        var update = Builders<GameDetails>.Update;
        if (discovery == null) return update.Set(g => g.SteamIgdbConflictAt, checkedAt);
        var field = game.ManualFields?.Contains("storefronts") == true ? "providerDefaults.storefronts" : "storefronts";
        return update.Combine(
            update.Set(field, discovery.Listings).Set("fieldSources.storefronts", "IGDB")
                .Unset(g => g.SteamIgdbConflictAt)
                .Set(g => g.StorefrontsCheckedAt, checkedAt).Set(g => g.IgdbPlatforms, match.PlatformNames()),
            match.GameType?.Type is { Length: > 0 } type ? update.Set(g => g.IgdbType, type) : update.Unset(g => g.IgdbType),
            match.ParentId.HasValue ? update.Set(g => g.IgdbParentId, match.ParentId) : update.Unset(g => g.IgdbParentId));
    }

    // Steam already provides a fixed destination from the app ID. Finding the
    // same URL again on IGDB does not mean we have found any additional seller.
    private static bool AdditionalLink(GameDetails game, PlatformMap map, Storefront row) =>
        Storefront.ValidLink(row.Url) != null &&
            !(game.Appid > 0 && row.Resolved(map, game.PlatformName).StoreId == "steam");

    internal static bool MissingLinks(GameDetails game, PlatformMap map) =>
        Storefront.ProviderLinks(game)?.Any(row => AdditionalLink(game, map, row)) != true;

    internal static string[] AddedStores(GameDetails game, PlatformMap map, Storefront[] discovered)
    {
        IEnumerable<string> Sellers(Storefront[]? preview) =>
            (Storefront.ForEdition(game, map, preview) ?? [])
                .Where(row => Storefront.ValidLink(row.Url) != null && !(game.Appid > 0 && row.StoreId == "steam"))
                .Select(row => row.Name);
        return Sellers(discovered).Except(Sellers(null), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string[] NeedsReview(GameDetails game, PlatformMap map, IgdbDiscovery discovery)
    {
        if (discovery.Ambiguous.Length == 0 || Storefront.Cleared(game)) return [];
        var skip = IgdbClient.CoveredStores(game, map, discovery.Listings);
        return discovery.Ambiguous.Where(row => row.Url != null && row.StoreId is { } id && !skip.Contains(id)
                && map.ById(id) is { Store: true, Hidden: false, Retired: false })
            .Select(row => row.Name).Distinct().ToArray();
    }

    // This run deliberately has no ITAD or Steam lookup. Only existing IGDB IDs
    // can update editions, never a title search or a related game's products.
    internal async Task<AvailabilityResult> RefreshAvailability(UpdateJob job, HashSet<int> blocked,
        IProgressTracker progress, CancellationToken token)
    {
        if (!igdb.Enabled) throw new InvalidOperationException("Configure IGDB before refreshing availability.");
        var filter = Builders<GameDetails>.Filter;
        var map = platforms.Current;
        var targets = job.GameIds?.Select(ObjectId.Parse).ToHashSet();
        var candidates = filter.Gt(g => g.IgdbId, 0L);
        if (targets != null) candidates &= filter.In(g => g.Id, targets);
        if (blocked.Count > 0) candidates &= filter.Nin(g => g.Appid, blocked.Select(id => (int?)id));
        var total = checked((int)await _games.CountDocumentsAsync(candidates, cancellationToken: token));
        var query = _games.Find(candidates).SortBy(g => g.Id).Project<GameDetails>(Builders<GameDetails>.Projection
            .Include(g => g.Name).Include(g => g.Appid).Include(g => g.IgdbId).Include(g => g.ItadId).Include(g => g.ItadProducts)
            .Include(g => g.PlatformName).Include(g => g.Storefronts).Include(g => g.StorefrontsCheckedAt)
            .Include(g => g.SteamIgdbStatus).Include(g => g.SteamIgdbConflictAt)
            .Include(g => g.ExcludedStoreIds).Include(g => g.ManualFields).Include("providerDefaults.storefronts")
            .Include("usPrices.checkedAt"));
        var changes = new List<AvailabilityChange>();
        var failures = new List<string>();
        int scanned = 0, count = 0, updated = 0, added = 0, ambiguous = 0, unmatched = 0;
        void Report() => progress.SetProgress(job.Id, Math.Min(99, 99 * scanned / Math.Max(1, total)),
            "Platform and storefront availability", $"Scanned {scanned} of {total} editions. Found {added} new stores.",
            scanned, total, "IGDB");
        void Note(GameDetails game, string[] stores, string? issue)
        {
            if (changes.Count < 100 && (stores.Length != 0 || issue != null))
                changes.Add(new(game.Id.ToString(), game.Name ?? "Unknown edition", stores, issue));
        }
        void Fail(GameDetails game, string message)
        {
            failures.Add(game.Id.ToString());
            Note(game, [], message);
        }

        Report();
        await foreach (var rows in query.Read(200, token))
        {
            foreach (var game in rows) targets?.Remove(game.Id);
            scanned += rows.Length;
            var batch = job.MissingOnly ? rows.Where(game => MissingLinks(game, map)).ToArray() : rows;
            count += batch.Length;
            if (batch.Length == 0) { Report(); continue; }
            Dictionary<long, IgdbGame> matches;
            try
            {
                var ids = batch.Select(game => game.IgdbId!.Value).Distinct();
                matches = (await igdb.Stores(ids, token)).ToDictionary(match => match.Id);
            }
            catch (IgdbUnavailableException error)
            {
                logger.LogWarning("Availability discovery failed. {Message}", error.Message);
                foreach (var game in batch) Fail(game, error.Message);
                Report();
                continue;
            }

            var marker = Guid.NewGuid().ToString("N");
            var writes = new List<WriteModel<GameDetails>>();
            var planned = new Dictionary<GameDetails, IgdbDiscovery?>();
            var checkedAt = clock.GetUtcNow().UtcDateTime;
            foreach (var game in batch)
            {
                if (!matches.TryGetValue(game.IgdbId!.Value, out var match))
                {
                    unmatched++;
                    Note(game, [], "IGDB did not return this edition. Existing links were kept.");
                    continue;
                }
                var discovery = Discover(game, match, map);
                planned.Add(game, discovery);
                var update = DiscoveryUpdate(game, match, discovery, checkedAt)
                    .Set("availabilityWriteId", marker);
                var identity = Identity(game) & DiscoveryGuard(game);
                var prices = discovery != null && game.ItadId != null && game.Appid is not > 0
                    ? PriceProductState.Compare(game, discovery.Listings, map) : null;
                if (prices?.Replaced == true)
                {
                    // This job makes no ITAD calls. The next price run will
                    // resolve the replacement before publishing any offers.
                    identity &= filter.Eq("usPrices.checkedAt", game.UsPrices?.CheckedAt);
                    update = update.Unset(g => g.ItadId).Unset(g => g.ItadProducts).Unset(g => g.UsPrices);
                }
                else if (prices is { Products.Count: > 0 }) update = update.Set(g => g.ItadProducts, prices.Products);
                writes.Add(new UpdateOneModel<GameDetails>(identity, update));
            }
            if (writes.Count == 0) { Report(); continue; }
            HashSet<ObjectId>? confirmed = null;
            try
            {
                var result = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                if (result.MatchedCount != writes.Count)
                {
                    var ids = planned.Keys.Select(g => g.Id);
                    confirmed = (await _games.Find(filter.In(g => g.Id, ids) & filter.Eq("availabilityWriteId", marker))
                        .Project(g => g.Id).ToListAsync(token)).ToHashSet();
                }
            }
            catch (MongoException error) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not confirm availability updates");
                foreach (var game in planned.Keys) Fail(game, "Could not confirm the update. Retry this edition.");
                Report();
                continue;
            }
            foreach (var (game, discovery) in planned)
            {
                if (confirmed != null && !confirmed.Contains(game.Id))
                {
                    Fail(game, "This edition changed during the refresh. Retry it.");
                    continue;
                }
                if (discovery == null)
                {
                    ambiguous++;
                    Note(game, [], "Steam and IGDB no longer agree. Existing links were kept. Review Provider Match.");
                    continue;
                }
                updated++;
                var stores = AddedStores(game, map, discovery.Listings);
                added += stores.Length;
                string? issue = null;
                var review = NeedsReview(game, map, discovery);
                if (review.Length != 0)
                {
                    ambiguous++;
                    issue = "Review competing links for " + string.Join(", ", review) + ".";
                }
                else if (!discovery.Ambiguous.Any(row => AdditionalLink(game, map, row)) &&
                         !discovery.Listings.Any(row => AdditionalLink(game, map, row)))
                {
                    unmatched++;
                    issue = game.Appid > 0 ? "No additional automatic store links found." : "No automatic store links found.";
                }
                Note(game, stores, issue);
            }
            Report();
        }
        if (targets is { Count: > 0 })
        {
            count += targets.Count;
            unmatched += targets.Count;
            foreach (var id in targets.Take(100 - changes.Count))
                changes.Add(new(id.ToString(), "Unavailable edition", [], "Missing, blocked or no longer linked to IGDB."));
        }
        return new(count, updated, added, unmatched, ambiguous, failures.Count, [.. failures], [.. changes]);
    }
}
