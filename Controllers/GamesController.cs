using Microsoft.AspNetCore.Authorization;
using MongoDB.Driver;
using NerdHub.Authentication;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Models;
using NerdHub.Services;
using System.Text.Json.Serialization;

namespace NerdHub.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class GamesController : ControllerBase
    {
        private readonly SteamService _steamService;
        private readonly UserMappingService _userMappingService;
        private readonly ILogger<GamesController> _logger;
        private readonly UpdateJobs _jobs;
        private readonly CatalogChanges changes;

        public GamesController(SteamService steamService, UserMappingService userMappingService,
            ILogger<GamesController> logger, UpdateJobs jobs, CatalogChanges changes)
        {
            _steamService = steamService;
            _userMappingService = userMappingService;
            _logger = logger;
            _jobs = jobs;
            this.changes = changes;
        }

        [Authorize(Policy = Access.Admin)]
        [HttpGet("blacklist")]
        public async Task<int[]> GetBlacklist(CancellationToken token) =>
            (await _steamService.GetBlacklistAsync(token)).Order().ToArray();

        [Authorize(Policy = Access.Admin)]
        [HttpPost("blacklist")]
        public async Task<IActionResult> AddToBlacklist([FromBody] int appId, CancellationToken token)
        {
            if (appId <= 0) return BadRequest("App IDs must be positive.");
            var added = await _steamService.BlacklistAppsAsync([appId], token);
            return Ok(new { added, alreadyListed = 1 - added });
        }

        [Authorize(Policy = Access.Admin)]
        [HttpDelete("blacklist/{appId}")]
        public async Task<IActionResult> RemoveFromBlacklist(int appId, CancellationToken token)
        {
            if (appId <= 0) return BadRequest("App IDs must be positive.");
            await _steamService.RemoveFromBlacklistAsync(appId, token);
            return NoContent();
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("update-owned-games")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(400)] // Bad Request
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> UpdateOwnedGames([FromServices] SteamLibrarySync libraries, [FromBody] string steamIds, bool overrideExisting = false, [FromQuery] List<int>? appIdsToUpdate = null, CancellationToken token = default)
        {
            Legacy("/api/update-jobs");
            if (string.IsNullOrWhiteSpace(steamIds))
            {
                _logger.LogWarning("Invalid input: steamIds is null or empty.");
                return BadRequest("Steam IDs cannot be null or empty.");
            }

            try { _ = SteamLibrarySync.ParseSteamIds(steamIds); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            if (appIdsToUpdate?.Any(id => id <= 0) == true) return BadRequest("App IDs must be positive.");

            try
            {
                // Call the service method and capture the result
                var operationId = Guid.NewGuid().ToString();
                var result = await libraries.UpdateOwnedGamesAsync(steamIds, overrideExisting, appIdsToUpdate is { Count: > 0 } ? appIdsToUpdate : null, operationId, token);
                changes.Publish();

                // Return a detailed response
                return Ok(new
                {
                    Message = "Owned games update completed.",
                    result.UpdatedGamesCount,
                    result.SkippedGamesCount,
                    result.FailedGamesCount,
                    result.FailedToFetchGameDetails,
                    result.StoreLookupFailures,
                    result.SkippedNotInUpdateList,
                    result.SkippedDueToBlacklist
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while updating owned games.");
                return StatusCode(500, "An error occurred while updating owned games.");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("start-update")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(400)] // Bad Request
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> StartUpdate([FromBody] string steamIds,
            [FromQuery] bool overrideExisting = false, [FromQuery] List<int>? appIdsToUpdate = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(steamIds)) return BadRequest("Steam IDs cannot be null or empty.");

            return await Enqueue(new UpdateRequest
            {
                Kind = "libraries", SteamIds = steamIds.Split(','),
                OverrideExisting = overrideExisting, AppIds = appIdsToUpdate?.ToArray() ?? []
            }, cancellationToken);
        }

        /// <summary>
        /// Returns the game list. The response is a slim projection: descriptions,
        /// requirements, screenshots and movies are only served by the detail endpoint.
        /// The total match count is returned in the X-Total-Count header.
        /// </summary>
        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> GetAllGames([FromQuery] GameListQuery query, CancellationToken cancellationToken)
        {
            Legacy("/api/catalog");
            try
            {
                var (games, totalCount) = await _steamService.GetAllGamesAsync(query, cancellationToken);
                if (games.Count > 0)
                {
                    var identities = await _userMappingService.ReadIdentitiesAsync(cancellationToken);
                    foreach (var game in games) identities.Collapse(game);
                }
                Response.Headers["X-Total-Count"] = totalCount.ToString();
                return Ok(games);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while fetching all games.");
                return StatusCode(500, "An error occurred while fetching all games.");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpDelete("{appid}")]
        public async Task<IActionResult> DeleteGame(int appid,
            [FromServices] GameMerges merges, CancellationToken token)
        {
            if (appid <= 0) return BadRequest("App IDs must be positive.");
            var result = await merges.Delete(Builders<GameDetails>.Filter.Eq(game => game.Appid, appid), token);
            if (result == GameMerges.MergeResult.Missing)
                return NotFound($"App ID {appid} is no longer in the catalog.");
            if (result == GameMerges.MergeResult.Stale) return Conflict("This game is part of a merged title.");

            changes.Publish();
            return NoContent();
        }

        [HttpGet("{appid}")]
        [ProducesResponseType<GameDetailResponse>(200)] // OK
        [ProducesResponseType(404)] // Not Found
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> GetGameById(int appid, CancellationToken token)
        {
            try
            {
                var game = await _steamService.GetGameByIdAsync(appid, token);
                if (game == null)
                {
                    return NotFound($"Game with AppID {appid} not found.");
                }

                (await _userMappingService.ReadIdentitiesAsync(token)).Collapse(game);
                return Ok(new GameDetailResponse(game, await HttpContext.CanReadOwners()));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while fetching the game with AppID {appid}.", appid);
                return StatusCode(500, "An error occurred while fetching the game.");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("update-game-info/{appid}")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(404)] // Not Found
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> UpdateGameInfo(int appid, CancellationToken token)
        {
            Legacy("/api/update-jobs");
            try
            {
                var updatedGame = await _steamService.UpdateGameInfoAsync(appid, token);
                changes.Publish();
                if (updatedGame == null)
                {
                    return NotFound(new { message = $"Game with AppID {appid} not found or could not be updated." });
                }

                return Ok(new { message = $"Game with AppID {appid} updated successfully." });
            }
            catch (BlacklistedAppIdException) { return Conflict("This game is excluded from Steam updates."); }
            catch (HttpRequestException) { return StatusCode(502, "Steam could not provide the game details."); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while updating the game with AppID {appid}.", appid);
                return StatusCode(500, new { message = "An error occurred while updating the game." });
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpPost("get-usernames")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(400)] // Bad Request
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> GetUsernames([FromBody] List<string> steamIds, CancellationToken token)
        {
            try
            {
                if (steamIds.Count > 500) return BadRequest("Too many Steam IDs.");
                if (steamIds.Any(id => id is null)) return BadRequest("Steam IDs cannot be null.");
                var mappings = (await _userMappingService.GetSteamMappingsAsync(token, steamIds))
                    .ToDictionary(mapping => mapping.SteamId);
                var usernames = new Dictionary<string, object>();
                foreach (var steamId in steamIds.Distinct())
                {
                    mappings.TryGetValue(steamId, out var mapping);
                    usernames[steamId] = new
                    {
                        username = mapping?.Username ?? "Unknown User",
                        nickname = mapping?.Nickname
                    };
                }
                return Ok(usernames);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to fetch usernames.");
                return StatusCode(500, "An error occurred while fetching usernames.");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("add-or-update-user-mapping")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(400)] // Bad Request
        [ProducesResponseType(409)] // Account already linked
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> AddOrUpdateUserMapping([FromBody] UserMappingEdit edit, CancellationToken token)
        {
            if (edit.CreateOnly && edit.Expected != null) return BadRequest("Choose either add or edit.");
            var userMapping = new UserMapping
            {
                SteamId = string.IsNullOrWhiteSpace(edit.SteamId) ? null : edit.SteamId.Trim(),
                DiscordId = string.IsNullOrWhiteSpace(edit.DiscordId) ? null : edit.DiscordId.Trim(),
                Username = edit.Username, Nickname = edit.Nickname
            };
            if (userMapping.SteamId is null && userMapping.DiscordId is null)
            {
                const string missingId = "Enter a Steam ID or a Discord ID.";
                ModelState.AddModelError(nameof(userMapping.DiscordId), missingId);
                return ValidationProblem(detail: missingId);
            }
            if (userMapping.SteamId != null && !IsSteamId(userMapping.SteamId))
                return BadRequest("Steam IDs must contain 17 digits.");
            if (userMapping.DiscordId is { } discordId &&
                (discordId[0] == '0' || !discordId.All(char.IsAsciiDigit) || !ulong.TryParse(discordId, out _)))
                return BadRequest("Enter a numeric Discord user ID.");
            if (string.IsNullOrWhiteSpace(userMapping.Username) || userMapping.Username.Length > 80)
                return BadRequest("Enter a username with 1 to 80 characters.");

            try
            {
                if (!await _userMappingService.AddOrUpdateUserMappingAsync(userMapping, edit.Expected, edit.CreateOnly, token))
                    return Conflict("This account changed. Reload accounts and review the current IDs before saving.");
                changes.Publish();
                return Ok(new { message = "Account saved." });
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return Conflict("That ID already belongs to a linked account. Edit the existing account or link the second Steam account as an alt.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to save the user mapping.");
                return StatusCode(500, "An error occurred while adding or updating the user mapping.");
            }
        }

        public sealed record AccountPrimaryEdit([property: JsonRequired] string? PrimarySteamId,
            UserMappingSnapshot? Expected = null, UserMappingSnapshot? ExpectedPrimary = null);

        [Authorize(Policy = Access.Admin)]
        [HttpPut("accounts/{steamId}/primary")]
        public async Task<IActionResult> SetAccountPrimary(string steamId, AccountPrimaryEdit edit, CancellationToken token)
        {
            var primary = edit.PrimarySteamId;
            if (!IsSteamId(steamId) || primary != null && (!IsSteamId(primary) || primary == steamId))
                return BadRequest("Choose two different Steam accounts with valid Steam IDs.");

            var result = await _userMappingService.SetPrimaryAsync(steamId, primary, edit.Expected, edit.ExpectedPrimary, token);
            if (result == UserMappingService.LinkResult.Missing) return NotFound("A Steam account was not found.");
            if (result == UserMappingService.LinkResult.Conflict)
                return Conflict("Choose an unlinked Steam alt without its own Discord ID and a different primary account. Refresh if the accounts changed.");
            changes.Publish();
            return NoContent();
        }

        private static bool IsSteamId(string? id) => id is { Length: 17 } && id.All(char.IsAsciiDigit);

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet("get-all-usernames")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(500)] // Internal Server Error
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> GetAllUsernames([FromServices] AccountConnections accounts,
            CancellationToken token, [FromQuery] bool includeProfileClaims = false)
        {
            try
            {
                _logger.LogInformation("Received request to fetch all usernames.");
                var userMappings = await _userMappingService.GetAllUserMappingsAsync(token);
                var claims = includeProfileClaims && User.Identity?.IsAuthenticated == true && !Access.IsBot(User)
                    ? await accounts.ClaimedKeys(userMappings, token) : null;
                var response = userMappings.Select(mapping => new
                {
                    SteamId = mapping.SteamId,
                    Username = mapping.Username,
                    Nickname = mapping.Nickname,
                    DiscordId = mapping.DiscordId,
                    PrimarySteamId = mapping.AlternateOf,
                    ProfileClaimed = claims == null ? (bool?)null :
                        claims.Contains($"steam:{mapping.SteamId}") || claims.Contains($"discord:{mapping.DiscordId}"),
                    CanLinkAsAlt = mapping.SteamId != null && mapping.PrimarySteamId is null && string.IsNullOrWhiteSpace(mapping.DiscordId)
                }).ToList();
                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while fetching all usernames.");
                return StatusCode(500, "An error occurred while fetching all usernames.");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpGet("update-progress/{operationId}")]
        public async Task<IActionResult> GetUpdateProgress(string operationId, CancellationToken cancellationToken)
        {
            var job = await _jobs.GetAsync(operationId, cancellationToken);
            return job is null ? NotFound("Operation not found.") : Ok(job.Progress);
        }

        [Authorize(Policy = Access.Admin)]
        [HttpGet("update-result/{operationId}")]
        public async Task<IActionResult> GetUpdateResult(string operationId, CancellationToken cancellationToken)
        {
            var job = await _jobs.GetAsync(operationId, cancellationToken);
            return job?.ResultJson is { } json ? Content(json, "application/json") : NotFound("Result not found.");
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("start-price-update")]
        public Task<IActionResult> StartPriceUpdate([FromQuery] int batchSize = 400,
            CancellationToken cancellationToken = default) =>
            Enqueue(new UpdateRequest { Kind = "prices", BatchSize = batchSize }, cancellationToken);

        [Authorize(Policy = Access.Admin)]
        [HttpPost("start-game-info-update")]
        public Task<IActionResult> StartGameInfoUpdate(CancellationToken cancellationToken) =>
            Enqueue(new UpdateRequest { Kind = "metadata" }, cancellationToken);

        private async Task<IActionResult> Enqueue(UpdateRequest request, CancellationToken cancellationToken)
        {
            Legacy("/api/update-jobs");
            UpdateRequest normalized;
            try { normalized = UpdateJobRequest.Normalize(request); }
            catch (ArgumentException exception) { return BadRequest(exception.Message); }
            var job = UpdateJobRequest.CreateJob(normalized, Guid.NewGuid().ToString());
            var operationId = await _jobs.EnqueueAsync(job, cancellationToken);
            return Ok(new { operationId });
        }

        private void Legacy(string successor)
        {
            Response.Headers.Link = $"<{successor}>; rel=\"successor-version\"";
            _logger.LogInformation("Legacy action {Action} called. Replacement {Successor}",
                ControllerContext.ActionDescriptor.ActionName, successor);
        }

        [Authorize(Policy = Access.Member)]
        [HttpGet("{appId}/playtime")]
        [ProducesResponseType(200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetGamePlaytime(int appId, CancellationToken token)
        {
            try
            {
                _logger.LogInformation("Received request to get playtime data for game with AppID {AppId}.", appId);

                var game = await _steamService.GetPlaytimeAsync(appId, token);
                if (game == null)
                {
                    _logger.LogWarning("Game with AppID {AppId} not found.", appId);
                    return NotFound("Game not found");
                }

                (await _userMappingService.ReadIdentitiesAsync(token)).Collapse(game);
                var playtimeResponse = new
                {
                    appId,
                    name = game.Name,
                    total_playtime_minutes = game.TotalPlaytimeMinutes,
                    total_playtime_formatted = game.TotalPlaytimeFormatted,
                    last_played_date = game.LastPlayedDate,
                    last_played_date_formatted = game.LastPlayedDateFormatted,
                    playtime_by_user = game.PlaytimeByUser,
                    owner_platforms = game.OwnerPlatforms
                };

                _logger.LogInformation("Successfully retrieved playtime data for AppID {AppId}.", appId);
                return Ok(playtimeResponse);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while retrieving playtime data for AppID {AppId}.", appId);
                return StatusCode(500, "An error occurred while retrieving playtime data.");
            }
        }
    }
}
