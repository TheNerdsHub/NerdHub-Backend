using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Authentication;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/steam")]
public sealed class SteamSocialController(SteamSocialService steam) : ControllerBase
{
    [Authorize(Policy = Access.MemberOrBot)]
    [HttpGet("wishlists")]
    public async Task<IActionResult> Wishlists([FromQuery] string? steamId, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await steam.ReadWishlistsAsync(steamId, token));
    }

    [HttpGet("games/{appId:int:min(1)}/achievements")]
    public async Task<IActionResult> Achievements(int appId, CancellationToken token)
    {
        if (!await steam.IsCatalogGameAsync(appId, token)) return NotFound();
        if (!steam.IsConfigured) return Problem("Steam achievement sync requires a configured Steam Web API key.", statusCode: 503);
        try
        {
            return Ok(await steam.GetAchievementsAsync(appId, token));
        }
        catch (Exception exception) when (SteamSocialService.IsSteamFailure(exception, token))
        {
            return Problem("Steam did not provide the achievement list for this game.", statusCode: 502);
        }
    }

    [Authorize(Policy = Access.MemberOrBot)]
    [HttpGet("games/{appId:int:min(1)}/achievement-progress")]
    public async Task<IActionResult> AchievementProgress(int appId, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        var owners = await steam.GetSteamOwnersAsync(appId, token);
        if (owners is null) return NotFound();
        if (!steam.IsConfigured) return Problem("Steam achievement sync requires a configured Steam Web API key.", statusCode: 503);
        if (owners.Length == 0) return Ok(Array.Empty<object>());
        try
        {
            var achievements = await steam.GetAchievementsAsync(appId, token);
            return achievements.Length == 0 ? Ok(Array.Empty<object>()) : Ok(await steam.GetProgressAsync(appId, owners, token));
        }
        catch (Exception exception) when (SteamSocialService.IsSteamFailure(exception, token))
        {
            return Problem("Steam did not provide the achievement list for this game.", statusCode: 502);
        }
    }
}
