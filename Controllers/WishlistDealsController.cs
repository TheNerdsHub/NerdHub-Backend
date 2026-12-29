using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController, Route("api/wishlist-deals")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WishlistDealsController(WishlistDeals deals, PriceAlerts alerts, SteamStoreRegion region,
    IConfiguration settings, PlatformRegistry platforms) : ControllerBase
{
    [HttpGet, Authorize(Policy = Access.Member)]
    public async Task<WishlistDealsPage> Read(CancellationToken token, [StringLength(120)] string? search = null,
        bool shared = false, bool sales = false, [StringLength(80)] string? store = null, [Range(1, 100000)] int page = 1)
    {
        const int pageSize = 24;
        var map = platforms.Current;
        store = map.StoreKey(store);
        search = search?.Trim();
        var rows = (await deals.Load(null, token)).Values;
        var stores = rows.SelectMany(game => game.Offers).Select(item => item.Offer)
            .Select(offer => map.ById(offer.StoreId) ?? map.Resolve(offer.Store, "store"))
            .OfType<PlatformEntry>().Where(entry => entry.Store && !entry.Hidden && !entry.Retired)
            .DistinctBy(entry => entry.Id).OrderBy(entry => entry.Order).ThenBy(entry => entry.Name)
            .Select(entry => entry.StoreLabel ?? entry.Name).ToArray();
        var matches = rows.Where(game => (!shared || game.Interested.Length > 1) &&
                (string.IsNullOrEmpty(search) || game.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) &&
                (!sales && string.IsNullOrEmpty(store) || game.Offers.Any(item =>
                    (string.IsNullOrEmpty(store) || map.StoreKey(item.Offer.Store, item.Offer.StoreId).Equals(store, StringComparison.OrdinalIgnoreCase)) &&
                    (!sales || item.Offer.Current && (item.Offer.Price?.DiscountPercent > 0 || item.Offer.Status == PriceObservation.Free)))))
            .ToArray();
        var items = matches.OrderByDescending(game => game.Interested.Length).ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.AppId).Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        return new(items, matches.Length, pageSize, stores, region.Currency, region.Country);
    }

    public sealed record WatchResponse(PriceWatchEdit Settings, PriceAlert[] Inbox, string CurrentCountry, string CurrentCurrency,
        PriceAlerts.DiscordStatus Discord);
    private async Task<WatchResponse> ResponseFor(PriceWatch watch, CancellationToken token)
    {
        var preferences = await alerts.Preferences(watch, token);
        return new(preferences.Settings, watch.Inbox.Select(alert => alert with
        {
            Store = platforms.Current.StoreName(alert.Store, alert.StoreId)
        }).ToArray(), region.Country, region.Currency, preferences.Discord);
    }

    [HttpGet("alerts"), Authorize]
    public async Task<WatchResponse> ReadAlerts(CancellationToken token) =>
        await ResponseFor(await alerts.Get(MemberKey.For(User, settings), token), token);

    [HttpPut("alerts"), Authorize, RequestSizeLimit(80 * 1024)]
    public async Task<ActionResult<WatchResponse>> Save(PriceWatchEdit edit, CancellationToken token)
    {
        if (edit.Currency != region.Currency || edit.Country != region.Country)
            return BadRequest("The store region changed. Reload your price alerts to review your targets.");
        PriceWatch? result;
        try { result = await alerts.Save(MemberKey.For(User, settings), edit, token); }
        catch (InvalidDataException error) { return Conflict(error.Message); }
        if (result == null) return Conflict("Your price alerts changed. Reload before saving.");
        return await ResponseFor(result, token);
    }

    [HttpDelete("alerts/discord"), Authorize]
    public async Task<IActionResult> DisableDiscord(CancellationToken token) =>
        await alerts.DisableDiscord(MemberKey.For(User, settings), token)
            ? NoContent() : Conflict("Your price alerts changed. Reload and try again.");

    [HttpPost("alerts/discord/claim"), Authorize(AuthenticationSchemes = Access.BotScheme)]
    public async Task<IActionResult> Claim(CancellationToken token) =>
        await alerts.Claim(token) is { } message ? Ok(message) : NoContent();

    public sealed record Receipt(string Token, string Outcome);

    [HttpPost("alerts/discord/complete"), Authorize(AuthenticationSchemes = Access.BotScheme), RequestSizeLimit(1024)]
    public async Task<IActionResult> Complete(Receipt receipt, CancellationToken token)
    {
        if (!Guid.TryParseExact(receipt.Token, "N", out _) || receipt.Outcome is not ("sent" or "retry" or "blocked"))
            return BadRequest("Invalid price alert receipt.");
        return await alerts.Complete(receipt.Token, receipt.Outcome, token) ? NoContent() : Conflict();
    }
}
