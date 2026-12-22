using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Driver;
using NerdHub.Authentication;
using Microsoft.AspNetCore.Mvc;
using NerdHub.Models;
using NerdHub.Services;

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

        public GamesController(SteamService steamService, UserMappingService userMappingService,
            ILogger<GamesController> logger, UpdateJobs jobs)
        {
            _steamService = steamService;
            _userMappingService = userMappingService;
            _logger = logger;
            _jobs = jobs;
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
        public async Task<IActionResult> UpdateOwnedGames([FromBody] string steamIds, bool overrideExisting = false, [FromQuery] List<int>? appIdsToUpdate = null)
        {
            if (string.IsNullOrWhiteSpace(steamIds))
            {
                _logger.LogWarning("Invalid input: steamIds is null or empty.");
                return BadRequest("Steam IDs cannot be null or empty.");
            }

            try { _ = SteamService.ParseSteamIds(steamIds); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            if (appIdsToUpdate?.Any(id => id <= 0) == true) return BadRequest("App IDs must be positive.");

            try
            {
                // Call the service method and capture the result
                var operationId = Guid.NewGuid().ToString();
                var result = await _steamService.UpdateOwnedGamesAsync(steamIds, overrideExisting, appIdsToUpdate is { Count: > 0 } ? appIdsToUpdate : null, operationId);

                // Return a detailed response
                return Ok(new
                {
                    Message = "Owned games update completed.",
                    result.UpdatedGamesCount,
                    result.SkippedGamesCount,
                    result.FailedGamesCount,
                    result.FailedToFetchGameDetails,
                    result.SkippedNotInUpdateList,
                    result.SkippedDueToBlacklist
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while updating owned games for Steam IDs: {SteamIds}", steamIds);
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

            string[] accounts;
            try { accounts = SteamService.ParseSteamIds(steamIds); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            if (appIdsToUpdate?.Any(id => id <= 0) == true) return BadRequest("App IDs must be positive.");

            return await Enqueue(new UpdateJob
            {
                Kind = UpdateJobKind.Libraries,
                SteamIds = string.Join(",", accounts.Order(StringComparer.Ordinal)),
                OverrideExisting = overrideExisting,
                AppIds = appIdsToUpdate is { Count: > 0 } ? appIdsToUpdate.Distinct().Order().ToList() : null
            }, cancellationToken);
        }

        /// <summary>
        /// Returns the game list. The response is a slim projection: descriptions,
        /// requirements, screenshots and movies are only served by the detail endpoint.
        /// The total match count is returned in the X-Total-Count header.
        /// </summary>
        [HttpGet]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> GetAllGames([FromQuery] GameListQuery query, CancellationToken cancellationToken)
        {
            try
            {
                var (games, totalCount) = await _steamService.GetAllGamesAsync(query, cancellationToken);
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
        public async Task<IActionResult> DeleteGame(int appid, [FromServices] IMemoryCache cache,
            [FromServices] GameMerges merges, CancellationToken token)
        {
            if (appid <= 0) return BadRequest("App IDs must be positive.");
            var result = await merges.Delete(Builders<GameDetails>.Filter.Eq(game => game.Appid, appid), token);
            if (result == GameMerges.MergeResult.Missing)
                return NotFound($"App ID {appid} is no longer in the catalog.");
            if (result == GameMerges.MergeResult.Stale) return Conflict("This game is part of a merged title.");

            cache.Remove(CatalogController.FiltersCacheKey);
            return NoContent();
        }

        [HttpGet("{appid}")]
        [ProducesResponseType(200)] // OK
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

                return Ok(game);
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
            try
            {
                var updatedGame = await _steamService.UpdateGameInfoAsync(appid, token);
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
                var mappings = (await _userMappingService.GetUserMappingsAsync(steamIds, token))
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
        public async Task<IActionResult> AddOrUpdateUserMapping([FromBody] UserMapping userMapping)
        {
            if (userMapping.SteamId.Length != 17 || !userMapping.SteamId.All(char.IsAsciiDigit) ||
                string.IsNullOrWhiteSpace(userMapping.Username) || userMapping.Username.Length > 80)
                return BadRequest("A valid Steam ID and username are required.");

            try
            {
                _logger.LogInformation("Received request to add or update user mapping for SteamId: {SteamId}", userMapping.SteamId);
                await _userMappingService.AddOrUpdateUserMappingAsync(
                    userMapping.SteamId, 
                    userMapping.Username, 
                    userMapping.Nickname, 
                    userMapping.DiscordId
                );
                _logger.LogInformation("From Controller: Successfully added or updated user mapping for SteamId: {SteamId}", userMapping.SteamId);
                return Ok(new { message = $"User mapping for SteamId {userMapping.SteamId} updated successfully." });
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return Conflict("This Discord account is already linked to another Steam account.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while adding or updating the user mapping for SteamId: {SteamId}", userMapping.SteamId);
                return StatusCode(500, "An error occurred while adding or updating the user mapping.");
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet("get-all-usernames")]
        [ProducesResponseType(200)] // OK
        [ProducesResponseType(500)] // Internal Server Error
        public async Task<IActionResult> GetAllUsernames()
        {
            try
            {
                _logger.LogInformation("Received request to fetch all usernames.");
                var userMappings = await _userMappingService.GetAllUserMappingsAsync();
                var response = userMappings.Select(mapping => new
                {
                    SteamId = mapping.SteamId,
                    Username = mapping.Username,
                    Nickname = mapping.Nickname,
                    DiscordId = mapping.DiscordId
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
        public async Task<IActionResult> StartPriceUpdate([FromQuery] int batchSize = 400,
            CancellationToken cancellationToken = default)
        {
            if (batchSize is < 1 or > 500) return BadRequest("Batch size must be between 1 and 500.");

            return await Enqueue(new UpdateJob { Kind = UpdateJobKind.Prices, BatchSize = batchSize },
                cancellationToken);
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPost("start-game-info-update")]
        public Task<IActionResult> StartGameInfoUpdate(CancellationToken cancellationToken) =>
            Enqueue(new UpdateJob { Kind = UpdateJobKind.Metadata }, cancellationToken);

        private async Task<IActionResult> Enqueue(UpdateJob job, CancellationToken cancellationToken)
        {
            var operationId = await _jobs.EnqueueAsync(job, cancellationToken);
            return Ok(new { operationId });
        }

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

                var playtimeResponse = new
                {
                    appId,
                    name = game.Name,
                    total_playtime_minutes = game.TotalPlaytimeMinutes,
                    total_playtime_formatted = game.TotalPlaytimeFormatted,
                    last_played_date = game.LastPlayedDate,
                    last_played_date_formatted = game.LastPlayedDateFormatted,
                    playtime_by_user = game.PlaytimeByUser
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
