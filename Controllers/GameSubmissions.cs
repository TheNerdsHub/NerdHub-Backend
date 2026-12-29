using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

public sealed partial class ManualGamesController
{
    private sealed record Submitter(string Member, string Name, string? SteamId = null)
    {
        // Confirmation of the displayed choice only. Never accept an owner
        // identity from the client, even when this value matches.
        public string Revision => Fingerprint($"owner:{Member}:{SteamId}:{Name}");
    }

    private static string Fingerprint(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string SubmissionLabel(string? username, string member)
    {
        var login = username?.Trim();
        return login is { Length: > 0 and <= 80 } && !login.Contains('@') && !login.Any(char.IsControl)
            ? login : "NerdHub member " + Fingerprint("game-label:" + member)[..12];
    }

    private async Task<Submitter?> ResolveSubmitter(CancellationToken token)
    {
        if (User.Identity?.IsAuthenticated != true) return null;
        var member = MemberKey.For(User, settings);
        var record = await connections.Find(member, token);
        if (record?.Links.Where(item => item.Provider == "steam").ToArray() is [{ VerifiedAt: not null } link] &&
            record.OwnershipKeys?.Contains("steam:" + link.AccountId) == true)
        {
            var mapping = AccountConnections.Resolve(await users.GetAllUserMappingsAsync(token), "steam", link.AccountId);
            if (mapping?.Primary is { SteamId: { } id } primary && AccountConnections.Current(link, mapping))
                return new(member, string.IsNullOrWhiteSpace(primary.Nickname) ? primary.Username : primary.Nickname, id);
        }

        // Neither an unreviewed Steam claim nor a Discord-only approval grants
        // ownership of a Steam library. Keep email, subject and private profile
        // fields out of the member-visible named owner.
        return new(member, SubmissionLabel(User.FindFirst("preferred_username")?.Value, member));
    }

    [HttpGet("submissions")]
    [Authorize(Policy = Access.Member)]
    public async Task<IActionResult> SubmissionOptions(CancellationToken token)
    {
        var owner = await ResolveSubmitter(token);
        return Ok(new { igdb = igdb.Enabled, owner = owner?.Name, linked = owner?.SteamId != null,
            ownerRevision = owner?.Revision });
    }

    private Task<GameSubmissionCatalog> SubmissionCatalog(CancellationToken token) =>
        changes.Read("submission-catalog", async () =>
        {
            var fields = Builders<GameDetails>.Projection;
            var games = await _games.Find(_ => true).Project<GameDetails>(fields
                .Include(game => game.Name).Include(game => game.SearchAliases)
                .Include(game => game.Appid).Include(game => game.IgdbId)
                .Include(game => game.PlatformName).Include(game => game.LibrarySource)).ToListAsync(token);
            return new GameSubmissionCatalog(games, await merges.Read(token));
        });

    private async Task<bool> SubmissionExists(NewGameForm form, CancellationToken token)
    {
        if (form.AppId is { } appId) return await _games.Find(game => game.Appid == appId).AnyAsync(token);
        if (form.IgdbId is { } igdbId) return await _games.Find(game => game.IgdbId == igdbId).AnyAsync(token);
        // A running import can have saved editions since the cached suggestion
        // index was built. Read only the fields that can establish a duplicate.
        var games = await _games.Find(_ => true).Project<GameDetails>(Builders<GameDetails>.Projection
            .Include(game => game.Name).Include(game => game.Appid)
            .Include(game => game.PlatformName).Include(game => game.LibrarySource)).ToListAsync(token);
        return GameSubmissionCatalog.HasDuplicate(games, form.Name!, form.Platform!, platforms.Current);
    }

    [HttpGet("submissions/suggestions")]
    [Authorize(Policy = Access.Member)]
    public async Task<IActionResult> Suggestions([FromQuery, StringLength(200)] string? title,
        [FromQuery, StringLength(80)] string? platform, int? appId, long? igdbId, CancellationToken token)
    {
        if (appId is <= 0 || igdbId is <= 0 || appId != null && igdbId != null)
            return BadRequest("Enter one positive Steam app ID or IGDB ID.");
        if (string.IsNullOrWhiteSpace(title) && appId == null && igdbId == null) return Ok(Array.Empty<object>());
        return Ok((await SubmissionCatalog(token)).Find(title, platform, appId, igdbId, platforms.Current));
    }

    // Search only public provider titles. The metadata and account-management
    // endpoints, including all relink and update operations, remain admin-only.
    [HttpGet("submissions/search")]
    [Authorize(Policy = Access.Member)]
    public async Task<IActionResult> SearchForSubmission(string? provider, [FromQuery, StringLength(200)] string? title,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title)) return BadRequest("Enter a game title.");
        if (provider == "steam")
        {
            try
            {
                var results = await steam.SearchTitlesAsync(title.Trim(), token);
                var blocked = await steam.GetBlacklistAsync(token);
                return Ok(results.Where(item => !blocked.Contains(item.Id)).Select(item => new { item.Id, item.Name }));
            }
            catch (Exception error) when (SteamMatchReview.LookupFailed(error, token))
            { return Problem("Steam search is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway); }
        }
        if (provider != "igdb") return BadRequest("Choose Steam or IGDB.");
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var results = await igdb.Search(title.Trim(), token);
            return Ok(results.Select(game => new
            {
                game.Id, game.Name, year = game.ReleasedAt?.Year, type = game.GameType?.Type,
                platforms = game.Platforms?.Select(platform => platform.Name)
            }));
        }
        catch (IgdbUnavailableException error) { return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway); }
    }

    [HttpPost("submissions")]
    [Authorize(Policy = Access.Member)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Submit([FromForm] NewGameForm form, CancellationToken token)
    {
        // Reject privileged fields explicitly, even when the binder would
        // silently ignore them (including sparse Owners[...] indices).
        string[] allowed = ["AppId", "IgdbId", "Name", "Platform", "Description", "AddMe", "ExpectedOwner"];
        if (Request.Form.Any(item => !allowed.Contains(item.Key, StringComparer.OrdinalIgnoreCase) || item.Value.Count != 1) ||
            Request.Form.Files.Count > 1 || Request.Form.Files.Any(file => !file.Name.Equals("Cover", StringComparison.OrdinalIgnoreCase)))
            return BadRequest("A new game can only be added for yourself or without an owner.");
        if ((form.AppId != null || form.IgdbId != null) &&
            (!string.IsNullOrWhiteSpace(form.Name) || !string.IsNullOrWhiteSpace(form.Description) || form.Cover != null))
            return BadRequest("Provider games use the title, description and cover from the selected provider.");
        return await CreateGame(form, token);
    }
}
