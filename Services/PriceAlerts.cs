using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed partial class PriceAlerts(IMongoClient mongo, WishlistDeals deals, SteamStoreRegion region, TimeProvider clock,
    PlatformRegistry platforms, AccountConnections connections, IConfiguration configuration)
{
    private readonly IMongoCollection<PriceWatch> _watches =
        mongo.GetDatabase("NH-Games").GetCollection<PriceWatch>("priceWatches");

    public async Task<PriceWatch> Get(string member, CancellationToken token) =>
        await _watches.Find(watch => watch.Member == member).FirstOrDefaultAsync(token) ??
        new PriceWatch(member, new(0, false, region.Currency, region.Country, "UTC", null, null, []), []);

    public async Task<PriceWatch?> Save(string member, PriceWatchEdit edit, CancellationToken token)
    {
        if (!edit.Enabled) edit = edit with { DiscordDm = false };
        // A bot acknowledgement can advance Version without changing preferences.
        // Retry against its new state so a concurrent opt-out still takes effect.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var previous = await Get(member, token);
            if (edit.Revision != previous.Settings.Revision) return null;
            if (await Save(previous, edit, token) is { } saved) return saved;
        }
        return null;
    }

    private async Task<PriceWatch?> Save(PriceWatch previous, PriceWatchEdit edit, CancellationToken token)
    {
        var targets = edit.Targets.Select(item => item.AppId).ToHashSet();
        var delivery = edit.DiscordDm ? await Subscription(previous, edit, token) : null;
        var updated = previous with
        {
            Settings = edit with { Revision = edit.Revision + 1, DiscordLinkRevision = null },
            Discord = delivery,
            DiscordIssue = previous.Discord == delivery && delivery != null ? previous.DiscordIssue : null,
            LastDeals = previous.LastDeals?.Where(item => targets.Contains(item.AppId) &&
                item.Country == edit.Country && item.Currency == edit.Currency).ToArray()
        };
        if (edit.Enabled && targets.Count != 0)
            updated = Evaluate(updated, await deals.Load(targets, token), clock.GetUtcNow().UtcDateTime, region, platforms.Current);

        if (previous.Version == 0)
        {
            var first = updated with { Version = 1 };
            try { await _watches.InsertOneAsync(first, cancellationToken: token); }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return null;
            }
            return first;
        }
        return await Replace(updated, token);
    }

    // Worker and foreground edits both compare the document version. Worker delivery does
    // not advance the member's settings revision or silently overwrite an opt-out.
    private async Task<PriceWatch?> Replace(PriceWatch watch, CancellationToken token)
    {
        var next = watch with { Version = watch.Version + 1 };
        var result = await _watches.ReplaceOneAsync(item => item.Member == watch.Member && item.Version == watch.Version,
            next, cancellationToken: token);
        return result.MatchedCount == 1 ? next : null;
    }

    internal async Task Check(CancellationToken token)
    {
        var watches = await _watches.Find(item => item.Settings.Enabled && item.Settings.Currency == region.Currency &&
                item.Settings.Country == region.Country)
            .ToListAsync(token);
        var targets = watches.SelectMany(watch => watch.Settings.Targets).Select(item => item.AppId).ToHashSet();
        if (targets.Count == 0) return;
        var current = await deals.Load(targets, token);
        foreach (var watch in watches)
        {
            var next = Evaluate(watch, current, clock.GetUtcNow().UtcDateTime, region, platforms.Current);
            if (next != watch) await Replace(next, token);
        }
    }

    internal static PriceWatch Evaluate(PriceWatch watch, Dictionary<int, WishlistDeal> current, DateTime now, SteamStoreRegion region, PlatformMap map)
    {
        var edit = watch.Settings;
        if (!edit.Enabled || edit.Currency != region.Currency || edit.Country != region.Country || Quiet(edit, now)) return watch;
        List<PriceAlert> alerts = [];
        var last = (watch.LastDeals ?? []).ToDictionary(alert => alert.AppId);
        var changed = false;
        var createdAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        foreach (var target in edit.Targets)
        {
            if (!current.TryGetValue(target.AppId, out var game)) continue;
            // Surface one best verified offer per game. A new fetch time alone is never a new deal.
            // Loading a large wishlist can cross an expiry or the 48-hour boundary.
            // Recheck before choosing so another eligible store can still deliver.
            var offer = CurrentOffer(game, region, now);
            if (offer?.ObservedAt is not DateTime observed) continue;
            var amount = offer.Status == PriceObservation.Free ? 0 : offer.Price!.Final;
            if (amount > target.Amount)
            {
                // A later sale at the same price is a new deal, even without an expiry on Steam.
                changed |= last.Remove(game.AppId);
                continue;
            }
            if (last.TryGetValue(game.AppId, out var alert) && SameDeal(alert, offer, amount, region, map)) continue;
            last[game.AppId] = new(game.AppId, game.Name, offer.Store, region.Country, region.Currency, amount,
                observed, offer.Expiry, createdAt) { StoreId = offer.StoreId };
            alerts.Add(last[game.AppId]);
        }
        return !changed && alerts.Count == 0 ? watch : watch with
        {
            Inbox = alerts.Concat(watch.Inbox).Take(100).ToArray(),
            Discord = Enqueue(watch, alerts, createdAt),
            LastDeals = edit.Targets.Where(target => last.ContainsKey(target.AppId)).Select(target => last[target.AppId]).ToArray()
        };
    }

    private static GameOffer? CurrentOffer(WishlistDeal game, SteamStoreRegion region, DateTime now) =>
        game.Offers.FirstOrDefault(item => item.Compatible && item.Fresh && WishlistDeals.Fresh(item.Offer, region, now))?.Offer;

    private static bool SameDeal(PriceAlert alert, GameOffer offer, decimal amount, SteamStoreRegion region, PlatformMap map) =>
        alert.Country == region.Country && alert.Currency == region.Currency && alert.Amount == amount &&
        alert.Expiry == offer.Expiry && StringComparer.OrdinalIgnoreCase.Equals(
            map.StoreKey(alert.Store, alert.StoreId), map.StoreKey(offer.Store, offer.StoreId));

    private static bool Quiet(PriceWatchEdit edit, DateTime now)
    {
        if (edit.QuietFrom is not int from || edit.QuietUntil is not int until) return false;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(edit.TimeZoneId, out var zone)) return true;
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var minutes = local.Hour * 60 + local.Minute;
        return from < until ? minutes >= from && minutes < until : minutes >= from || minutes < until;
    }
}

internal sealed class PriceAlertWorker(IServiceScopeFactory factory, ILogger<PriceAlertWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try
            {
                using var scope = factory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<PriceAlerts>().Check(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not check wishlist prices. Will retry on the next pass.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
