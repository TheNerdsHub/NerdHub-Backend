using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class DiscordPriceAlertsTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 17, 0, 0, DateTimeKind.Utc);
    private static readonly AccountConnections.DiscordLink Link = new(1, "123456789012345678", Start.AddDays(-1));
    private static readonly SteamStoreRegion Region = new(new ConfigurationBuilder().Build());
    private static readonly PlatformMap Map = new(PlatformSeed.Create());
    private static PriceWatch Watch => new("my-profile", new(2, true, "USD", "us", "UTC", null, null,
        [new(42, 1000), new(43, 600)]) { DiscordDm = true }, [])
    {
        Discord = new(Link.AccountId, Link.VerifiedAt)
    };

    private static Dictionary<int, WishlistDeal> Prices(int first = 400, int second = 500, DateTime? expiry = null)
    {
        WishlistDeal Deal(int appId, int amount) => new(appId, "Game " + appId, true, ["Someone"], Start,
            [new(new("Steam", new() { Currency = "USD", Final = amount }, "priced", "us", Start, expiry, null), true, true)]);
        return new() { [42] = Deal(42, first), [43] = Deal(43, second) };
    }

    private static PriceWatch Check(PriceWatch watch, int first = 400, int second = 500, DateTime? expiry = null) =>
        PriceAlerts.Evaluate(watch, Prices(first, second, expiry), Start, Region, Map);

    private static (PriceWatch Watch, PriceAlerts.Dispatch? Message) Claim(PriceWatch watch, int seconds = 0,
        int first = 400, int second = 500, DateTime? expiry = null) =>
        PriceAlerts.Prepare(watch, Prices(first, second, expiry), Start.AddSeconds(seconds), Region, Map, Link);

    [Fact]
    public void ExistingMembersNeverOptInByDefaultAndPendingDeliveriesStayPrivate()
    {
        MongoMapping.Register();
        var old = new PriceWatch("member", new(2, true, "USD", "us", "UTC", null, null, [new(42, 700)]), []);
        var document = old.ToBsonDocument();
        Assert.False(document["settings"].AsBsonDocument.Contains("discordDm"));
        var result = Check(BsonSerializer.Deserialize<PriceWatch>(document));
        Assert.Single(result.Inbox);
        Assert.Null(result.Discord);
        Assert.Null(Claim(result).Message);
        var waiting = Check(Watch);
        var (claimed, message) = Claim(BsonSerializer.Deserialize<PriceWatch>(waiting.ToBsonDocument()));
        Assert.Equal([42, 43], message!.Alerts.Select(item => item.AppId));
        Assert.DoesNotContain(Link.AccountId, JsonSerializer.Serialize(claimed));
        Assert.DoesNotContain(message.Token, JsonSerializer.Serialize(claimed));
        Assert.DoesNotContain("my-profile", JsonSerializer.Serialize(message));
        Assert.DoesNotContain("Someone", JsonSerializer.Serialize(message));
        Assert.Null(Claim(claimed).Message);
        var sent = PriceAlerts.Acknowledge(claimed, "sent", Start);
        Assert.Equal(Start, sent.Discord!.LastSentAt);
        Assert.Null(sent.Discord.DueAt);
        Assert.Same(sent, Check(sent));
        Assert.Equal(Watch.Settings.Revision, sent.Settings.Revision);
    }

    [Fact]
    public void ChangesDuringDeliveryAreKeptSeparateAndOnlyLatestMatchingPricesSurvive()
    {
        var (claimed, original) = Claim(Check(Watch));
        var during = Check(Check(claimed, 200, 300), 100, 300);
        Assert.Equal([400, 500], original!.Alerts.Select(item => item.Amount));
        Assert.Equal(2, during.Discord!.Pending.Length);
        Assert.Null(Claim(during, 2, 100, 300).Message);
        var finished = PriceAlerts.Acknowledge(during, "sent", Start);
        var (_, next) = Claim(finished, 3, 100, 300);
        Assert.Equal([100, 300], next!.Alerts.Select(item => item.Amount));
        Assert.NotEqual(original.Nonce, next.Nonce);
        Assert.Equal(5, finished.Inbox.Length);
    }

    [Fact]
    public void RetriesAreDelayedBoundedAndUseTheSameDiscordNonceWithNewReceipts()
    {
        var (claimed, first) = Claim(Check(Watch));
        var retry = PriceAlerts.Acknowledge(claimed, "retry", Start);
        Assert.Null(Claim(retry, 59).Message);
        var (secondClaim, second) = Claim(retry, 60);
        Assert.NotEqual(first!.Token, second!.Token);
        Assert.Equal(first.Nonce, second.Nonce);
        // Simulate the worker vanishing without a receipt.
        Assert.Null(Claim(secondClaim, 149).Message);
        var (thirdClaim, third) = Claim(secondClaim, 150);
        Assert.Equal(first.Nonce, third!.Nonce);
        Assert.NotEqual(second.Token, third.Token);
        var failed = PriceAlerts.Acknowledge(thirdClaim, "retry", Start.AddSeconds(151));
        Assert.Equal("failed", failed.DiscordIssue);
        Assert.Null(failed.Discord!.DueAt);
        Assert.Null(Claim(failed, 1000).Message);
        Assert.Equal(claimed.Inbox, failed.Inbox);
        Assert.NotNull(Claim(Check(failed, 200), 1001, 200).Message);
    }

    [Fact]
    public void AChangedOrRevokedLinkNeverInheritsConsentEvenForTheSameAccount()
    {
        var waiting = Check(Watch);
        AccountConnections.DiscordLink?[] changed = [null, Link with { AccountId = "999" },
            Link with { VerifiedAt = Link.VerifiedAt.AddHours(1) }];
        foreach (var link in changed)
        {
            var (next, message) = PriceAlerts.Prepare(waiting, Prices(), Start, Region, Map, link);
            Assert.Null(message);
            Assert.False(next.Settings.DiscordDm);
            Assert.True(next.Settings.Enabled);
            Assert.Equal(waiting.Settings.Revision + 1, next.Settings.Revision);
            Assert.Equal("changed", next.DiscordIssue);
            Assert.Null(next.Discord);
            Assert.Equal(waiting.Inbox, next.Inbox);
        }
        var blocked = PriceAlerts.Acknowledge(Claim(waiting).Watch, "blocked", Start);
        Assert.False(blocked.Settings.DiscordDm);
        Assert.Null(blocked.Discord);
        Assert.Equal("blocked", blocked.DiscordIssue);
        Assert.Equal(3, Check(blocked, 300).Inbox.Length);
    }

    [Fact]
    public void HandoffRechecksRegionTargetsQuietHoursAgeOfferAndCompatibility()
    {
        var waiting = Check(Watch);
        Assert.Null(Claim(waiting with { Settings = waiting.Settings with { DiscordDm = false } }).Message);
        Assert.Null(Claim(waiting with { Settings = waiting.Settings with { Enabled = false } }).Message);
        Assert.Null(Claim(waiting with { Settings = waiting.Settings with { Country = "ca" } }).Message);
        Assert.Null(Claim(waiting with { Settings = waiting.Settings with { Targets = [] } }).Message);
        var quiet = waiting with { Settings = waiting.Settings with { QuietFrom = 900, QuietUntil = 1080 } };
        Assert.Null(Claim(quiet).Message);
        Assert.NotNull(Claim(quiet, 3600).Message);
        Assert.Null(Claim(waiting, 48 * 3600 + 1).Message);
        Assert.Null(Claim(Check(Watch, expiry: Start.AddMinutes(1)), 60, expiry: Start.AddMinutes(1)).Message);
        var newPrice = Claim(waiting, 1, 300);
        Assert.Equal(43, Assert.Single(newPrice.Message!.Alerts).AppId);
        var prices = Prices();
        prices[42] = prices[42] with { Offers = [prices[42].Offers[0] with { Compatible = false }] };
        prices.Remove(43);
        var (cancelled, none) = PriceAlerts.Prepare(waiting, prices, Start, Region, Map, Link);
        Assert.Null(none);
        Assert.Equal(Start.AddMinutes(10), cancelled.Discord!.DueAt);
        Assert.Null(Claim(cancelled, 599).Message);
        Assert.Equal(2, Claim(cancelled, 600).Message!.Alerts.Length);
        Assert.Null(PriceAlerts.Prepare(cancelled, prices, Start.AddHours(49), Region, Map, Link).Watch.Discord!.DueAt);
    }

    [Fact]
    public void OneMissingWishlistItemDoesNotDelayOrDuplicateOtherMatches()
    {
        var waiting = Check(Watch);
        var prices = Prices();
        prices.Remove(43);
        var (claimed, first) = PriceAlerts.Prepare(waiting, prices, Start, Region, Map, Link);
        Assert.Equal(42, Assert.Single(first!.Alerts).AppId);
        var received = PriceAlerts.Acknowledge(claimed, "sent", Start);
        Assert.Equal(43, Assert.Single(Claim(received, 1).Message!.Alerts).AppId);
        var (changed, none) = Claim(received, 1, second: 900);
        Assert.Null(none);
        Assert.Null(changed.Discord!.DueAt);
    }
}
