using MongoDB.Driver;
using MongoDB.Bson;
using System.Text.RegularExpressions;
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

        public Task<List<UserMapping>> ResolveParticipantsAsync(string[] participants, bool discordIds, CancellationToken token)
        {
            if (participants.Length == 0) return Task.FromResult(new List<UserMapping>());
            var filter = Builders<UserMapping>.Filter;
            if (discordIds)
                return _userMappings.Find(LinkedDiscordAccounts & filter.In(account => account.DiscordId, participants))
                    .ToListAsync(token);

            var names = new BsonRegularExpression("^(?:" + string.Join("|", participants.Select(Regex.Escape)) + ")$", "i");
            return _userMappings.Find(filter.In(account => account.SteamId, participants) |
                filter.Regex(account => account.Username, names) | filter.Regex(account => account.Nickname, names))
                .ToListAsync(token);
        }

        public async Task<bool> LinkAsync(UserMapping account, CancellationToken token)
        {
            var filter = Builders<UserMapping>.Filter;
            var claim = filter.Eq(mapping => mapping.SteamId, account.SteamId) &
                filter.Or(filter.Eq(mapping => mapping.DiscordId, account.DiscordId), filter.Eq(mapping => mapping.DiscordId, null),
                    filter.Eq(mapping => mapping.DiscordId, ""));
            var update = Builders<UserMapping>.Update.Set(mapping => mapping.DiscordId, account.DiscordId)
                .Set(mapping => mapping.Username, account.Username).Set(mapping => mapping.Nickname, account.Nickname);
            try
            {
                await _userMappings.UpdateOneAsync(claim, update, new UpdateOptions { IsUpsert = true }, token);
                return true;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return false;
            }
        }

        public async Task AddOrUpdateUserMappingAsync(string steamId, string username, string? nickname = null, string? discordId = null)
        {
            try
            {
                _logger.LogInformation("Adding or updating user mapping for SteamId: {SteamId}, Username: {Username}, Nickname: {Nickname}, DiscordId: {DiscordId}", steamId, username, nickname, discordId);
                var filter = Builders<UserMapping>.Filter.Eq(mapping => mapping.SteamId, steamId);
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
        public async Task<List<UserMapping>> GetAllUserMappingsAsync()
        {
            try
            {
                _logger.LogInformation("Fetching all user mappings from the database.");
                return await _userMappings.Find(_ => true).ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while fetching all user mappings.");
                throw; // Re-throw the exception to be handled by the caller
            }
        }
    }
}
