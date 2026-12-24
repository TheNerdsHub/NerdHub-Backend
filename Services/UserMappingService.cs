using MongoDB.Driver;
using NerdHub.Models;
using Microsoft.Extensions.Logging;

namespace NerdHub.Services
{
    public class UserMappingService
    {
        internal static readonly FilterDefinition<UserMapping> LinkedDiscordAccounts =
            Builders<UserMapping>.Filter.Gt(account => account.DiscordId, "");

        private readonly IMongoCollection<UserMapping> _userMappings;
        private readonly ILogger<UserMappingService> _logger;

        public UserMappingService(IMongoClient client, ILogger<UserMappingService> logger)
        {
            _logger = logger;

            var database = client.GetDatabase("NH-Games");
            _userMappings = database.GetCollection<UserMapping>("UserMappings");
        }

        public Task<List<UserMapping>> GetUserMappingsAsync(IEnumerable<string> steamIds, CancellationToken token) =>
            _userMappings.Find(Builders<UserMapping>.Filter.In(account => account.SteamId,
                steamIds.Distinct(StringComparer.Ordinal))).ToListAsync(token);

        internal async Task<SteamAccountIdentities> ReadIdentitiesAsync(CancellationToken token) =>
            new(await GetAllUserMappingsAsync(token));

        internal enum LinkResult { Saved, Missing, Conflict }

        internal async Task<LinkResult> SetPrimaryAsync(string steamId, string? primary, CancellationToken token)
        {
            var filter = Builders<UserMapping>.Filter;
            var update = Builders<UserMapping>.Update;
            var alternate = filter.Eq(account => account.SteamId, steamId);
            var mapping = await _userMappings.Find(alternate).FirstOrDefaultAsync(token);
            if (mapping is null) return LinkResult.Missing;

            if (primary is null)
            {
                if (mapping.AlternateOf is null) return LinkResult.Saved;
                var unlink = await _userMappings.UpdateOneAsync(alternate &
                    filter.Eq(account => account.PrimarySteamId, mapping.AlternateOf),
                    update.Unset(account => account.PrimarySteamId), cancellationToken: token);
                return unlink.MatchedCount == 1 ? LinkResult.Saved : LinkResult.Conflict;
            }

            if (mapping.AlternateOf == primary) return LinkResult.Saved;
            if (mapping.PrimarySteamId != null || !string.IsNullOrWhiteSpace(mapping.DiscordId)) return LinkResult.Conflict;

            var target = filter.Eq(account => account.SteamId, primary);
            var anchor = await _userMappings.UpdateOneAsync(target & LinkedDiscordAccounts &
                filter.In(account => account.PrimarySteamId, [null, primary]),
                update.Set(account => account.PrimarySteamId, primary), cancellationToken: token);
            if (anchor.MatchedCount == 0)
                return await _userMappings.Find(target).AnyAsync(token) ? LinkResult.Conflict : LinkResult.Missing;

            var link = await _userMappings.UpdateOneAsync(alternate &
                filter.In(account => account.DiscordId, [null, ""]) &
                filter.In(account => account.PrimarySteamId, [null, primary]),
                update.Set(account => account.PrimarySteamId, primary), cancellationToken: token);
            return link.MatchedCount == 1 ? LinkResult.Saved : LinkResult.Conflict;
        }

        public async Task AddOrUpdateUserMappingAsync(string steamId, string username, string? nickname = null, string? discordId = null)
        {
            try
            {
                _logger.LogInformation("Adding or updating user mapping for SteamId: {SteamId}, Username: {Username}, Nickname: {Nickname}, DiscordId: {DiscordId}", steamId, username, nickname, discordId);
                var filters = Builders<UserMapping>.Filter;
                var filter = filters.Eq(mapping => mapping.SteamId, steamId);
                // Keep provider claims on the primary. The Steam ID index rejects an upsert
                // against an existing alternate if the caller tries to give it a Discord ID.
                if (!string.IsNullOrEmpty(discordId))
                    filter &= filters.In(mapping => mapping.PrimarySteamId, [null, steamId]);
                var update = Builders<UserMapping>.Update
                    .Set(mapping => mapping.Username, username)
                    .Set(mapping => mapping.Nickname, nickname)
                    .Set(mapping => mapping.DiscordId, discordId);
                await _userMappings.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true });
                _logger.LogInformation("From Service: Successfully added or updated user mapping for SteamId: {SteamId}", steamId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while adding or updating user mapping for SteamId: {SteamId}", steamId);
                throw; // Re-throw the exception to be handled by the caller
            }
        }
        public async Task<List<UserMapping>> GetAllUserMappingsAsync(CancellationToken token = default)
        {
            try
            {
                _logger.LogInformation("Fetching all user mappings from the database.");
                return await _userMappings.Find(_ => true).ToListAsync(token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while fetching all user mappings.");
                throw; // Re-throw the exception to be handled by the caller
            }
        }
    }
}
