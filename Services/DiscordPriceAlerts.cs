using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed partial class PriceAlerts
{
    private const int MaxAttempts = 3;
    private bool DiscordConfigured => !string.IsNullOrWhiteSpace(configuration["Auth:DiscordApiToken"])
        && !string.IsNullOrWhiteSpace(configuration["Auth:Authority"]);

    public sealed record DiscordStatus(string Status, string? AccountSuffix, DateTime? LastSentAt, bool Subscribed);
    internal async Task<(PriceWatchEdit Settings, DiscordStatus Discord)> Preferences(PriceWatch watch, CancellationToken token)
    {
        var link = DiscordConfigured ? await connections.VerifiedDiscord(watch.Member, token) : null;
        var active = watch.Settings.DiscordDm && Matches(watch.Discord, link);
        var status = !DiscordConfigured ? "unavailable" : link == null ? "unlinked" :
            watch.Settings.DiscordDm && !active ? "changed" : watch.DiscordIssue ??
            (watch.Discord?.DueAt != null ? "queued" : "ready");
        var suffix = link?.AccountId is { Length: > 4 } id ? id[^4..] : null;
        return (watch.Settings with { DiscordDm = active, DiscordLinkRevision = link?.Revision },
            new(status, suffix, active ? watch.Discord?.LastSentAt : null, watch.Settings.DiscordDm));
    }

    // Revocation stays available while the region or connection is changing.
    // It never requires discarding targets or accepting another store currency.
    internal async Task<bool> DisableDiscord(string member, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var watch = await Get(member, token);
            if (!watch.Settings.DiscordDm && watch.Discord == null) return true;
            if (await Replace(Stop(watch, null), token) != null) return true;
        }
        return false;
    }

    private static bool Matches(DiscordDelivery? delivery, AccountConnections.DiscordLink? link) =>
        delivery != null && link != null && delivery.AccountId == link.AccountId && delivery.VerifiedAt == link.VerifiedAt;

    // Drop pending deliveries even when the bot is offline. Scope the write
    // to the removed verification so a later consent cannot be revoked here.
    // Claim still checks the live link independently of this cleanup.
    internal async Task Detach(string member, ProviderLink removed, CancellationToken token)
    {
        if (removed.Provider != "discord" || removed.VerifiedAt is not DateTime verified) return;
        await _watches.UpdateOneAsync(watch => watch.Member == member &&
                watch.Discord!.AccountId == removed.AccountId && watch.Discord.VerifiedAt == verified,
            Builders<PriceWatch>.Update.Unset(watch => watch.Discord)
                .Unset(watch => watch.DiscordIssue)
                .Unset(watch => watch.Settings.DiscordDm)
                .Inc(watch => watch.Settings.Revision, 1L)
                .Inc(watch => watch.Version, 1L), cancellationToken: token);
    }

    private async Task<DiscordDelivery> Subscription(PriceWatch watch, PriceWatchEdit edit, CancellationToken token)
    {
        var link = DiscordConfigured ? await connections.VerifiedDiscord(watch.Member, token) : null;
        if (link == null || link.Revision != edit.DiscordLinkRevision)
            throw new InvalidDataException("Verify your Discord account in Profile and reload Price Alerts before opting in.");
        // A new account or re-verification requires fresh consent and never
        // inherits a previous recipient's pending messages or inbox history.
        return watch.Settings.DiscordDm && Matches(watch.Discord, link) &&
            watch.Settings.Country == edit.Country && watch.Settings.Currency == edit.Currency
            ? watch.Discord! : new(link.AccountId, link.VerifiedAt);
    }

    private static DiscordDelivery? Enqueue(PriceWatch watch, List<PriceAlert> matches, DateTime now)
    {
        if (!watch.Settings.DiscordDm || watch.Discord is not { } delivery || matches.Count == 0) return watch.Discord;
        var targets = watch.Settings.Targets.Select(item => item.AppId).ToHashSet();
        return delivery with
        {
            Pending = matches.Concat(delivery.Pending).Where(item => targets.Contains(item.AppId))
                .DistinctBy(item => item.AppId).ToArray(),
            DueAt = delivery.Digest == null ? now : delivery.DueAt
        };
    }

    internal sealed record DiscordOffer(int AppId, string Name, string Store, int Amount, string Currency,
        string Country, DateTime? Expiry);
    internal sealed record Dispatch(string Token, string Nonce, string DiscordId, DiscordOffer[] Alerts);

    // Claim only one recipient at a time. Version guards prevent two workers
    // claiming a digest, or a check in progress undoing a concurrent opt-out.
    internal async Task<Dispatch?> Claim(CancellationToken token)
    {
        if (!DiscordConfigured) return null;
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await _watches.Find(watch => watch.Settings.Enabled && watch.Settings.DiscordDm &&
                watch.Settings.Currency == region.Currency && watch.Settings.Country == region.Country &&
                watch.Discord!.DueAt <= now)
            .SortBy(watch => watch.Discord!.DueAt).Limit(20).ToListAsync(token);
        foreach (var watch in due)
        {
            if (watch.Discord is not { } delivery) continue;
            if (Quiet(watch.Settings, now))
            {
                await Replace(watch with { Discord = delivery with { DueAt = now.AddMinutes(1) } }, token);
                continue;
            }
            var pending = delivery.Digest?.Alerts ?? delivery.Pending;
            var current = await deals.Load(pending.Select(item => item.AppId).ToHashSet(), token);
            var link = await connections.VerifiedDiscord(watch.Member, token);
            now = clock.GetUtcNow().UtcDateTime;
            var (next, dispatch) = Prepare(watch, current, now, region, platforms.Current, link);
            if (next != watch && await Replace(next, token) != null && dispatch != null) return dispatch;
        }
        return null;
    }

    internal static (PriceWatch Watch, Dispatch? Message) Prepare(PriceWatch watch,
        Dictionary<int, WishlistDeal> current, DateTime now, SteamStoreRegion region,
        PlatformMap map, AccountConnections.DiscordLink? link)
    {
        var settings = watch.Settings;
        if (!settings.Enabled || !settings.DiscordDm || settings.Country != region.Country || settings.Currency != region.Currency ||
            watch.Discord is not { DueAt: { } due } delivery || due > now || Quiet(settings, now))
            return (watch, null);
        if (!Matches(delivery, link)) return (Stop(watch, "changed"), null);
        var digest = delivery.Digest;
        if (digest?.Attempts >= MaxAttempts) return (Finish(watch, now, "failed"), null);
        var candidates = digest?.Alerts ?? delivery.Pending;
        // Re-read offers at handoff. A refreshed observation can confirm the
        // same deal, but an expired, incompatible or superseded deal cannot.
        List<PriceAlert> eligible = [], waiting = [];
        foreach (var item in candidates)
        {
            if (item.Expiry <= now || item.CreatedAt < now.AddHours(-48) || watch.LastDeals?.Contains(item) != true ||
                !settings.Targets.Any(target => target.AppId == item.AppId && target.Amount >= item.Amount)) continue;
            if (!current.TryGetValue(item.AppId, out var game) || CurrentOffer(game, region, now) is not { } offer)
            {
                // A failed wishlist sync or unavailable price is not proof that
                // a pending match ended. Keep unclaimed items for a later check.
                if (digest == null) waiting.Add(item);
                continue;
            }
            if (SameDeal(item, offer, offer.Status == PriceObservation.Free ? 0 : offer.Price!.Final, region, map))
                eligible.Add(item);
        }
        var next = digest == null ? delivery with { Pending = waiting.ToArray() } : delivery;
        if (eligible.Count == 0)
        {
            if (waiting.Count != 0) return (watch with { Discord = next with { DueAt = now.AddMinutes(10) } }, null);
            return (Finish(watch with { Discord = next }, now, null), null);
        }
        var key = Guid.NewGuid().ToString("N");
        var nonce = digest?.Nonce ?? ObjectId.GenerateNewId().ToString();
        var leased = next with
        {
            Digest = new(nonce, eligible.ToArray(), (digest?.Attempts ?? 0) + 1, key),
            DueAt = now.AddSeconds(90)
        };
        var offers = eligible.Select(item => new DiscordOffer(item.AppId, item.Name, map.StoreName(item.Store, item.StoreId),
            decimal.ToInt32(decimal.Ceiling(item.Amount)), item.Currency, item.Country, item.Expiry)).ToArray();
        return (watch with { Discord = leased }, new(key, nonce, delivery.AccountId, offers));
    }

    internal async Task<bool> Complete(string key, string outcome, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var watch = await _watches.Find(item => item.Discord!.Digest!.Token == key).FirstOrDefaultAsync(token);
            if (watch?.Discord?.Digest?.Token != key) return false;
            var next = Acknowledge(watch, outcome, clock.GetUtcNow().UtcDateTime);
            if (await Replace(next, token) != null) return true;
        }
        return false;
    }

    internal static PriceWatch Acknowledge(PriceWatch watch, string outcome, DateTime now)
    {
        var delivery = watch.Discord!;
        var digest = delivery.Digest!;
        return outcome switch
        {
            "sent" => Finish(watch with { Discord = delivery with { LastSentAt = now } }, now, null),
            "blocked" => Stop(watch, "blocked"),
            "retry" when digest.Attempts < MaxAttempts => watch with
            {
                DiscordIssue = "retrying",
                Discord = delivery with { Digest = digest with { Token = null }, DueAt = now.AddMinutes(digest.Attempts) }
            },
            "retry" => Finish(watch, now, "failed"),
            _ => throw new ArgumentException("Unknown Discord delivery outcome.", nameof(outcome))
        };
    }

    private static PriceWatch Finish(PriceWatch watch, DateTime now, string? issue) => watch with
    {
        DiscordIssue = issue,
        Discord = watch.Discord! with { Digest = null, DueAt = watch.Discord.Pending.Length == 0 ? null : now }
    };

    private static PriceWatch Stop(PriceWatch watch, string? issue) => watch with
    {
        Settings = watch.Settings with { DiscordDm = false, Revision = watch.Settings.Revision + 1 },
        Discord = null, DiscordIssue = issue
    };
}
